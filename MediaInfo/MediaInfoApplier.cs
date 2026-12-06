using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.MediaInfo;

namespace Emby.Plugin.Link.Media
{
    /// <summary>
    /// 媒体信息写库核心（从 <c>LinkMediaInfoController</c> 抽出，控制器与自动回填共用同一份）。
    ///
    /// **写库顺序不可调换**（设计 §5.5，6 步写库 + 1 步通知）：
    /// <list type="number">
    /// <item>声明写入抑制窗口（关掉自激）；</item>
    /// <item>读旧轨道（H15 的比较基准）；</item>
    /// <item>按 <see cref="StreamWriteDecision"/> 决定写不写（H15 覆盖保护）；</item>
    /// <item><c>SaveMediaStreams</c>（引擎内部已自带 <c>delete from mediastreams2</c>，**不要再清空一次**）；</item>
    /// <item>条目级字段（RunTimeTicks / TotalBitrate / Width / Height）与章节；</item>
    /// <item><c>UpdateToRepository(MetadataImport)</c> —— 条目级字段**只有**这一步才会真正落库并触发变更通知。</item>
    /// </list>
    ///
    /// 两条容易写错的地方，这里都做了结构性防御：
    /// <list type="bullet">
    /// <item><b>H15 拦下时不能提前 return</b>：跳过的只是「写轨道」，条目级字段与章节照样要落库，
    /// 否则一次本该成功的回填会变成完全无效。</item>
    /// <item><b>读旧轨道失败时绝不退化成「old=0 所以随便写」</b>：那正是 R33 要防的静默覆盖，
    /// 只是换了个原因（读失败 → 无条件写）。这里选择放弃写轨道。</item>
    /// </list>
    /// </summary>
    public sealed class MediaInfoApplier
    {
        private readonly ILibraryManager _libraryManager;
        private readonly ILogger _logger;

        /// <summary>构造写库器。</summary>
        /// <param name="libraryManager">媒体库管理器（按内部 id 取条目）。</param>
        /// <param name="logManager">日志管理器。</param>
        public MediaInfoApplier(ILibraryManager libraryManager, ILogManager logManager)
        {
            _libraryManager = libraryManager;
            _logger = logManager == null ? null : logManager.GetLogger(typeof(MediaInfoApplier).ToString());
        }

