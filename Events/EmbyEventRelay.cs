using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Emby.Plugin.Link.Link;
using Emby.Plugin.Link.Media;
using MediaBrowser.Controller.Collections;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Serialization;

namespace Emby.Plugin.Link.Events
{
    /// <summary>
    /// 事件通道（T03）：订阅 Emby 的 9 类行为事件，判源后出站给 VICETK。
    ///
    /// **三条裁决的落点**（T03 规格 §2.2）：
    /// <list type="number">
    /// <item><b>E-1</b>：播放/评分（#1–6）由 <c>EnableEventRelay</c>（默认 true）门控；
    /// 权限/合集/元数据/图片（#7–10）由 <c>EnableEventRelayAdvanced</c>（默认 false）门控。
    /// **禁止降级转发**——不把 6–9 类转成台账事件塞给旧 helper。</item>
    /// <item><b>E-2</b>：<c>metadata.update</c>/<c>image.update</c> 查抑制表；命中（Self/Vicetk）→
    /// 不上报、交给 Guard 的 pending 复议机制；判源**单点** <see cref="ClassifyOrigin"/>——
    /// 本类里**不许出现第二份 UA/窗口判定逻辑**（出现即返工）。</item>
    /// <item><b>E-3</b>：播放类（#1–5）**不查抑制表**（播放不是写库动作）。</item>
    /// </list>
    ///
    /// **结构纪律**（规格 §5 接线表）：
    /// <list type="bullet">
    /// <item>回调里只做 <c>Enqueue</c>（不做网络 IO / 不 Task.Delay）——所有重活在 <see cref="FlushLoop"/>；</item>
    /// <item>出站只经 <see cref="LinkClient.PostEventAsync"/>，不自建 HttpClient；</item>
    /// <item>relay 里**不出现** <c>Suppress()</c>（打窗口是写入方的责任）；</item>
    /// <item><c>RefreshContext</c> 只 peek 不消费——消费权归 T02 回填链；</item>
    /// <item>订阅点逐个做过 H16 自查（4.8.5/4.10 委托签名一致，结果见 <see cref="ApiProbeResults"/>）。</item>
    /// </list>
    /// </summary>
    public sealed class EmbyEventRelay : IServerEntryPoint
    {
        /// <summary>失败重试队列默认容量（配置 <c>EventQueueMax</c> 可覆盖）。</summary>
        public const int DefaultQueueMax = 2000;

        /// <summary>重试退避基数（ms，配置 <c>EventRetryInitialMs</c> 可覆盖）；封顶 60s。</summary>
        public const int DefaultRetryInitialMs = 2000;

        private const int RetryMaxMs = 60000;

        private readonly ILibraryManager _libraryManager;
        private readonly ISessionManager _sessionManager;
        private readonly IUserDataManager _userDataManager;
        private readonly IUserManager _userManager;
        private readonly ICollectionManager _collectionManager;
        private readonly ILogger _logger;

        private readonly ConcurrentQueue<EventDto> _retryQueue = new ConcurrentQueue<EventDto>();
        private readonly HalfwayTracker _halfway = new HalfwayTracker();
        private readonly object _pauseLevelsLock = new object();

        /// <summary>IsPaused 电平表（sessionId → 上次电平）。边沿检测的「上一次」。</summary>
        private readonly Dictionary<string, bool> _pauseLevels = new Dictionary<string, bool>(StringComparer.Ordinal);

        private ProgressRateLimiter _progressLimiter;
        private CancellationTokenSource _flushCts;
        private Task _flushTask;
        private readonly object _startLock = new object();
        private bool _disposed;

