using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Emby.Plugin.Link.ChineseSearch;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Logging;

namespace Emby.Plugin.Link.Search
{
    /// <summary>
    /// 中文检索索引的宿主服务：启动 30 秒后异步全量重建；订阅 <c>ILibraryManager</c>
    /// 条目事件做增量 Upsert/Remove；对搜索 prefix 暴露线程安全的查询入口。
    /// </summary>
    /// <remarks>
    /// <para><b>重建触发选型</b>（T06 方案验收裁定）：事件驱动主干 + 每 10 分钟 Timer 对账兜底。</para>
    /// <para><b>线程模型</b>：
    /// <list type="bullet">
    /// <item><see cref="ChineseSearchIndex"/> 自带 <c>ReaderWriterLockSlim</c>，读多写少安全；</item>
    /// <item>全量重建用 <c>_rebuildGate</c>（SemaphoreSlim 1,1）互斥，<c>WaitAsync(0)</c> 抢不到锁就放弃；</item>
    /// <item><c>_indexing</c>（AsyncLocal）挡重建期间的事件洪水（<c>GetItemList</c> 全量拉取会触发批量
    /// ItemUpdated），AsyncLocal 而非普通 bool 是因为 drain 循环里可能跨 await，执行上下文流动不丢；</item>
    /// <item>事件消费单一循环 + 500ms 去抖聚批：改一个片名会连发 3–5 个 ItemUpdated（metadata+nfo+image），同 Id 后者覆盖前者。</item>
    /// </list></para>
    /// <para><b>Person 不进索引</b>：真机 2044 条 Person（占 83%）全是噪声，演员走 <c>PeopleNames</c>。</para>
    /// </remarks>
    public sealed class ChineseSearchService : IDisposable
    {
        /// <summary>启动后首次全量重建的延迟（秒）。等 Emby 完成库扫描/恢复，避免抢启动期 SQLite 读锁。</summary>
        private const int StartupDelaySeconds = 30;

        /// <summary>对账周期（分钟）。只兜「事件丢失」（Emby 重启窗口期），不做主干。</summary>
        private const int ReconcileMinutes = 10;

        /// <summary>事件去抖窗口（毫秒）。</summary>
        private const int DebounceMilliseconds = 500;

        /// <summary>单次 drain 批处理的最大条目数，防御事件风暴失控。</summary>
        private const int MaxDrainBatch = 2000;

        private readonly ILibraryManager _libraryManager;
        private readonly ILogger _logger;
        private readonly ChineseSearchIndex _index = new ChineseSearchIndex();
        private readonly ConcurrentQueue<PendingChange> _queue = new ConcurrentQueue<PendingChange>();
        private readonly SemaphoreSlim _drainSignal = new SemaphoreSlim(0);
        private readonly SemaphoreSlim _rebuildGate = new SemaphoreSlim(1, 1);
        private readonly AsyncLocal<bool> _indexing = new AsyncLocal<bool>();

        private Timer _reconcileTimer;
        private Task _drainLoop;
        private long _lastRebuildMs;
        private bool _disposed;

        /// <summary>
        /// Initializes a new instance of the <see cref="ChineseSearchService"/> class.
        /// </summary>
        /// <param name="libraryManager">媒体库管理器（DI 注入）。</param>
        /// <param name="logManager">日志管理器。</param>
        public ChineseSearchService(ILibraryManager libraryManager, ILogManager logManager)
        {
            _libraryManager = libraryManager;
            _logger = logManager == null ? null : logManager.GetLogger("Link.Search");
        }

        /// <summary>索引是否就绪（首建完成）。false 时搜索 prefix 直通原生 FTS。</summary>
        public bool Ready { get; private set; }

        /// <summary>当前索引文档数（诊断用）。</summary>
        public int DocumentCount
        {
            get { return _index.Count; }
        }

        /// <summary>
        /// 启动服务：订阅条目事件、启动消费循环、安排 30 秒后异步首建、安排对账 Timer。
        /// 立即返回，不阻塞 Emby 启动。
        /// </summary>
        public void Start()
        {
            _libraryManager.ItemAdded += OnItemAdded;
            _libraryManager.ItemUpdated += OnItemUpdated;
            _libraryManager.ItemRemoved += OnItemRemoved;

            // 表加载（约 7ms）也放后台，不占启动路径
            Task.Run(async () =>
            {
                try
                {
                    PinyinTable.EnsureLoaded();
                    _logger.Info(
                        "Search: 词表加载完成 py={0} poly={1} t2s={2} 耗时={3}ms",
                        PinyinTable.PinyinCount,
                        PinyinTable.PolyphoneCount,
                        PinyinTable.T2SCount,
                        PinyinTable.LoadMilliseconds.ToString(CultureInfo.InvariantCulture));
                }
                catch (Exception ex)
                {
                    // 词表加载失败只降级拼音/繁体通道，英文/数字/简体通道仍可用
                    _logger.Error("Search: 词表加载失败（拼音/繁体通道降级）: {0}", ex.Message);
                }
            });

            _drainLoop = Task.Run(DrainLoopAsync);

            _reconcileTimer = new Timer(
                OnReconcileTick,
                null,
                TimeSpan.FromMinutes(ReconcileMinutes),
                TimeSpan.FromMinutes(ReconcileMinutes));

            Task.Run(StartupRebuildAsync);
        }

