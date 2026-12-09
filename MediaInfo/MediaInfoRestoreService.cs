using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Emby.Plugin.Link.Link;
using Emby.Plugin.Link.Patching;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Serialization;

namespace Emby.Plugin.Link.Media
{
    /// <summary>
    /// 媒体信息回填服务：Emby 刷新完之后（3s / 12s）替条目补回媒体流、时长、章节。
    ///
    /// 触发链：<see cref="RefreshItemInterceptor"/>（Harmony 前缀）→ <c>Captured</c> 事件 →
    /// <see cref="HandleCaptured"/> → 排延迟 → 抢槽 → 问 VICETK → <see cref="MediaInfoApplier"/>。
    ///
    /// **四条实现纪律（ETK 已验证，照抄但要知道为什么）**：
    /// <list type="number">
    /// <item><b>拿槽在 <c>Task.Delay</c> 之后，不是之前。</b>反例：先抢槽再睡 → 4 个槽被 4 个还在睡 12s
    /// 的任务睡死，其余上百个干等。正解：先排延迟，各到点再抢槽，槽一空立刻有人上。</item>
    /// <item><b><c>WaitAsync(ct)</c> 必须带 token</b>，<c>try/finally { Release() }</c>。</item>
    /// <item><b>没拿到槽就不能 <c>Release</c>。</b><c>OperationCanceledException</c> 在 <c>WaitAsync</c> 抛出 →
    /// 直接吞掉、<b>不进</b>带 <c>Release</c> 的那层 finally。否则计数超额，<c>SemaphoreSlim</c> 永久多出槽位，
    /// 最终退化成「不限并发」，把挂载 IO 打满。</item>
    /// <item><b>late-wins：同一 item 在窗口内被刷新两次 → 取消前一次。</b>没有它，Emby 点一次「刷新元数据」
    /// 产生的多个 ItemUpdated 会让 4 路并发同时写同一 item 的轨道，<c>SaveMediaStreams</c> 互相覆盖出乱序轨道。</item>
    /// </list>
    ///
    /// 延迟为什么是 3s / 12s 而不是拍脑袋的数（设计 §5.2）：分集刷新时 Emby 是「清流 → ffprobe（strm 直链
    /// 即使超时 3s 内也会落一个空结果）→ 落库 → 触发 ItemUpdated」，3s 是「轨道已写（哪怕是空的）、
    /// 但还没被下一次刷新覆盖」的窗口；根级刷新是 <c>Recursive</c> 的，会向下带一串子项，各走一遍 ffprobe，
    /// 12s 是串行探完一季的典型耗时。
    /// </summary>
    public sealed class MediaInfoRestoreService : IDisposable
    {
        /// <summary>并发槽默认值（CD2/rclone 挂载的并发甜点是 4 路）。</summary>
        public const int DefaultConcurrency = 4;

        /// <summary>分集/电影默认延迟（秒）。**唯一有现场验证的数字，不要改默认值。**</summary>
        public const int DefaultEpisodeDelaySeconds = 3;

        /// <summary>根级（Series/Season/BoxSet）默认延迟（秒）。</summary>
        public const int DefaultRootDelaySeconds = 12;

        /// <summary>根级递归回填的单次上限，防止剧集根被误刷新时开出上万个探测。</summary>
        private const int MaxTreeItems = 2000;

        private static readonly object SlotLock = new object();
        private static SemaphoreSlim _slots = new SemaphoreSlim(DefaultConcurrency, DefaultConcurrency);
        private static int _slotCount = DefaultConcurrency;

        private readonly ILibraryManager _libraryManager;
        private readonly IJsonSerializer _jsonSerializer;
        private readonly ILogger _logger;
        private readonly MediaInfoApplier _applier;

        private readonly ConcurrentDictionary<long, CancellationTokenSource> _pending =
            new ConcurrentDictionary<long, CancellationTokenSource>();

        private readonly ConcurrentDictionary<string, byte> _addedPaths =
            new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);

        private readonly CancellationTokenSource _life = new CancellationTokenSource();

        private bool _started;
        private bool _disposed;
        private int _inFlight;