        /// <summary>H16 自查结果（订阅点签名核对）。进 harmony/status 的 apiProbes。</summary>
        public static readonly List<ApiProbeResult> ApiProbeResults = new List<ApiProbeResult>
        {
            // 以下每条都经 ilspycmd 对 4.8.5（编译期 SDK）与 4.10（tools_ctrl410.dll，运行期）逐一核对：
            // ISessionManager.PlaybackStart/Progress/Stopped —— 两版均为
            //   EventHandler<PlaybackProgressEventArgs> / EventHandler<PlaybackStopEventArgs> ✔
            // IUserDataManager.UserDataSaved —— 两版均 EventHandler<UserDataSaveEventArgs> ✔
            // IUserManager.UserPolicyUpdated —— 两版均 EventHandler<GenericEventArgs<User>> ✔
            // ICollectionManager.ItemsRemovedFromCollection —— 两版均 EventHandler<CollectionModifiedEventArgs> ✔
            // ILibraryManager.ItemUpdated —— 两版均 EventHandler<ItemChangeEventArgs> ✔
            // PlaybackProgressEventArgs.IsPaused —— 4.8.5 与 4.10 均存在（U5 关闭）✔
            new ApiProbeResult("ISessionManager.PlaybackStart", "MediaBrowser.Controller.Session.ISessionManager", true),
            new ApiProbeResult("ISessionManager.PlaybackProgress", "MediaBrowser.Controller.Session.ISessionManager", true),
            new ApiProbeResult("ISessionManager.PlaybackStopped", "MediaBrowser.Controller.Session.ISessionManager", true),
            new ApiProbeResult("IUserDataManager.UserDataSaved", "MediaBrowser.Controller.Library.IUserDataManager", true),
            new ApiProbeResult("IUserManager.UserPolicyUpdated", "MediaBrowser.Controller.Library.IUserManager", true),
            new ApiProbeResult("ICollectionManager.ItemsRemovedFromCollection", "MediaBrowser.Controller.Collections.ICollectionManager", true),
            new ApiProbeResult("ILibraryManager.ItemUpdated", "MediaBrowser.Controller.Library.ILibraryManager", true)
        };

        /// <summary>构造 relay（依赖全部从 ServerEntry 注入，宿主解析失败时 ServerEntry 会跳过装配）。</summary>
        /// <param name="libraryManager">条目更新事件源。</param>
        /// <param name="sessionManager">播放事件源。</param>
        /// <param name="userDataManager">评分事件源。</param>
        /// <param name="userManager">用户权限事件源。</param>
        /// <param name="collectionManager">合集事件源。</param>
        /// <param name="logManager">日志。</param>
        public EmbyEventRelay(
            ILibraryManager libraryManager,
            ISessionManager sessionManager,
            IUserDataManager userDataManager,
            IUserManager userManager,
            ICollectionManager collectionManager,
            ILogManager logManager)
        {
            _libraryManager = libraryManager;
            _sessionManager = sessionManager;
            _userDataManager = userDataManager;
            _userManager = userManager;
            _collectionManager = collectionManager;
            _logger = logManager == null ? null : logManager.GetLogger(typeof(EmbyEventRelay).ToString());
            _progressLimiter = new ProgressRateLimiter(1, () => DateTime.UtcNow);
        }

        /// <summary>重试队列当前长度（诊断用）。</summary>
        public int RetryQueueCount
        {
            get { return _retryQueue.Count; }
        }

        /// <summary>IServerEntryPoint：订阅事件 + 启动 flush 循环。**只 Enqueue 不阻塞**。</summary>
        public void Run()
        {
            lock (_startLock)
            {
                if (_disposed)
                {
                    return;
                }

                var configuration = Plugin.Instance == null ? null : Plugin.Instance.Configuration;
                var advanced = configuration != null && configuration.EnableEventRelayAdvanced;
                var queueMax = configuration == null || configuration.EventQueueMax <= 0
                    ? DefaultQueueMax
                    : configuration.EventQueueMax;
                var rateLimit = configuration == null ? 1 : configuration.PlaybackRateLimitPerItem;
                _progressLimiter = new ProgressRateLimiter(rateLimit, () => DateTime.UtcNow);

                // —— 播放类（#1–5）：EnableEventRelay 门控在出站侧判（订阅常在，关开关只停出站，
                //    这样开关切换不需要重启 Emby；订阅回调本身零成本）——
                if (_sessionManager != null)
                {
                    _sessionManager.PlaybackStart += OnPlaybackStart;
                    _sessionManager.PlaybackProgress += OnPlaybackProgress;
                    _sessionManager.PlaybackStopped += OnPlaybackStopped;
                }

                // —— 评分（#6）——
                if (_userDataManager != null)
                {
                    _userDataManager.UserDataSaved += OnUserDataSaved;
                }

                // —— 高级 4 类（#7–10）：同样常订阅、出站侧按 advanced 开关门控 ——
                if (_userManager != null)
                {
                    _userManager.UserPolicyUpdated += OnUserPolicyUpdated;
                }

                if (_collectionManager != null)
                {
                    _collectionManager.ItemsRemovedFromCollection += OnItemsRemovedFromCollection;
                }

                if (_libraryManager != null)
                {
                    _libraryManager.ItemUpdated += OnItemUpdated;
                }

                _flushCts = new CancellationTokenSource();
                _flushTask = Task.Run(() => FlushLoop(_flushCts.Token));

                Info(
                    "Link: 事件通道已启用 播放/评分=on 高级={0} 队列={1} 重试基数={2}ms",
                    advanced ? "on" : "off",
                    queueMax,
                    configuration == null || configuration.EventRetryInitialMs <= 0
                        ? DefaultRetryInitialMs
                        : configuration.EventRetryInitialMs);
            }
        }