        /// <summary>
        /// 把一份 <see cref="MediaInfoTarget"/> 应用到条目上。**任何异常都在内部吞掉**，
        /// 返回带 <see cref="MediaInfoApplyResult.Reason"/> 的结果 —— 调用方（HTTP 控制器 / 回填线程）不需要 try。
        /// </summary>
        /// <param name="itemId">Emby 内部 id。</param>
        /// <param name="target">VICETK 下发的目标。</param>
        /// <returns>结果（非 null）。</returns>
        public MediaInfoApplyResult Apply(long itemId, MediaInfoTarget target)
        {
            var result = new MediaInfoApplyResult();

            if (itemId <= 0)
            {
                result.Reason = MediaInfoApplyResult.ReasonInvalidItem;
                Error("Link: 回填入参非法 itemId={0}", itemId);
                return result;
            }

            if (target == null)
            {
                result.Reason = MediaInfoApplyResult.ReasonNoTarget;
                Debug("Link: 无回填目标 itemId={0}", itemId);
                return result;
            }

            result.Mode = target.Mode;

            var item = TryGetItem(itemId);
            if (item == null)
            {
                result.Reason = MediaInfoApplyResult.ReasonItemNotFound;
                Error("Link: 回填找不到条目 itemId={0}", itemId);
                return result;
            }

            result.ItemName = item.Name;

            // 第 1 步：声明写入抑制窗口。写库会触发 ItemUpdated，不抑制会让回填自己再次触发自己。
            MediaInfoRefreshGuard.Instance.Suppress(itemId);

            // 第 2 步：拿到「本次要写的轨道」。
            List<MediaStream> newStreams = null;
            var runTimeTicks = target.RunTimeTicks;
            var totalBitrate = target.TotalBitrate;

            if (target.IsProbe)
            {
                List<MediaStream> probedStreams;
                long? probedTicks;
                long? probedBitrate;
                if (TryProbeStreams(target.ProbePath, result, out probedStreams, out probedTicks, out probedBitrate))
                {
                    newStreams = probedStreams;

                    // 请求里显式给的时长/码率优先；没给才用探测结果
                    if (!(runTimeTicks > 0))
                    {
                        runTimeTicks = probedTicks;
                    }

                    if (!(totalBitrate > 0))
                    {
                        totalBitrate = probedBitrate;
                    }
                }
            }
            else if (target.IsCached)
            {
                newStreams = MediaStreamMapper.MapStreams(target.MediaStreams);
            }
            else
            {
                // mode=none：交给 Emby 自己的 PlaybackInfo。**绝不自己起 ffprobe**（双倍占 115 额度且结果可能不一致）。
                result.Reason = MediaInfoApplyResult.ReasonModeNone;
                Debug("Link: mode=none，P3 交给 Emby 自身 itemId={0} path={1}", itemId, item.Path);
                return result;
            }

            if (newStreams != null)
            {
                // D-2：先纠 Type（probe 链路 Emby 分类错误的兜底防线），再归一 Index。
                MediaStreamMapper.NormalizeStreamTypes(newStreams);
                MediaStreamMapper.NormalizeIndexes(newStreams);
            }

            // 第 2 步（续）：读旧轨道 —— H15 的依据。
            var oldStreams = new List<MediaStream>();
            var canWriteStreams = newStreams != null;
            if (canWriteStreams && !TryReadOldStreams(item, result, out oldStreams))
            {
                canWriteStreams = false;
            }

            result.OldCount = oldStreams.Count;
            result.NewCount = newStreams == null ? 0 : newStreams.Count;

            // 第 3、4 步：H15 判定 + 写库。
            if (canWriteStreams)
            {
                WriteStreams(itemId, item, newStreams, oldStreams, result);
            }

            // 第 4.5 步（T04）：图片应用。在 UpdateToRepository 之前、与媒体流共用同一次落库；
            // 图片步骤失败不影响媒体流已写入的结果（Try/Catch 内聚，规格 §2.1）。
            try
            {
                ApplyImages(item, target, result);
            }
            catch (Exception ex)
            {
                // 图片链路独立降级：不回滚媒体流、不影响条目字段（规格 §7 降级行为）
                Error("Link: 图片应用失败（已跳过，媒体流不受影响）itemId={0}: {1}", itemId, ex.Message);
            }

            // 第 5 步：条目级字段（**H15 拦下时也必须走**）。
            ApplyItemFields(item, newStreams, result, runTimeTicks, totalBitrate);

            // 第 5a 步：章节（VICETK 明确给了才写；R10：绝不覆盖 Emby 自探的片头）。
            ApplyChapters(itemId, target, result);

            // 第 6 步：唯一次落库 + 变更通知。
            if (result.ItemFieldsUpdated)
            {
                try
                {
                    item.UpdateToRepository(ItemUpdateType.MetadataImport);
                }
                catch (Exception ex)
                {
                    result.Error = ex.Message;
                    Error("Link: UpdateToRepository 失败 itemId={0}: {1}", itemId, ex);
                }
            }

            return result;
        }

        /// <summary>配置项 <c>AllowStreamDowngrade</c>（默认 false）。**只被 H15 的「流数下降」那一行读取**。</summary>
        private static bool AllowStreamDowngrade
        {
            get
            {
                var configuration = Plugin.Instance == null ? null : Plugin.Instance.Configuration;
                return configuration != null && configuration.AllowStreamDowngrade;
            }
        }

        private BaseItem TryGetItem(long itemId)
        {
            try
            {
                return _libraryManager == null ? null : _libraryManager.GetItemById(itemId);
            }
            catch (Exception ex)
            {
                Error("Link: GetItemById 失败 itemId={0}: {1}", itemId, ex);
                return null;
            }
        }

