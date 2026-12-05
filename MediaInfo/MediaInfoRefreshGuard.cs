using System;
using System.Collections.Concurrent;

namespace Emby.Plugin.Link.Media
{
    /// <summary>
    /// 刷新/事件抑制表。**纯逻辑，无任何 Emby 依赖**，便于单测。
    ///
    /// 两张**互不相通**的表（TTL 不同，合并会出事，见设计文档 §7.4）：
    /// <list type="bullet">
    /// <item><see cref="Suppress"/> 默认 5s：语义是「接下来这个 item 的 ItemUpdated 是我自己写的，
    /// 别当成外部变更」。写入 <c>SaveMediaStreams</c> / <c>SetImage</c> / <c>UpdateToRepository</c> 之前调用。</item>
    /// <item><see cref="SuppressRefresh"/> 默认 30s：语义是「接下来这个 item 的刷新是自触发的，
    /// 别触发回填」。刷新排队 + ffprobe + 落库的完整周期比 5s 长得多，所以不能共用 5s。</item>
    /// </list>
    ///
    /// 为什么不能合并成一个大值：用 30s 当 <see cref="Suppress"/> 会吞掉用户 30s 内的真实编辑；
    /// 用 5s 当 <see cref="SuppressRefresh"/> 会漏抑制（ffprobe 慢时刷新还没开始抑制就过期了）。
    ///
    /// 过期条目惰性清理（读时判过期并移除），不设定时器：条目量小，足够。
    /// </summary>
    public sealed class MediaInfoRefreshGuard
    {
        /// <summary>默认「写入抑制」窗口（秒）。</summary>
        public const int DefaultSuppressSeconds = 5;

        /// <summary>默认「自触发刷新抑制」窗口（秒）。</summary>
        public const int DefaultRefreshSuppressSeconds = 30;

        /// <summary>进程内单例。控制器/Harmony 补丁/回填服务共用同一份状态。</summary>
        public static readonly MediaInfoRefreshGuard Instance = new MediaInfoRefreshGuard();

        private readonly ConcurrentDictionary<long, DateTime> _suppressedUntil =
            new ConcurrentDictionary<long, DateTime>();

        private readonly ConcurrentDictionary<long, DateTime> _suppressedRefreshUntil =
            new ConcurrentDictionary<long, DateTime>();

        private readonly Func<DateTime> _clock;

        /// <summary>用默认 TTL（5s / 30s）与系统 UTC 时钟构造。</summary>
        public MediaInfoRefreshGuard()
            : this(DefaultSuppressSeconds, DefaultRefreshSuppressSeconds, () => DateTime.UtcNow)
        {
        }

        /// <summary>用自定义 TTL 与系统 UTC 时钟构造。</summary>
        /// <param name="suppressSeconds">「写入抑制」窗口（秒）。</param>
        /// <param name="refreshSuppressSeconds">「自触发刷新抑制」窗口（秒）。</param>
        public MediaInfoRefreshGuard(int suppressSeconds, int refreshSuppressSeconds)
            : this(suppressSeconds, refreshSuppressSeconds, () => DateTime.UtcNow)
        {
        }

        /// <summary>用自定义 TTL 与自定义时钟构造（时钟注入只为单测，生产一律用 UTC 时钟）。</summary>
        /// <param name="suppressSeconds">「写入抑制」窗口（秒）。</param>
        /// <param name="refreshSuppressSeconds">「自触发刷新抑制」窗口（秒）。</param>
        /// <param name="clock">返回「当前时间」的委托。</param>
        public MediaInfoRefreshGuard(int suppressSeconds, int refreshSuppressSeconds, Func<DateTime> clock)
        {
            SuppressSeconds = suppressSeconds > 0 ? suppressSeconds : DefaultSuppressSeconds;
            RefreshSuppressSeconds = refreshSuppressSeconds > 0
                ? refreshSuppressSeconds
                : DefaultRefreshSuppressSeconds;
            _clock = clock ?? (() => DateTime.UtcNow);
        }

        /// <summary>「写入抑制」窗口（秒）。可由插件配置覆盖。</summary>
        public int SuppressSeconds { get; set; }

        /// <summary>「自触发刷新抑制」窗口（秒）。</summary>
        public int RefreshSuppressSeconds { get; set; }