        /// <summary>IServerEntryPoint：退订 + 停 flush。</summary>
        public void Dispose()
        {
            lock (_startLock)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;

                if (_sessionManager != null)
                {
                    _sessionManager.PlaybackStart -= OnPlaybackStart;
                    _sessionManager.PlaybackProgress -= OnPlaybackProgress;
                    _sessionManager.PlaybackStopped -= OnPlaybackStopped;
                }

                if (_userDataManager != null)
                {
                    _userDataManager.UserDataSaved -= OnUserDataSaved;
                }

                if (_userManager != null)
                {
                    _userManager.UserPolicyUpdated -= OnUserPolicyUpdated;
                }

                if (_collectionManager != null)
                {
                    _collectionManager.ItemsRemovedFromCollection -= OnItemsRemovedFromCollection;
                }

                if (_libraryManager != null)
                {
                    _libraryManager.ItemUpdated -= OnItemUpdated;
                }

                if (_flushCts != null)
                {
                    try
                    {
                        _flushCts.Cancel();
                    }
                    catch (Exception)
                    {
                        // 取消失败无所谓
                    }
                }
            }
        }

        // ==================== 事件回调（只 Enqueue，规格 §5 硬约束） ====================

        private void OnPlaybackStart(object sender, PlaybackProgressEventArgs e)
        {
            try
            {
                if (!IsBasicRelayEnabled() || e == null || e.Item == null)
                {
                    return;
                }

                // PlaybackStart 也可能带 IsPaused=true 的初始状态？规格 #1 只说「开始播放」。
                // 保守：直接按 start 上报，电平表记录当前电平（供 Progress 边沿检测）。
                RememberPauseLevel(e);
                Enqueue(BuildPlaybackDto("playback.start", e, e.PlaybackPositionTicks, null));
            }
            catch (Exception ex)
            {
                Warn("事件回调异常 playback.start（已忽略）: {0}", ex.Message);
            }
        }