        /// <summary>
        /// 读旧轨道。**必须用 0 参实例方法 <c>item.GetMediaStreams()</c>**：
        /// <c>IItemRepository.GetMediaStreams</c> 在 4.8.5 编译期是 **1 参**、4.10 运行时是 **2 参**，
        /// 按 4.8.5 编译出来的 1 参调用在 4.10 上必然 <c>MissingMethodException</c>；
        /// 而 <c>BaseItem.GetMediaStreams()</c> 两个版本都有（4.8.5 还是 virtual，4.10 变成非 virtual，
        /// 但 MemberRef 相同，解析没问题），内部由 Emby 自己落到 repo 的 2 参版本。
        /// </summary>
        /// <param name="item">目标条目。</param>
        /// <param name="result">结果对象（失败时写原因）。</param>
        /// <param name="streams">读到的旧轨道（失败时为空列表）。</param>
        /// <returns>读取成功返回 true。</returns>
        private bool TryReadOldStreams(BaseItem item, MediaInfoApplyResult result, out List<MediaStream> streams)
        {
            streams = new List<MediaStream>();
            try
            {
                var existing = item.GetMediaStreams();
                if (existing != null)
                {
                    streams = existing;
                }

                return true;
            }
            catch (Exception ex)
            {
                // 读不到旧流就没有比较基准。**绝不**在这里把 oldCount 当 0 继续写 ——
                // 那会静默变成「无条件覆盖」，正是 H15/R33 要防的那个 bug。
                result.Reason = MediaInfoApplyResult.ReasonOldReadFailed;
                result.Error = ex.Message;
                Error("Link: 读旧轨道失败，放弃写轨道（避免退化成无条件覆盖）itemId={0}: {1}", item.InternalId, ex);
                return false;
            }
        }

        /// <summary>H15 判定 + <c>SaveMediaStreams</c>。</summary>
        /// <param name="itemId">内部 id。</param>
        /// <param name="item">条目（日志用）。</param>
        /// <param name="newStreams">待写入的轨道。</param>
        /// <param name="oldStreams">库里的旧轨道。</param>
        /// <param name="result">结果对象。</param>
        private void WriteStreams(
            long itemId,
            BaseItem item,
            List<MediaStream> newStreams,
            List<MediaStream> oldStreams,
            MediaInfoApplyResult result)
        {
            var decision = StreamWriteDecision.Decide(newStreams.Count, oldStreams.Count, AllowStreamDowngrade);
            result.Reason = decision.Reason;

            if (!decision.ShouldWrite)
            {
                // 格式固定便于 grep：两边 Type 分布都要打，只有 old=4 new=2 的纯数字判断不出丢的是不是字幕轨。
                Warn(
                    "[回填] ⚠ 流数下降/为空，跳过写入 itemId={0} Reason={1} old={2}{3} new={4}{5}",
                    itemId,
                    decision.Reason,
                    oldStreams.Count,
                    MediaStreamMapper.DescribeTypes(oldStreams),
                    newStreams.Count,
                    MediaStreamMapper.DescribeTypes(newStreams));
                return;
            }

            if (decision.Action == StreamWriteAction.WriteDowngradeAllowed)
            {
                Warn(
                    "[回填] ⚠ 流数下降但显式允许降级，继续写入 itemId={0} Reason={1} old={2}{3} new={4}{5}",
                    itemId,
                    decision.Reason,
                    oldStreams.Count,
                    MediaStreamMapper.DescribeTypes(oldStreams),
                    newStreams.Count,
                    MediaStreamMapper.DescribeTypes(newStreams));
            }

            var repository = HostingHost.Resolve<IItemRepository>();
            if (repository == null)
            {
                result.Reason = MediaInfoApplyResult.ReasonNoRepository;
                Error("Link: 解析不到 IItemRepository，无法写轨道 itemId={0}", itemId);
                return;
            }

            try
            {
                // SaveMediaStreams 内部已自带 delete，**不要**再额外清空（U1 已关闭）。
                repository.SaveMediaStreams(itemId, newStreams, CancellationToken.None);
                result.StreamsWritten = true;
                result.WrittenCount = newStreams.Count;

                Info(
                    "[回填] ✔ 写入轨道 itemId={0}({1}) Reason={2} old={3}{4} new={5}{6}",
                    itemId,
                    item == null ? "?" : item.Name,
                    decision.Reason,
                    oldStreams.Count,
                    MediaStreamMapper.DescribeTypes(oldStreams),
                    newStreams.Count,
                    MediaStreamMapper.DescribeTypes(newStreams));
            }
            catch (Exception ex)
            {
                result.Reason = MediaInfoApplyResult.ReasonWriteFailed;
                result.Error = ex.Message;
                Error("Link: SaveMediaStreams 失败 itemId={0}: {1}", itemId, ex);
            }
        }