        /// <summary>构造回填服务。</summary>
        /// <param name="libraryManager">媒体库管理器。</param>
        /// <param name="logManager">日志管理器。</param>
        /// <param name="jsonSerializer">VICETK 响应反序列化用（禁止引 Newtonsoft / System.Text.Json）。</param>
        public MediaInfoRestoreService(ILibraryManager libraryManager, ILogManager logManager, IJsonSerializer jsonSerializer)
        {
            _libraryManager = libraryManager;
            _jsonSerializer = jsonSerializer;
            _logger = logManager == null ? null : logManager.GetLogger(typeof(MediaInfoRestoreService).ToString());
            _applier = new MediaInfoApplier(libraryManager, logManager);
        }

        /// <summary>当前在途任务数（诊断用）。</summary>
        public int InFlight
        {
            get { return Volatile.Read(ref _inFlight); }
        }

        /// <summary>等待中的条目数（诊断用）。</summary>
        public int PendingCount
        {
            get { return _pending.Count; }
        }

        /// <summary>
        /// 启动服务。**必须在 Harmony 补丁安装之前调用**（补丁安装时会订阅 <c>Captured</c>）。
        /// 注意：这个服务与 <c>EnableHarmonyPatches</c> 无关 —— 开关关掉时它照样 Start，
        /// 只是永远收不到事件（空转），这样后续打开开关不需要重启 Emby。
        /// </summary>
        public void Start()
        {
            if (_started || _disposed)
            {
                return;
            }

            _started = true;

            var configuration = Plugin.Instance == null ? null : Plugin.Instance.Configuration;
            var concurrency = configuration == null ? DefaultConcurrency : configuration.RestoreConcurrency;
            ConfigureSlots(concurrency);

            Info(
                "Link: 回填服务已启动 并发={0} 延迟=电影/分集 {1}s 根级 {2}s VicetkUrl={3}",
                _slotCount,
                GetEpisodeDelaySeconds(),
                GetRootDelaySeconds(),
                string.IsNullOrWhiteSpace(GetVicetkUrl()) ? "<未配置，整体禁用>" : GetVicetkUrl());
        }

        /// <summary>
        /// 设置并发槽数。**只在 <see cref="Start"/> 里调用一次**（此时没有在途任务，替换信号量安全）。
        /// </summary>
        /// <param name="concurrency">目标并发数（&lt;=0 或未变则忽略）。</param>
        public static void ConfigureSlots(int concurrency)
        {
            if (concurrency <= 0 || concurrency == _slotCount)
            {
                return;
            }

            lock (SlotLock)
            {
                if (concurrency == _slotCount)
                {
                    return;
                }

                _slots = new SemaphoreSlim(concurrency, concurrency);
                _slotCount = concurrency;
            }
        }

        /// <summary>
        /// Harmony 前缀的订阅入口（静态，供 <c>ServerEntry.InstallPatchesNoInlining</c> 挂接）。
        /// 转发到 <see cref="SingletonManager.Restore"/>，服务未启动时静默丢弃。
        /// </summary>
        /// <param name="context">刷新意图快照。</param>
        public static void OnCaptured(RefreshContext context)
        {
            var service = SingletonManager.Restore;
            if (service != null)
            {
                service.HandleCaptured(context);
            }
        }

        /// <summary>
        /// 处理一次刷新意图。**必须快速返回**（跑在 Emby 的请求线程上），所有重活都在延迟后抢槽执行。
        /// </summary>
        /// <param name="context">刷新意图快照。</param>
        public void HandleCaptured(RefreshContext context)
        {
            try
            {
                if (_disposed || !_started || context == null)
                {
                    return;
                }

                // 解析不出内部 id（RefreshItem.Id 既不是 GUID 也不是数字）：只记录、不动作。
                if (context.ItemId <= 0)
                {
                    Debug("回填跳过：无法解析内部 id hex={0}", context.ItemIdHex);
                    return;
                }

                // 自触发刷新（我们自己刚写完库引发的那次）：命中即消费，绝不再自激。
                if (context.Suppressed)
                {
                    Debug("回填跳过：命中自触发抑制 itemId={0}", context.ItemId);
                    return;
                }

                // VicetkUrl 未配置 = 整个回填功能静默禁用（单库/未部署 VICETK 的用户零感知）。
                if (string.IsNullOrWhiteSpace(GetVicetkUrl()))
                {
                    return;
                }

                var item = _libraryManager == null ? null : _libraryManager.GetItemById(context.ItemId);
                if (item == null)
                {
                    Debug("回填跳过：找不到条目 itemId={0}", context.ItemId);
                    return;
                }

                ScheduleItem(item);
            }
            catch (Exception ex)
            {
                Error("回填：处理刷新意图异常（已忽略）: {0}", ex);
            }
        }