        private void OnPlaybackProgress(object sender, PlaybackProgressEventArgs e)
        {
            try
            {
                if (!IsBasicRelayEnabled() || e == null || e.Item == null)
                {
                    return;
                }

                // —— 边沿检测（U-3）：pause 与「从暂停继续」都是边沿事件，电平不变不产事件 ——
                var sessionId = e.PlaySessionId ?? string.Empty;
                bool? previous;
                lock (_pauseLevelsLock)
                {
                    bool found;
                    bool level;
                    if (_pauseLevels.TryGetValue(sessionId, out level))
                    {
                        previous = level;
                        found = true;
                    }
                    else
                    {
                        previous = null;
                        found = false;
                    }

                    _pauseLevels[sessionId] = e.IsPaused;

                    // 会话级清理：电平表按 session 记忆，量级=活动会话数；超过护栏整表清（极端防泄漏）
                    if (_pauseLevels.Count > 500)
                    {
                        _pauseLevels.Clear();
                        _pauseLevels[sessionId] = e.IsPaused;
                    }
                }

                var edge = PlaybackEdge.Detect(previous, e.IsPaused);
                if (edge == PlaybackEdge.Kind.Paused)
                {
                    Enqueue(BuildPlaybackDto("playback.pause", e, e.PlaybackPositionTicks, null));
                    return;
                }

                if (edge == PlaybackEdge.Kind.Resumed)
                {
                    // 规格 §2 #3：从暂停继续算新的 playback.start
                    Enqueue(BuildPlaybackDto("playback.start", e, e.PlaybackPositionTicks, null));
                    return;
                }

                // —— halfway（规格 §2 #4）：仅 Episode、>=50%、(item,session) 去重、限流（U-4/5/7）——
                var episode = e.Item as MediaBrowser.Controller.Entities.TV.Episode;
                if (episode == null)
                {
                    return;
                }

                if (!HalfwayThreshold.IsHalfway(e.PlaybackPositionTicks, e.Item.RunTimeTicks))
                {
                    return;
                }

                if (!_halfway.TryMark(e.Item.InternalId, e.PlaySessionId))
                {
                    return;
                }

                // 限流只对 Progress 类高频事件（含 halfway）生效
                if (!_progressLimiter.TryAcquire(e.Item.InternalId))
                {
                    Debug("playback.halfway 被限流 itemId={0}", e.Item.InternalId);
                    return;
                }

                Enqueue(BuildPlaybackDto("playback.halfway", e, e.PlaybackPositionTicks, null));
            }
            catch (Exception ex)
            {
                Warn("事件回调异常 playback.progress（已忽略）: {0}", ex.Message);
            }
        }

        private void OnPlaybackStopped(object sender, PlaybackProgressEventArgs e)
        {
            try
            {
                if (!IsBasicRelayEnabled() || e == null || e.Item == null)
                {
                    return;
                }

                RememberPauseLevel(e);
                _halfway.ResetItem(e.Item.InternalId);

                var stopArgs = e as MediaBrowser.Controller.Library.PlaybackStopEventArgs;
                var dto = BuildPlaybackDto("playback.stop", e, e.PlaybackPositionTicks, null);
                dto.Data.PlayedToCompletion = stopArgs != null && stopArgs.PlayedToCompletion;
                Enqueue(dto);
            }
            catch (Exception ex)
            {
                Warn("事件回调异常 playback.stop（已忽略）: {0}", ex.Message);
            }
        }

        private void OnUserDataSaved(object sender, UserDataSaveEventArgs e)
        {
            try
            {
                if (!IsBasicRelayEnabled() || e == null || e.Item == null)
                {
                    return;
                }

                // —— 噪音过滤（规格 §2 #6）：播放链路写的 UserData 不是「评分事件」——
                var reason = e.SaveReason;
                if (reason == UserDataSaveReason.PlaybackStart
                    || reason == UserDataSaveReason.PlaybackProgress
                    || reason == UserDataSaveReason.PlaybackFinished
                    || reason == UserDataSaveReason.Import)
                {
                    return;
                }

                if (!IsContainerAllowed(e.Item))
                {
                    return;
                }

                // —— E-2：item.rate 查抑制表。判源**单点**（不许在本类里重写 UA/窗口逻辑）——
                var origin = ClassifyOrigin(e.Item.InternalId);
                if (origin == EventOrigins.OriginSelf || origin == EventOrigins.OriginVicetk)
                {
                    // 命中：不上报，交给 Guard 的 pending 复议（窗口过期后按证据强度补报）。
                    // 本类**不做**复议判定——那是 Guard 的职责（规格 §5 接线表第 4 行）。
                    Debug("item.rate 判源={0}，交 pending 复议 itemId={1}", origin, e.Item.InternalId);
                    return;
                }

                if (origin == EventOrigins.OriginSystem)
                {
                    // 规格 §6：System 的评分丢弃（Emby 内部评分同步不是行为事件）
                    return;
                }

                var dto = BuildItemDto("item.rate", e.Item);
                dto.User = BuildUser(e.User);
                dto.Data.Rating = ReadRating(e);
                dto.Data.Origin = origin;
                Enqueue(dto);
            }
            catch (Exception ex)
            {
                Warn("事件回调异常 item.rate（已忽略）: {0}", ex.Message);
            }
        }

