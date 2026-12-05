using System;
using Emby.Plugin.Link.Media;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Controller.Api;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Services;

namespace Emby.Plugin.Link.Controllers
{
    /// <summary>
    /// 媒体信息直写请求。两种用法：
    ///  A) VICETK 已探测：带 MediaStreams（同下方字段），插件直接写库；
    ///  B) 挂载直探（推荐）：带 ProbePath（挂载内真实媒体文件绝对路径），
    ///     插件调 Emby 内部 ffprobe（IMediaProbeManager.GetMediaInfo）探测后落库。
    ///     Emby 与 VICETK 宿主机同挂 /mnt/cloudnas 时路径一致。
    /// Path（strm 条目路径）必填；ProbePath 与 MediaStreams 二选一（ProbePath 优先）。
    ///
    /// **T02 起写库逻辑全部委托给 <see cref="MediaInfoApplier"/>**，本控制器只负责
    /// 「鉴权 → 找条目 → 组织 target → 翻译结果」，不再自己碰 <c>SaveMediaStreams</c>。
    /// 这样外部推送与自动回填走的是**同一套 H15 覆盖保护**，不会出现「只有回填有保护、推送没有」的裂缝。
    /// </summary>
    [Route("/plugin/link/mediaInfo", "POST")]
    [Route("/api/link/mediaInfo", "POST")]
    public class LinkMediaInfoRequest : IReturn<LinkMediaInfoResponse>
    {
        public string Path { get; set; }
        public string ProbePath { get; set; }
        public System.Collections.Generic.List<LinkMediaStreamDto> MediaStreams { get; set; }
        public long? RunTimeTicks { get; set; }
        public long? TotalBitrate { get; set; }
    }

    public class LinkMediaInfoResponse
    {
        public string Status { get; set; }
        public string ItemId { get; set; }
        public int StreamCount { get; set; }
        public string Detail { get; set; }
    }

    /// <summary>
    /// 媒体信息直写端点。与 Refresh/PlaybackInfo 不同：不触发 Emby 的刮削管线，
    /// 直接把探测结果写进条目（与 Emby 内部 FFProbe 管线落库同一路径），
    /// 再经 <c>UpdateToRepository</c> 保存时长/码率并触发变更通知。
    /// </summary>
    public class LinkMediaInfoController : BaseApiService
    {
        private readonly ILibraryManager _libraryManager;
        private readonly ILogManager _logManager;
        private readonly ILogger _logger;

        public LinkMediaInfoController(ILibraryManager libraryManager, ILogManager logManager)
        {
            _libraryManager = libraryManager;
            _logManager = logManager;
            _logger = logManager.GetLogger(GetType().ToString());
        }

        private void CheckToken()
        {
            var expected = Plugin.Instance?.Configuration?.EventToken;
            if (string.IsNullOrEmpty(expected)) return;

            var provided = Request.Headers["X-Link-Token"];
            if (string.IsNullOrEmpty(provided))
            {
                provided = Request.QueryString["token"];
            }

            if (!string.Equals(provided, expected, StringComparison.Ordinal))
            {
                throw new SecurityException("Link: 回调令牌校验失败");
            }
        }

        public object Post(LinkMediaInfoRequest request)
        {
            CheckToken();

            if (request == null || string.IsNullOrEmpty(request.Path))
            {
                throw new ResourceNotFoundException("缺少 Path（条目路径）");
            }

            var item = _libraryManager.FindByPath(request.Path, false);
            if (item == null)
            {
                throw new ResourceNotFoundException("未找到条目: " + request.Path);
            }

            var target = BuildTarget(request);
            var applier = new MediaInfoApplier(_libraryManager, _logManager);
            var result = applier.Apply(item.InternalId, target);

            _logger.Info(
                "LinkMediaInfo: 处理完成 {0} ({1}) mode={2} reason={3} old={4} new={5} written={6}",
                item.Name,
                request.Path,
                result.Mode,
                result.Reason,
                result.OldCount,
                result.NewCount,
                result.WrittenCount);

            return new LinkMediaInfoResponse
            {
                // "ok" 只在「轨道真的写进去了」时返回。被 H15 拦下时返回 "skipped:<原因>"，
                // 让调用方能区分「写成功」与「有意不写」，而不是笼统的成功/失败。
                Status = result.StreamsWritten ? "ok" : "skipped:" + (result.Reason ?? "unknown"),
                ItemId = item.Id.ToString("N"),
                StreamCount = result.WrittenCount,
                Detail = result.Error == null
                    ? item.Name + " (" + result.Reason + ")"
                    : item.Name + " (" + result.Reason + "): " + result.Error
            };
        }

        /// <summary>
        /// 请求体 → <see cref="MediaInfoTarget"/>。ProbePath 优先于 MediaStreams（口径③比上游 DTO 更可信，
        /// 因为探测在 Emby 侧做，编解码器名与 Emby 自己的写法一致）。
        /// </summary>
        /// <param name="request">请求体。</param>
        /// <returns>目标对象。</returns>
        private static MediaInfoTarget BuildTarget(LinkMediaInfoRequest request)
        {
            if (!string.IsNullOrEmpty(request.ProbePath))
            {
                return new MediaInfoTarget
                {
                    Mode = MediaInfoTarget.ModeProbe,
                    ProbePath = request.ProbePath,
                    RunTimeTicks = request.RunTimeTicks,
                    TotalBitrate = request.TotalBitrate
                };
            }

            return new MediaInfoTarget
            {
                Mode = MediaInfoTarget.ModeCached,
                MediaStreams = request.MediaStreams,
                RunTimeTicks = request.RunTimeTicks,
                TotalBitrate = request.TotalBitrate
            };
        }
    }
}