        /// <summary>
        /// 手动触发一次回填（诊断 / T05 接口用）。延迟按配置走，不额外加塞。
        /// </summary>
        /// <param name="itemId">内部 id。</param>
        /// <param name="tree">是否递归整棵树（根级用）。</param>
        /// <returns>成功排入返回 true。</returns>
        public bool Trigger(long itemId, bool tree)
        {
            if (_disposed || itemId <= 0)
            {
                return false;
            }

            var delay = tree ? GetRootDelaySeconds() : GetEpisodeDelaySeconds();
            return Schedule(itemId, delay, tree);
        }

        /// <summary>库扫描用于发现新增内容，回填只观察通知中的路径，最长等待十分钟。</summary>
        public bool TrackAddedPath(string path)
        {
            if (_disposed || _libraryManager == null || string.IsNullOrWhiteSpace(path) ||
                string.IsNullOrWhiteSpace(GetVicetkUrl()))
            {
                return false;
            }

            path = path.Trim().Replace('\\', '/');
            if (path.Length > 1)
            {
                path = path.TrimEnd('/');
            }
            if (!_addedPaths.TryAdd(path, 0))
            {
                return true;
            }

            var targetPath = path;
            _ = Task.Run(async () =>
            {
                try
                {
                    Info("回填：等待新增路径入库 path={0}", targetPath);
                    await Task.Delay(TimeSpan.FromSeconds(GetRootDelaySeconds()), _life.Token).ConfigureAwait(false);
                    var count = await AddedPathRestoreTracker.RunAsync(targetPath, QueryAddedLeaves,
                        id => Trigger(id, false), 120, TimeSpan.FromSeconds(5), _life.Token).ConfigureAwait(false);
                    if (count == 0)
                    {
                        Warn("回填：新增路径等待超时，未找到可回填影片/分集 path={0}", targetPath);
                    }
                    else
                    {
                        Info("回填：新增路径跟踪结束，已调度 {0} 条 path={1}", count, targetPath);
                    }
                }
                catch (OperationCanceledException)
                {
                    // 卸载时取消路径等待。
                }
                catch (Exception ex)
                {
                    Error("回填：新增路径跟踪失败 path={0}: {1}", targetPath, ex);
                }
                finally
                {
                    byte ignored;
                    _addedPaths.TryRemove(targetPath, out ignored);
                }
            });
            return true;
        }

        private IEnumerable<BaseItem> QueryAddedLeaves(string path)
        {
            var exact = _libraryManager.GetItemList(new InternalItemsQuery
            {
                Path = path,
                IncludeItemTypes = new[] { "Movie", "Episode" }
            });
            if (exact != null)
            {
                foreach (var item in exact)
                {
                    yield return item;
                }
            }

            // 查询条件下推，只查新增目录，不读取整个媒体库再过滤。
            var children = _libraryManager.GetItemList(new InternalItemsQuery
            {
                PathStartsWith = path.TrimEnd('/') + "/",
                IncludeItemTypes = new[] { "Movie", "Episode" }
            });
            if (children != null)
            {
                foreach (var item in children)
                {
                    yield return item;
                }
            }
        }

        /// <summary>
        /// 按条目类型排延迟：电影/分集 3s，剧集根/季/合集/库文件夹 12s，其他类型不排。
        /// </summary>
        /// <param name="item">条目。</param>
        private void ScheduleItem(BaseItem item)
        {
            var kind = MediaInfoRestoreKindClassifier.Classify(item);

            if (kind == MediaInfoRestoreKind.Leaf)
            {
                Schedule(item.InternalId, GetEpisodeDelaySeconds(), false);
                return;
            }

            if (kind == MediaInfoRestoreKind.Root)
            {
                // 根级更新常常只带根、不带子项，光对根回填等于什么都没做 → 必须排整棵树。
                // 库级（CollectionFolder）刷新同理：RefreshItem.Id 是库文件夹，只有递归整树
                // 才能覆盖到库下的每个 Movie/Episode（用户验收第 9 步「emby更新媒体数据」）。
                Schedule(item.InternalId, GetRootDelaySeconds(), true);
                return;
            }

            Debug("回填跳过：类型不处理 {0} itemId={1}", item.GetType().Name, item.InternalId);
        }