        /// <summary>
        /// 搜索 prefix 的入口。线程安全；异常向上抛由 prefix 捕获（fail-open）。
        /// </summary>
        /// <param name="term">查询词（原始，未归一化）。</param>
        /// <param name="limit">结果上限。</param>
        /// <returns>按分数降序的命中列表；无命中为空列表。</returns>
        public List<SearchHit> Search(string term, int limit)
        {
            return _index.Search(term, limit);
        }

        /// <inheritdoc />
        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;

            _libraryManager.ItemAdded -= OnItemAdded;
            _libraryManager.ItemUpdated -= OnItemUpdated;
            _libraryManager.ItemRemoved -= OnItemRemoved;

            var timer = _reconcileTimer;
            _reconcileTimer = null;
            if (timer != null)
            {
                try
                {
                    timer.Dispose();
                }
                catch
                {
                    // Dispose 里的异常无处可去
                }
            }

            Ready = false;

            // 放行消费循环使其退出
            _drainSignal.Release();
        }

        // ------------------------------------------------------------------
        // 事件订阅（LibraryManagerEventsHelper 同款模式）
        // ------------------------------------------------------------------

        private void OnItemAdded(object sender, ItemChangeEventArgs e)
        {
            Enqueue(e, ChangeKind.Upsert);
        }

        private void OnItemUpdated(object sender, ItemChangeEventArgs e)
        {
            Enqueue(e, ChangeKind.Upsert);
        }

        private void OnItemRemoved(object sender, ItemChangeEventArgs e)
        {
            Enqueue(e, ChangeKind.Remove);
        }

        private void Enqueue(ItemChangeEventArgs e, ChangeKind kind)
        {
            if (_disposed || e == null)
            {
                return;
            }

            // 重建期间的批量事件全部忽略：rebuild 本身是全量覆盖，事件重放没有意义
            if (_indexing.Value)
            {
                return;
            }

            var item = e.Item;
            if (item == null)
            {
                return;
            }

            if (kind != ChangeKind.Remove && string.IsNullOrWhiteSpace(item.Name))
            {
                return;
            }

            _queue.Enqueue(new PendingChange(item.InternalId, kind));
            _drainSignal.Release();
        }

        // ------------------------------------------------------------------
        // 消费循环
        // ------------------------------------------------------------------

        private async Task DrainLoopAsync()
        {
            while (!_disposed)
            {
                try
                {
                    await _drainSignal.WaitAsync().ConfigureAwait(false);
                    if (_disposed)
                    {
                        return;
                    }

                    // 去抖：等风暴过去再聚批
                    await Task.Delay(DebounceMilliseconds).ConfigureAwait(false);

                    var seen = new Dictionary<long, ChangeKind>();
                    while (seen.Count < MaxDrainBatch && _queue.TryDequeue(out var change))
                    {
                        seen[change.Id] = change.Kind;
                    }

                    foreach (var pair in seen)
                    {
                        ApplyChange(pair.Key, pair.Value);
                    }

                    if (seen.Count > 0)
                    {
                        _logger.Debug("Search: 增量应用 {0} 条，索引现有 {1} 条", seen.Count, _index.Count);
                    }
                }
                catch (Exception ex)
                {
                    // 消费循环绝不能死：异常吞掉继续下一轮
                    _logger.Error("Search: 事件消费异常（已忽略）: {0}", ex.Message);
                }
            }
        }

        private void ApplyChange(long id, ChangeKind kind)
        {
            try
            {
                if (kind == ChangeKind.Remove)
                {
                    _index.Remove(id);
                    return;
                }

                var item = _libraryManager.GetItemById(id);
                if (item == null || string.IsNullOrWhiteSpace(item.Name))
                {
                    _index.Remove(id);
                    return;
                }

                var doc = SearchDocMapper.Map(item, _libraryManager);
                if (doc != null)
                {
                    _index.Upsert(doc);
                }
            }
            catch (Exception ex)
            {
                _logger.Debug("Search: 增量更新 {0} 失败（已忽略）: {1}", id, ex.Message);
            }
        }