        /// <summary>当前仍在有效期内的「写入抑制」条目数（诊断用）。</summary>
        public int SuppressedCount => CountValid(_suppressedUntil);

        /// <summary>当前仍在有效期内的「刷新抑制」条目数（诊断用）。</summary>
        public int PendingRefreshCount => CountValid(_suppressedRefreshUntil);

        /// <summary>标记「该 item 的写入由我自己发起」，使用默认 5s 窗口。</summary>
        /// <param name="itemId">Emby 内部 id（<c>BaseItem.InternalId</c>）。</param>
        public void Suppress(long itemId)
        {
            Suppress(itemId, SuppressSeconds);
        }

        /// <summary>标记「该 item 的写入由我自己发起」，自定义窗口。</summary>
        /// <param name="itemId">Emby 内部 id。</param>
        /// <param name="seconds">窗口秒数；&lt;= 0 时回退到 <see cref="SuppressSeconds"/>。</param>
        public void Suppress(long itemId, int seconds)
        {
            if (itemId == 0)
            {
                return;
            }

            var ttl = seconds > 0 ? seconds : SuppressSeconds;
            _suppressedUntil[itemId] = _clock().AddSeconds(ttl);
        }

        /// <summary>查询是否处于「写入抑制」窗口内（不消费）。</summary>
        /// <param name="itemId">Emby 内部 id。</param>
        /// <returns>窗口内返回 true；过期条目会被顺带移除。</returns>
        public bool IsSuppressed(long itemId)
        {
            if (itemId == 0)
            {
                return false;
            }

            DateTime expiresAt;
            if (!_suppressedUntil.TryGetValue(itemId, out expiresAt))
            {
                return false;
            }

            if (expiresAt > _clock())
            {
                return true;
            }

            DateTime removed;
            _suppressedUntil.TryRemove(itemId, out removed);
            return false;
        }

        /// <summary>标记「该 item 接下来的刷新是自触发的」，使用默认 30s 窗口。</summary>
        /// <param name="itemId">Emby 内部 id。</param>
        public void SuppressRefresh(long itemId)
        {
            SuppressRefresh(itemId, RefreshSuppressSeconds);
        }

        /// <summary>标记「该 item 接下来的刷新是自触发的」，自定义窗口。</summary>
        /// <param name="itemId">Emby 内部 id。</param>
        /// <param name="seconds">窗口秒数；&lt;= 0 时回退到 <see cref="RefreshSuppressSeconds"/>。</param>
        public void SuppressRefresh(long itemId, int seconds)
        {
            if (itemId == 0)
            {
                return;
            }

            var ttl = seconds > 0 ? seconds : RefreshSuppressSeconds;
            _suppressedRefreshUntil[itemId] = _clock().AddSeconds(ttl);
        }

        /// <summary>
        /// 读一次并**消费**（消费即失效）：命中有效窗口返回 true 并移除条目。
        /// <c>RefreshItemInterceptor</c> 前缀里调用它，命中即视为「自触发刷新」。
        /// </summary>
        /// <param name="itemId">Emby 内部 id。</param>
        /// <returns>仍在有效期内返回 true；过期或不存在返回 false。</returns>
        public bool TryConsumeRefreshSuppression(long itemId)
        {
            if (itemId == 0)
            {
                return false;
            }

            DateTime expiresAt;
            if (!_suppressedRefreshUntil.TryRemove(itemId, out expiresAt))
            {
                return false;
            }

            return expiresAt > _clock();
        }

        /// <summary>清掉某 item 的两张表里的条目。</summary>
        /// <param name="itemId">Emby 内部 id。</param>
        public void Clear(long itemId)
        {
            DateTime removed;
            _suppressedUntil.TryRemove(itemId, out removed);
            _suppressedRefreshUntil.TryRemove(itemId, out removed);
        }

        /// <summary>清空两张表（插件卸载 / 单测复位用）。</summary>
        public void ClearAll()
        {
            _suppressedUntil.Clear();
            _suppressedRefreshUntil.Clear();
        }

        private int CountValid(ConcurrentDictionary<long, DateTime> table)
        {
            var now = _clock();
            var count = 0;
            foreach (var pair in table)
            {
                if (pair.Value > now)
                {
                    count++;
                }
            }

            return count;
        }
    }
}