        /// <summary>
        /// late-wins 排队：同一个 item 的新请求会取消旧的（旧请求手里的数据已过期）。
        /// </summary>
        /// <param name="itemId">内部 id。</param>
        /// <param name="delaySeconds">延迟秒数。</param>
        /// <param name="tree">是否递归整棵树。</param>
        /// <returns>成功排入返回 true。</returns>
        private bool Schedule(long itemId, int delaySeconds, bool tree)
        {
            if (_disposed)
            {
                return false;
            }

            // 与 _life 联动：Dispose 时一次性取消所有等待中的任务。
            var cts = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);

            _pending.AddOrUpdate(
                itemId,
                cts,
                (key, previous) =>
                {
                    CancelQuietly(previous);
                    Debug("回填 late-wins：取消前一次等待 itemId={0}", key);
                    return cts;
                });

            var delay = delaySeconds < 0 ? 0 : delaySeconds;

            // 不 await：异常由 RunAsync 自己吞掉。这里必须立刻返回 —— 本方法跑在 Emby 的请求线程上。
            _ = Task.Run(() => RunAsync(itemId, delay, tree, cts));
            return true;
        }

        /// <summary>延迟 → 抢槽 → 执行 → 释放。**顺序与 finally 层级都不能改**（见类注释四条纪律）。</summary>
        /// <param name="itemId">内部 id。</param>
        /// <param name="delaySeconds">延迟秒数。</param>
        /// <param name="tree">是否递归整棵树。</param>
        /// <param name="cts">本次任务自己的取消源（已与 _life 联动）。</param>
        private async Task RunAsync(long itemId, int delaySeconds, bool tree, CancellationTokenSource cts)
        {
            var token = cts.Token;

            try
            {
                // 纪律一：先睡，再抢槽。
                if (delaySeconds > 0)
                {
                    await Task.Delay(TimeSpan.FromSeconds(delaySeconds), token).ConfigureAwait(false);
                }

                // 纪律二：WaitAsync 必须带 token。
                await _slots.WaitAsync(token).ConfigureAwait(false);

                // 只有拿到槽才进这一层 finally —— 纪律三。
                try
                {
                    Interlocked.Increment(ref _inFlight);
                    Restore(itemId, tree);
                }
                finally
                {
                    Interlocked.Decrement(ref _inFlight);
                    _slots.Release();
                }
            }
            catch (OperationCanceledException)
            {
                // late-wins 取消或插件卸载：吞掉。**绝不进上面那层 finally**，否则会 Release 一个没拿到的槽。
                Debug("回填已取消（late-wins 或卸载）itemId={0}", itemId);
            }
            catch (Exception ex)
            {
                Error("回填失败 itemId={0}: {1}", itemId, ex);
            }
            finally
            {
                CancelQuietly(cts);
                cts.Dispose();

                CancellationTokenSource current;
                if (_pending.TryGetValue(itemId, out current) && ReferenceEquals(current, cts))
                {
                    CancellationTokenSource removed;
                    _pending.TryRemove(itemId, out removed);
                }
            }
        }

        /// <summary>真正的回填动作（已在槽内执行）。</summary>
        /// <param name="itemId">内部 id。</param>
        /// <param name="tree">是否递归整棵树。</param>
        private void Restore(long itemId, bool tree)
        {
            var item = _libraryManager == null ? null : _libraryManager.GetItemById(itemId);
            if (item == null)
            {
                Debug("回填：条目已消失 itemId={0}", itemId);
                return;
            }

            if (tree)
            {
                RestoreTree(itemId);
                return;
            }

            RestoreLeaf(item);
        }

        /// <summary>
        /// 根级：把整棵树的叶子排一遍（共用当前这一个槽，顺序执行），避免「根刷新只带根」时什么都没补到。
        /// </summary>
        /// <param name="rootId">根条目内部 id。</param>
        private void RestoreTree(long rootId)
        {
            BaseItem[] children;
            try
            {
                children = _libraryManager.GetItemList(new InternalItemsQuery
                {
                    // 用 ParentIds 而不是 ParentId：4.8.5 的 InternalItemsQuery **没有** ParentId 属性，
                    // 它只有 `Parent`（BaseItem，setter 内部就是给 ParentIds 赋值）与 ParentIds。
                    // 直接写 ParentIds 两个版本都在，且不需要先反查出一个 BaseItem 实例。
                    ParentIds = new[] { rootId },
                    Recursive = true,
                    IncludeItemTypes = new[] { "Episode", "Movie" }
                });
            }
            catch (Exception ex)
            {
                Error("回填：拉取子树失败 rootId={0}: {1}", rootId, ex);
                return;
            }

            if (children == null || children.Length == 0)
            {
                Debug("回填：子树为空 rootId={0}", rootId);
                return;
            }

            var count = children.Length;
            if (count > MaxTreeItems)
            {
                Warn("回填：子树过大 {0} 项，只处理前 {1} 项 rootId={2}", count, MaxTreeItems, rootId);
                count = MaxTreeItems;
            }

            Info("回填：根级整树 rootId={0} 子项={1}", rootId, count);

            for (var i = 0; i < count; i++)
            {
                if (_disposed || _life.IsCancellationRequested)
                {
                    return;
                }

                var child = children[i];
                if (child == null || string.IsNullOrEmpty(child.Path))
                {
                    continue;
                }

                try
                {
                    RestoreLeaf(child);
                }
                catch (Exception ex)
                {
                    Error("回填：子项失败 itemId={0}: {1}", child.InternalId, ex);
                }
            }
        }

        /// <summary>
        /// 单条目：问 VICETK 要目标 → 应用。三级降级都不成时**什么都不做**（mode=none 时绝不自己起 ffprobe）。
        /// </summary>
        /// <param name="item">条目。</param>
        private void RestoreLeaf(BaseItem item)
        {
            if (item == null || string.IsNullOrEmpty(item.Path))
            {
                return;
            }

            var client = LinkClient.ForMediaInfo(_logger, _jsonSerializer);
            if (client == null)
            {
                Debug("回填跳过：VicetkUrl 未配置");
                return;
            }

            var target = client.GetMediaInfoAsync(item.Path).GetAwaiter().GetResult();
            if (target == null)
            {
                Debug("回填跳过：VICETK 无有效响应 path={0}", item.Path);
                return;
            }

            if (target.IsNone)
            {
                // 关键：mode=none 交给 Emby 自己的 PlaybackInfo。我们不再探一次（双倍占 115 额度、结果可能不一致）。
                Debug("回填跳过：mode=none，P3 交给 Emby 自身 itemId={0}", item.InternalId);
                return;
            }

            var result = _applier.Apply(item.InternalId, target);
            Info(
                "[回填] itemId={0} name={1} mode={2} reason={3} old={4} new={5} written={6}",
                item.InternalId,
                item.Name,
                result.Mode,
                result.Reason,
                result.OldCount,
                result.NewCount,
                result.WrittenCount);
        }

        /// <summary>停止服务：取消所有等待中的任务并清空队列。**不释放静态信号量**（它跨实例存活）。</summary>
        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _started = false;

            try
            {
                _life.Cancel();
            }
            catch (Exception)
            {
                // 取消失败无所谓，下面还会逐个取消
            }

            foreach (var pair in _pending)
            {
                CancelQuietly(pair.Value);
            }

            _pending.Clear();
        }

        private static void CancelQuietly(CancellationTokenSource cts)
        {
            if (cts == null)
            {
                return;
            }

            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // 已经跑完并释放了
            }
            catch (Exception)
            {
                // 取消失败不影响主链路
            }
        }

        private static string GetVicetkUrl()
        {
            var configuration = Plugin.Instance == null ? null : Plugin.Instance.Configuration;
            return configuration == null ? null : configuration.VicetkUrl;
        }

        private static int GetEpisodeDelaySeconds()
        {
            var configuration = Plugin.Instance == null ? null : Plugin.Instance.Configuration;
            if (configuration == null || configuration.RestoreDelayEpisodeSeconds <= 0)
            {
                return DefaultEpisodeDelaySeconds;
            }

            return configuration.RestoreDelayEpisodeSeconds;
        }

        private static int GetRootDelaySeconds()
        {
            var configuration = Plugin.Instance == null ? null : Plugin.Instance.Configuration;
            if (configuration == null || configuration.RestoreDelayRootSeconds <= 0)
            {
                return DefaultRootDelaySeconds;
            }

            return configuration.RestoreDelayRootSeconds;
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