        /// <summary>
        /// 第 4.5 步（T04）：图片应用。策略 → 候选 → 打分 → 裁剪 → 按三态写入（占位/下载）。
        /// **EnableImageProvider=false 时整步跳过**（规格 §4：关闭 = 下拉不出现 + 回填不带图）。
        /// </summary>
        /// <param name="item">条目。</param>
        /// <param name="target">目标（取 Path 作为口径①）。</param>
        /// <param name="result">结果对象。</param>
        private void ApplyImages(BaseItem item, MediaInfoTarget target, MediaInfoApplyResult result)
        {
            var configuration = Plugin.Instance == null ? null : Plugin.Instance.Configuration;
            if (configuration == null || !configuration.EnableImageProvider)
            {
                return;
            }

            if (item == null || string.IsNullOrEmpty(item.Path))
            {
                return;
            }

            var client = Link.LinkClient.ForImages(_logger);
            if (client == null)
            {
                return; // VicetkUrl 未配置：图片链路静默禁用
            }

            var policy = new Images.VicetkImagePolicy(_libraryManager, null).Fetch(item.Path, client);
            var mode = configuration.ImageDownloadMode;
            var downloadInAdvance = ReadDownloadInAdvance(item);

            // 遍历策略规则（每类型独立上限）
            foreach (var rule in policy.Rules)
            {
                if (rule == null || string.IsNullOrEmpty(rule.Type))
                {
                    continue;
                }

                ImageType imageType;
                if (!Enum.TryParse(rule.Type, true, out imageType))
                {
                    continue;
                }

                var response = client.GetImagesAsync(item.Path, rule.Type, false).GetAwaiter().GetResult();
                if (response == null || response.Candidates == null || response.Candidates.Count == 0)
                {
                    continue; // 候选 0 条：跳过不报错（规格 §7）
                }

                var picked = Images.VicetkImagePolicy.Apply(response.Candidates, rule);
                if (picked.Count == 0)
                {
                    continue;
                }

                // 先裁到上限（规格 §5 坑 1：index 有空洞会异常/丢图）
                new Images.VicetkImagePolicy(_libraryManager, null).PruneImages(item, imageType, rule.Limit);

                // 三态判定真下载张数（Q-1：默认 respect 跟库设置）
                var downloadLimit = Images.VicetkImagePolicy.ComputeDownloadLimit(
                    mode, downloadInAdvance, picked.Count, rule.Limit);

                var vicetkBase = configuration.VicetkUrl;
                for (var i = 0; i < picked.Count; i++)
                {
                    var candidate = picked[i];
                    if (candidate == null || string.IsNullOrEmpty(candidate.Url))
                    {
                        continue;
                    }

                    if (i < downloadLimit)
                    {
                        // 真下载：走代理（缓存 + 白名单），落盘由 Emby 自己管理
                        var bytes = client.GetImageBytesAsync(candidate.Url).GetAwaiter().GetResult();
                        if (bytes == null)
                        {
                            // 下载失败 → 降级为占位（图照样显示，规格 §7）
                            new Images.VicetkImagePolicy(_libraryManager, null).SaveImageStub(
                                item, imageType, i, candidate.Url, vicetkBase, true);
                        }
                        else
                        {
                            Images.VicetkImagePolicy.SaveImageFromBytes(item, imageType, i, bytes);
                        }
                    }
                    else
                    {
                        // 占位：远程 URL 直接当 Path（规格 §5 逐字形态）
                        new Images.VicetkImagePolicy(_libraryManager, null).SaveImageStub(
                            item, imageType, i, candidate.Url, vicetkBase, true);
                    }
                }
            }
        }