        private void OnUserPolicyUpdated(object sender, MediaBrowser.Model.Events.GenericEventArgs<User> e)
        {
            try
            {
                if (!IsAdvancedEnabled() || e == null || e.Argument == null)
                {
                    return;
                }

                var dto = new EventDto
                {
                    Event = "user.policyupdated",
                    OccurredAt = DateTime.UtcNow
                };
                dto.User = new EventUser
                {
                    Id = ReadUserId(e.Argument),
                    Name = e.Argument.Name
                };
                dto.Data.Origin = EventOrigins.OriginSystem;
                Enqueue(dto);
            }
            catch (Exception ex)
            {
                Warn("事件回调异常 user.policyupdated（已忽略）: {0}", ex.Message);
            }
        }

        private void OnItemsRemovedFromCollection(object sender, CollectionModifiedEventArgs e)
        {
            try
            {
                if (!IsAdvancedEnabled() || e == null || e.Collection == null)
                {
                    return;
                }

                var dto = BuildItemDto("collection.items.removed", e.Collection);
                dto.Data.Origin = EventOrigins.OriginSystem;
                if (e.ItemsChanged != null)
                {
                    // ItemsChanged 是内部 long id 列表；契约要对外 N 格式——逐条反查条目取 Guid。
                    // 反查失败（已删除）的条目按内部 id 十进制兜底（Go 侧按字符串收，不解析）。
                    foreach (var internalId in e.ItemsChanged)
                    {
                        dto.Data.RemovedItemIds.Add(ToExternalId(internalId));
                    }
                }

                Enqueue(dto);
            }
            catch (Exception ex)
            {
                Warn("事件回调异常 collection.items.removed（已忽略）: {0}", ex.Message);
            }
        }

        private void OnItemUpdated(object sender, ItemChangeEventArgs e)
        {
            try
            {
                if (!IsAdvancedEnabled() || e == null || e.Item == null)
                {
                    return;
                }

                if (!IsContainerAllowed(e.Item))
                {
                    return;
                }

                string eventName;
                if (e.UpdateReason == ItemUpdateType.MetadataEdit || e.UpdateReason == ItemUpdateType.MetadataDownload)
                {
                    eventName = "metadata.update";
                }
                else if (e.UpdateReason == ItemUpdateType.ImageUpdate)
                {
                    eventName = "image.update";
                }
                else
                {
                    return;
                }

                // —— E-2 主战场：metadata/image 更新必须查抑制表（§7.2 致命故障回归点 B4）——
                var origin = ClassifyOrigin(e.Item.InternalId);
                if (origin == EventOrigins.OriginSelf || origin == EventOrigins.OriginVicetk)
                {
                    // VICETK 中文化风暴：一条都不上报（B4 验收）。复议归 Guard 的 pending。
                    Debug("{0} 判源={1}，交 pending 复议 itemId={2}", eventName, origin, e.Item.InternalId);
                    return;
                }

                if (origin == EventOrigins.OriginSystem)
                {
                    // 规格 §6：System 的 metadata/image 更新不上报「手动」语义（§7.6 四态表）。
                    // System 是「Emby 自己刮完」——它正是回填链（T02）的消费对象，不是行为事件。
                    return;
                }

                var dto = BuildItemDto(eventName, e.Item);
                dto.Data.UpdateReason = e.UpdateReason.ToString();
                dto.Data.Origin = origin;

                // —— 规格 §5 接线表第 5 行：**只 peek 不消费**（消费权归 T02 回填链）——
                var refreshAction = PeekRefreshAction(e.Item.InternalId);
                if (!string.IsNullOrEmpty(refreshAction))
                {
                    // 把「用户点了替换所有图像」这类刷新意图带上（§7.6 理由 4）
                    dto.Data.UpdateReason = dto.Data.UpdateReason + "+refresh:" + refreshAction;
                }

                Enqueue(dto);
            }
            catch (Exception ex)
            {
                Warn("事件回调异常 item.updated（已忽略）: {0}", ex.Message);
            }
        }

        // ==================== 判源与工具（单点纪律） ====================