        // ------------------------------------------------------------------
        // 全量重建
        // ------------------------------------------------------------------

        private async Task StartupRebuildAsync()
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(StartupDelaySeconds)).ConfigureAwait(false);
                await RebuildAllAsync("startup").ConfigureAwait(false);
                Ready = true;
                _logger.Info(
                    "Search: 索引就绪 docs={0} keys={1} rebuild={2}ms",
                    _index.Count,
                    _index.KeyCount,
                    _lastRebuildMs.ToString(CultureInfo.InvariantCulture));
            }
            catch (Exception ex)
            {
                // Ready 保持 false，prefix 直通，Emby 原生搜索继续工作
                _logger.Error("Search: 启动重建失败（中文搜索降级为原生 FTS）: {0}", ex);
            }
        }

        private void OnReconcileTick(object state)
        {
            if (_disposed || !Ready)
            {
                return;
            }

            // fire-and-forget；异常在 RebuildAllAsync 内部吞
            var task = RebuildAllAsync("reconcile");
            if (task != null)
            {
                task.ContinueWith(
                    t => _logger.Debug("Search: reconcile 观察: {0}", t.Exception == null ? "ok" : t.Exception.Message),
                    TaskContinuationOptions.OnlyOnFaulted);
            }
        }

        /// <summary>
        /// 全量重建。天然幂等；<c>_rebuildGate.WaitAsync(0)</c> 抢不到锁说明已有重建在跑，直接放弃。
        /// </summary>
        /// <param name="reason">触发原因（startup / reconcile），只进日志。</param>
        private async Task RebuildAllAsync(string reason)
        {
            if (_indexing.Value)
            {
                return;
            }

            _indexing.Value = true;
            try
            {
                if (!await _rebuildGate.WaitAsync(0).ConfigureAwait(false))
                {
                    return;
                }

                try
                {
                    var sw = Stopwatch.StartNew();
                    var docs = CollectDocs();
                    _index.Rebuild(docs);
                    _lastRebuildMs = sw.ElapsedMilliseconds;
                    _logger.Info(
                        "Search: 全量重建完成 reason={0} docs={1} 耗时={2}ms",
                        reason,
                        docs.Count,
                        _lastRebuildMs.ToString(CultureInfo.InvariantCulture));
                }
                finally
                {
                    _rebuildGate.Release();
                }
            }
            finally
            {
                _indexing.Value = false;
            }
        }

        /// <summary>
        /// 全量取数。走 <c>ILibraryManager.GetItemList</c>——会被我们自己的 prefix 拦截吗？
        /// 不会：query.SearchTerm == null 且 ItemIds 空，幂等判据第二行（IsNullOrEmpty）直通。
        /// </summary>
        /// <returns>检索文档列表。</returns>
        private List<SearchDoc> CollectDocs()
        {
            var items = _libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { "Movie", "Series", "Season", "Episode", "BoxSet" },
                Recursive = true
            });

            var docs = new List<SearchDoc>(items == null ? 0 : items.Length);
            if (items == null)
            {
                return docs;
            }

            foreach (var item in items)
            {
                var doc = SearchDocMapper.Map(item, _libraryManager);
                if (doc != null)
                {
                    docs.Add(doc);
                }
            }

            // 人员查询的实测成本（team-lead 2026-12-06 要求的数字）：
            // rebuild 一次全量拉取的 GetItemPeople 累计耗时与次数，写日志留痕。
            // 若未来这个数超过 50ms 再考虑 itemPeople2 批量查询，否则不值得。
            var (peopleMs, peopleCount) = SearchDocMapper.DrainPeopleQueryStats();
            if (peopleCount > 0)
            {
                _logger.Info(
                    "Search: 人员点查统计 {0} 次 / {1}ms（均值 {2:F2} ms/次）",
                    peopleCount,
                    peopleMs.ToString(CultureInfo.InvariantCulture),
                    (double)peopleMs / peopleCount);
            }

            return docs;
        }

        // ------------------------------------------------------------------
        // 内部类型
        // ------------------------------------------------------------------

        private enum ChangeKind
        {
            Upsert,
            Remove
        }

        private struct PendingChange
        {
            public readonly long Id;
            public readonly ChangeKind Kind;

            public PendingChange(long id, ChangeKind kind)
            {
                Id = id;
                Kind = kind;
            }
        }
    }
}