        /// <summary>读库的 DownloadImagesInAdvance（respect 态用；读失败 = false = 全占位，保守方向）。</summary>
        /// <param name="item">条目。</param>
        /// <returns>库设置。</returns>
        private bool ReadDownloadInAdvance(BaseItem item)
        {
            try
            {
                var options = _libraryManager == null ? null : _libraryManager.GetLibraryOptions(item);
                return options != null && options.DownloadImagesInAdvance;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>条目级字段：时长 / 总码率 / 视频宽高（有值才赋，避免把 Emby 探好的值抹成 0）。</summary>
        /// <param name="item">条目。</param>
        /// <param name="writtenStreams">实际写入的轨道（未写入传 null）。</param>
        /// <param name="result">结果对象。</param>
        /// <param name="runTimeTicks">时长（可空）。</param>
        /// <param name="totalBitrate">总码率（可空）。</param>
        private static void ApplyItemFields(
            BaseItem item,
            List<MediaStream> writtenStreams,
            MediaInfoApplyResult result,
            long? runTimeTicks,
            long? totalBitrate)
        {
            var changed = false;

            // RunTimeTicks 是 long?，直接写 `> 0`：lifted 关系运算符遇到 null 返回 false，
            // 不要写成 `?? item.RunTimeTicks` —— 那会把「没给」当成「保持原值」，链条上多一个分支。
            if (runTimeTicks > 0 && item.RunTimeTicks != runTimeTicks.Value)
            {
                item.RunTimeTicks = runTimeTicks.Value;
                changed = true;
            }

            if (totalBitrate > 0)
            {
                var bitrate = (int)Math.Min(totalBitrate.Value, int.MaxValue);
                if (item.TotalBitrate != bitrate)
                {
                    item.TotalBitrate = bitrate;
                    changed = true;
                }
            }

            if (writtenStreams != null)
            {
                var video = writtenStreams.FirstOrDefault(s => s != null && s.Type == MediaStreamType.Video);
                if (video != null)
                {
                    if (video.Width.HasValue && video.Width.Value > 0 && item.Width != video.Width.Value)
                    {
                        item.Width = video.Width.Value;
                        changed = true;
                    }

                    if (video.Height.HasValue && video.Height.Value > 0 && item.Height != video.Height.Value)
                    {
                        item.Height = video.Height.Value;
                        changed = true;
                    }
                }
            }

            result.ItemFieldsUpdated = changed;
        }

        /// <summary>
        /// 章节写入。**只在 VICETK 明确给了章节时才动**（否则 <c>item.Chapters</c> / 库里原有章节一概不碰）。
        /// 刻意不做 ETK 那套 <c>IntroChapterSnapshotStore</c> / <c>CreditsChapterSnapshotStore</c>：
        /// 那是给片头提取任务联动用的，VICETK 没有对应任务。
        /// </summary>
        /// <param name="itemId">内部 id。</param>
        /// <param name="target">目标。</param>
        /// <param name="result">结果对象。</param>
        private void ApplyChapters(long itemId, MediaInfoTarget target, MediaInfoApplyResult result)
        {
            if (target.Chapters == null || target.Chapters.Count == 0)
            {
                return;
            }

            var chapters = new List<ChapterInfo>();
            var index = 0;
            foreach (var dto in target.Chapters)
            {
                if (dto == null)
                {
                    continue;
                }

                chapters.Add(new ChapterInfo
                {
                    StartPositionTicks = dto.StartPositionTicks,
                    Name = string.IsNullOrEmpty(dto.Name) ? null : dto.Name,
                    ChapterIndex = dto.ChapterIndex ?? index
                });
                index++;
            }

            if (chapters.Count == 0)
            {
                return;
            }

            var repository = HostingHost.Resolve<IItemRepository>();
            if (repository == null)
            {
                Error("Link: 解析不到 IItemRepository，无法写章节 itemId={0}", itemId);
                return;
            }

            try
            {
                repository.SaveChapters(itemId, chapters);
                result.ChaptersWritten = true;
            }
            catch (Exception ex)
            {
                result.Error = ex.Message;
                Error("Link: SaveChapters 失败 itemId={0}: {1}", itemId, ex);
            }
        }

        /// <summary>
        /// probe 模式：把 probePath **原样**交给 Emby 的 <c>IMediaProbeManager</c>。
        ///
        /// probePath 的口径是③（挂载真实文件）且**已经是 Emby 容器内可访问的绝对路径**，
        /// 这里**不做任何换算**。口径①（/mnt/share1/… strm 路径）必须显式报 Error：
        /// 那个目录下只有 .strm，ffprobe 100% 失败，而失败信息看起来像「挂载坏了」，排查成本极高。
        /// </summary>
        /// <param name="probePath">挂载真实文件路径。</param>
        /// <param name="result">结果对象。</param>
        /// <param name="streams">探测出的轨道。</param>
        /// <param name="runTimeTicks">探测出的时长。</param>
        /// <param name="totalBitrate">探测出的码率。</param>
        /// <returns>探测成功返回 true。</returns>
        private bool TryProbeStreams(
            string probePath,
            MediaInfoApplyResult result,
            out List<MediaStream> streams,
            out long? runTimeTicks,
            out long? totalBitrate)
        {
            streams = null;
            runTimeTicks = null;
            totalBitrate = null;

            if (string.IsNullOrWhiteSpace(probePath))
            {
                result.Reason = MediaInfoApplyResult.ReasonProbePathEmpty;
                Error("Link: probe 模式但 probePath 为空（口径③缺失）");
                return false;
            }

            if (MediaInfoPathGuard.IsStrmRootPath(probePath))
            {
                result.Reason = MediaInfoApplyResult.ReasonProbePathWrongRoot;
                Error("Link: " + MediaInfoPathGuard.DescribeMismatch(probePath));
                return false;
            }

            var probeManager = HostingHost.Resolve<IMediaProbeManager>();
            if (probeManager == null)
            {
                result.Reason = MediaInfoApplyResult.ReasonNoProbeManager;
                Error("Link: 解析不到 IMediaProbeManager，无法探测 {0}", probePath);
                return false;
            }

            try
            {
                var request = new MediaInfoRequest
                {
                    MediaSource = new MediaSourceInfo
                    {
                        Path = probePath,
                        Protocol = MediaProtocol.File
                    },
                    ExtractChapters = false,

                    // D-2 真机根因（2026-12-07）：不设 MediaType 时默认 DlnaProfileType.Audio(0)，
                    // MediaProbeManager.GetMediaInfo 以 (int)MediaType == 0 判 isAudio=true，
                    // ProbeResultNormalizer 对音频文件的所有 video 流一律标 EmbeddedImage(4)——
                    // 主视频轨 hevc 被写成 EmbeddedImage 的直接原因。必须显式声明 Video。
                    MediaType = DlnaProfileType.Video
                };

                var info = probeManager.GetMediaInfo(request, CancellationToken.None).GetAwaiter().GetResult();
                if (info == null || info.MediaStreams == null || info.MediaStreams.Count == 0)
                {
                    result.Reason = MediaInfoApplyResult.ReasonProbeEmpty;
                    Warn("Link: 探测零轨道 path={0}", probePath);
                    return false;
                }

                streams = info.MediaStreams;
                runTimeTicks = info.RunTimeTicks;
                totalBitrate = info.Bitrate;
                return true;
            }
            catch (Exception ex)
            {
                result.Reason = MediaInfoApplyResult.ReasonProbeFailed;
                result.Error = ex.Message;
                Error("Link: 探测失败 path={0}: {1}", probePath, ex);
                return false;
            }
        }

        private void Info(string format, params object[] args)
        {
            try
            {
                if (_logger != null)
                {
                    _logger.Info(format, args);
                }
            }
            catch (Exception)
            {
                // 日志失败不影响主链路
            }
        }

        private void Warn(string format, params object[] args)
        {
            try
            {
                if (_logger != null)
                {
                    _logger.Warn(format, args);
                }
            }
            catch (Exception)
            {
            }
        }

        private void Debug(string format, params object[] args)
        {
            try
            {
                if (_logger != null)
                {
                    _logger.Debug(format, args);
                }
            }
            catch (Exception)
            {
            }
        }

        private void Error(string format, params object[] args)
        {
            try
            {
                if (_logger != null)
                {
                    _logger.Error(format, args);
                }
            }
            catch (Exception)
            {
            }
        }
    }
}