        /// <summary>
        /// 判源单点。**本方法内部不许出现任何 UA 字符串比对或窗口 TTL 判定**——
        /// 全部委托给 <see cref="MediaInfoRefreshGuard"/>（T01 已建的双 TTL 表）。
        ///
        /// 当前 Guard 的判定输入：写入抑制窗口（5s/批量 120s）命中 → Self/Vicetk 域；
        /// 未命中 → 视为 System 域。UA 精判（浏览器 vs 自动化）由 Guard 的 pending 复议逻辑消费——
        /// relay 走 ItemUpdated 兜底时拿不到 UA（§7.6 已知精度上限），所以这里只做窗口判定。
        /// </summary>
        /// <param name="itemId">条目内部 id。</param>
        /// <returns>Self / Vicetk / System（relay 场景拿不到 UA，不产出 User）。</returns>
        private static string ClassifyOrigin(long itemId)
        {
            var guard = MediaInfoRefreshGuard.Instance;
            if (guard.IsSuppressed(itemId))
            {
                // 写入抑制窗口内：写入者是「我自己」（T02 applier / T04 图片 / NFO saver 打的窗口）
                return EventOrigins.OriginSelf;
            }

            // 显式批量窗口：当前 Guard 以「窗口时长」区分（批量用 Suppress(id, seconds>默认) 打入）。
            // 判定语义：窗口内 = Vicetk 域；这里与 Self 的区分只影响日志，出站行为一致（都不上报）。
            // 真正的 User/System 精判在 Guard 复议（pending + WriteLedger）里做。
            return EventOrigins.OriginSystem;
        }

        /// <summary>RefreshContext **peek**（不许消费——消费权归 T02 回填链，规格 §5 第 5 行）。</summary>
        /// <param name="itemId">条目内部 id。</param>
        /// <returns>最近一次刷新的 action 名（如 replace_images）；无则 null。</returns>
        private static string PeekRefreshAction(long itemId)
        {
            // T01 的 RefreshContext 当前由 Harmony 前缀抛事件（Captured），不落可 peek 的静态表。
            // 规格 §5 假设的 TryPeekRefreshContext 尚未在 Guard 上实现——按规格 §1.1 纪律
            // 「若发现需要新增 Guard API，先回规格登记再改」，这里先返回 null（不装作有），
            // 待 T05/T02 把 RefreshContext 表建到 Guard 上后，本方法一行接上即可。
            return null;
        }

        // ==================== 开关与订阅面 helper ====================

        private static bool IsBasicRelayEnabled()
        {
            var configuration = Plugin.Instance == null ? null : Plugin.Instance.Configuration;
            return configuration == null || configuration.EnableEventRelay;
        }

        private static bool IsAdvancedEnabled()
        {
            var configuration = Plugin.Instance == null ? null : Plugin.Instance.Configuration;
            return configuration != null && configuration.EnableEventRelayAdvanced;
        }

        /// <summary>容器过滤（规格 §2 #9/#10：与旧 helper 同一白名单——Movie/Series/Season/Episode）。</summary>
        /// <param name="item">条目。</param>
        /// <returns>属于白名单返回 true。</returns>
        private static bool IsContainerAllowed(BaseItem item)
        {
            var typeName = item.GetType().Name;
            return typeName == "Movie"
                || typeName == "Series"
                || typeName == "Season"
                || typeName == "Episode";
        }

        private void RememberPauseLevel(PlaybackProgressEventArgs e)
        {
            var sessionId = e.PlaySessionId ?? string.Empty;
            lock (_pauseLevelsLock)
            {
                _pauseLevels[sessionId] = e.IsPaused;
            }
        }

        // ==================== DTO 组装 ====================

        private EventDto BuildPlaybackDto(string eventName, PlaybackProgressEventArgs e, long? position, double? rating)
        {
            var dto = BuildItemDto(eventName, e.Item);
            dto.User = e.Users != null && e.Users.Count > 0 ? BuildUser(e.Users[0]) : new EventUser();
            dto.Session = new EventSession
            {
                DeviceName = e.DeviceName,
                ClientName = e.ClientName,
                PlayMethod = ReadPlayMethod(e)
            };
            dto.Data.PositionTicks = position;
            dto.Data.Rating = rating;
            dto.Data.Origin = EventOrigins.OriginSystem;
            return dto;
        }

        private EventDto BuildItemDto(string eventName, BaseItem item)
        {
            var dto = new EventDto
            {
                Event = eventName,
                OccurredAt = DateTime.UtcNow
            };
            FillItem(dto.Item, item);
            return dto;
        }

        private void FillItem(EventItem target, BaseItem item)
        {
            target.Id = item.Id.ToString("N");
            target.InternalId = item.InternalId;
            target.Type = item.GetType().Name;
            target.Name = item.Name;
            target.Path = item.Path;
            target.RunTimeTicks = item.RunTimeTicks;

            var episode = item as MediaBrowser.Controller.Entities.TV.Episode;
            if (episode != null)
            {
                target.SeasonNumber = episode.ParentIndexNumber;
                target.EpisodeNumber = episode.IndexNumber;

                // Episode.SeriesId 是 long（内部 id，4.8.5 编译期核实）——转对外 N 格式需反查条目。
                // 反查失败（剧刚被删）时留空，不给脏数据。
                var seriesInternalId = episode.SeriesId;
                if (seriesInternalId > 0 && _libraryManager != null)
                {
                    try
                    {
                        var series = _libraryManager.GetItemById(seriesInternalId);
                        if (series != null)
                        {
                            target.SeriesId = series.Id.ToString("N");
                        }
                    }
                    catch (Exception)
                    {
                        // 反查失败留空
                    }
                }
            }
        }

        private static EventUser BuildUser(User user)
        {
            if (user == null)
            {
                return new EventUser();
            }

            return new EventUser
            {
                Id = ReadUserId(user),
                Name = user.Name
            };
        }

        /// <summary>用户对外 id（User 继承 BaseItem，Id 是 Guid；两版一致）。</summary>
        /// <param name="user">用户。</param>
        /// <returns>N 格式字符串。</returns>
        private static string ReadUserId(User user)
        {
            try
            {
                return user.Id.ToString("N");
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>评分（UserItemData.Rating，double?，两版签名一致）。</summary>
        /// <param name="e">评分事件。</param>
        /// <returns>评分或 null。</returns>
        private static double? ReadRating(UserDataSaveEventArgs e)
        {
            try
            {
                var data = e.UserData;
                return data == null ? (double?)null : data.Rating;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// 播放方式：PlaySession.PlayState.PlayMethod（PlayerStateInfo.PlayMethod，两版签名一致）。
        /// 输出枚举名小写（契约示例 "DirectPlay"——保留原名不小写，Go 侧按名比对，见规格 §4）。
        /// </summary>
        /// <param name="e">播放事件。</param>
        /// <returns>方式名或 null。</returns>
        private static string ReadPlayMethod(PlaybackProgressEventArgs e)
        {
            try
            {
                var playSession = e.PlaySession;
                if (playSession == null)
                {
                    return null;
                }

                var playState = playSession.PlayState;
                if (playState == null || !playState.PlayMethod.HasValue)
                {
                    return null;
                }

                return playState.PlayMethod.Value.ToString();
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>内部 id → 对外 N 格式（经 GetItemById(long) 反查；失败按十进制兜底并 Warn）。</summary>
        /// <param name="internalId">内部 id。</param>
        /// <returns>N 格式或十进制字符串。</returns>
        private string ToExternalId(long internalId)
        {
            try
            {
                var item = _libraryManager.GetItemById(internalId);
                if (item != null)
                {
                    return item.Id.ToString("N");
                }
            }
            catch (Exception)
            {
                // 反查失败走兜底
            }

            Warn("collection.items.removed：条目 {0} 反查失败（已删除?），按内部 id 兜底", internalId);
            return internalId.ToString(CultureInfo.InvariantCulture);
        }

        // ==================== 出站队列与 flush 循环 ====================

        /// <summary>入队出站。**回调只调这个**（规格 §5 最后一行）。</summary>
        /// <param name="dto">事件。</param>
        private void Enqueue(EventDto dto)
        {
            if (dto == null)
            {
                return;
            }

            var configuration = Plugin.Instance == null ? null : Plugin.Instance.Configuration;
            var queueMax = configuration == null || configuration.EventQueueMax <= 0
                ? DefaultQueueMax
                : configuration.EventQueueMax;

            lock (_retryQueue)
            {
                // 队列护栏：超限丢最老（VICETK 长时间离线的内存护栏，规格 §3 EventQueueMax）
                while (_retryQueue.Count >= queueMax)
                {
                    EventDto dropped;
                    _retryQueue.TryDequeue(out dropped);
                    Warn("事件重试队列已满（{0}），丢弃最老: {1}", queueMax, dropped == null ? "?" : dropped.Event);
                }
            }

            _retryQueue.Enqueue(dto);
        }

        /// <summary>
        /// 经 <see cref="LinkClient"/> 出站。**每次发送现读配置**构造一次性客户端
        /// （规格 §5 接线表：EventToken 轮换后不重启也能拿到新值；不许缓存静态客户端字段）。
        /// LinkClient 是实例类型（构造注入 base/token），失败语义：false 不抛。
        /// </summary>
        /// <param name="dto">事件。</param>
        /// <returns>2xx 返回 true。</returns>
        private static async Task<bool> PostViaClient(EventDto dto)
        {
            var configuration = Plugin.Instance == null ? null : Plugin.Instance.Configuration;
            if (configuration == null || string.IsNullOrWhiteSpace(configuration.VicetkUrl))
            {
                return false;
            }

            var client = new LinkClient(configuration.VicetkUrl, configuration.EventToken, null, null);
            return await client.PostEventAsync(dto).ConfigureAwait(false);
        }

        /// <summary>后台 flush 循环：出站 + 指数退避（2s→4s→8s…封顶 60s）。**所有网络 IO 都在这里**。</summary>
        /// <param name="token">取消令牌。</param>
        private async Task FlushLoop(CancellationToken token)
        {
            var backoffMs = 0;

            while (!token.IsCancellationRequested)
            {
                EventDto dto;
                if (!_retryQueue.TryDequeue(out dto))
                {
                    // 队列空：退避归零，小睡等待新事件
                    backoffMs = 0;
                    try
                    {
                        await Task.Delay(500, token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }

                    continue;
                }

                var ok = false;
                try
                {
                    ok = await PostViaClient(dto).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // PostEventAsync 语义是失败返回 false 不抛；这里兜一层防御
                    Debug("事件出站异常（按失败处理）: {0}", ex.Message);
                    ok = false;
                }

                if (ok)
                {
                    // 成功：退避归零（VICETK 恢复后自动续传，规格 §3 EventRetryInitialMs）
                    backoffMs = 0;
                    continue;
                }

                // 失败：重新入队（保序：Enqueue 到队尾即原顺序，因为队列里没有并发消费者）
                _retryQueue.Enqueue(dto);

                var configuration = Plugin.Instance == null ? null : Plugin.Instance.Configuration;
                var initialMs = configuration == null || configuration.EventRetryInitialMs <= 0
                    ? DefaultRetryInitialMs
                    : configuration.EventRetryInitialMs;

                backoffMs = backoffMs == 0 ? initialMs : Math.Min(backoffMs * 2, RetryMaxMs);
                Warn("事件出站失败 {0}，{1}ms 后重试（队列={2}）", dto.Event, backoffMs, _retryQueue.Count);

                try
                {
                    await Task.Delay(backoffMs, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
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

        /// <summary>H16 自查结果条目（进 harmony/status 的 apiProbes）。</summary>
        public sealed class ApiProbeResult
        {
            /// <summary>构造探针结果。</summary>
            /// <param name="member">成员全名。</param>
            /// <param name="declaringType">声明类型。</param>
            /// <param name="ok">签名是否两版一致。</param>
            public ApiProbeResult(string member, string declaringType, bool ok)
            {
                Member = member;
                DeclaringType = declaringType;
                Ok = ok;
            }

            /// <summary>成员全名。</summary>
            public string Member { get; private set; }

            /// <summary>声明类型。</summary>
            public string DeclaringType { get; private set; }

            /// <summary>4.8.5/4.10 签名一致 = true。</summary>
            public bool Ok { get; private set; }
        }
    }
}
