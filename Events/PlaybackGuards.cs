using System;
using System.Collections.Generic;
using System.Globalization;

namespace Emby.Plugin.Link.Events
{
    /// <summary>
    /// 播放事件的三件纯逻辑（R18 播放风暴三件套的可测试核心）：
    /// <list type="bullet">
    /// <item><see cref="PlaybackEdge"/>：IsPaused **边沿检测**（规格 §2 #2/#3：pause 是 false→true 边沿，
    /// 「从暂停继续」是 true→false 边沿并作为新的 playback.start 上报；连续同电平不是事件）。</item>
    /// <item><see cref="HalfwayTracker">：**仅 Episode**、`PositionTicks/RunTimeTicks >= 0.5`、
    /// 按 `(itemId, sessionId)` 去重一次播放只报一次（R18 第三件）。</item>
    /// <item><see cref="ProgressRateLimiter">：单 item QPS 限流（R18 第二件，配置
    /// `PlaybackRateLimitPerItem` 次/秒）。</item>
    /// </list>
    /// 三个类都是**零 Emby 依赖纯逻辑**（只吃 id/tick 数字），单测直接源码链接（规格 §7 测试基建纪律）。
    /// </summary>
    public static class PlaybackEdge
    {
        /// <summary>边沿检测结果：无事件 / 暂停 / 从暂停继续。</summary>
        public enum Kind
        {
            /// <summary>电平未变化，不产事件。</summary>
            None = 0,

            /// <summary>false→true：暂停开始。</summary>
            Paused = 1,

            /// <summary>true→false：从暂停继续（作为 playback.start 上报）。</summary>
            Resumed = 2
        }

        /// <summary>
        /// 判定本次 IsPaused 相对上次的边沿。
        /// </summary>
        /// <param name="previousPaused">上一次已记录的电平（null = 尚无记录，首次不产事件）。</param>
        /// <param name="currentPaused">本次电平。</param>
        /// <returns>边沿类型。</returns>
        public static Kind Detect(bool? previousPaused, bool currentPaused)
        {
            if (!previousPaused.HasValue)
            {
                // 首个观测点没有「上一次」可比，不产边沿事件（PlaybackStart 事件由 PlaybackStart 事件源负责）
                return Kind.None;
            }

            if (!previousPaused.Value && currentPaused)
            {
                return Kind.Paused;
            }

            if (previousPaused.Value && !currentPaused)
            {
                return Kind.Resumed;
            }

            return Kind.None;
        }
    }

    /// <summary>
    /// halfway 去重表：`(itemId, playSessionId)` → 是否已报过。
    /// 一次播放（同一 PlaySessionId）只报一次；换 session（重新播放）重置。
    /// 条目量小（活动中的播放会话数），`MaxEntries` 防极端泄漏。
    /// </summary>
    public sealed class HalfwayTracker
    {
        private readonly HashSet<string> _reported = new HashSet<string>(StringComparer.Ordinal);
        private readonly object _lock = new object();

        /// <summary>去重表容量上限（超过先清最旧——简单策略：整表清空。活动会话数不可能触达）。</summary>
        public const int MaxEntries = 1000;

        /// <summary>
        /// 尝试登记一次 halfway。**首次返回 true**（应上报），重复返回 false。
        /// </summary>
        /// <param name="itemId">条目内部 id。</param>
        /// <param name="playSessionId">播放会话 id（空视为 "unknown"，同 item 空 session 互相去重）。</param>
        /// <returns>首次到达 halfway 返回 true。</returns>
        public bool TryMark(long itemId, string playSessionId)
        {
            var key = itemId.ToString(CultureInfo.InvariantCulture)
                + "|" + (playSessionId ?? string.Empty);
            lock (_lock)
            {
                if (_reported.Contains(key))
                {
                    return false;
                }

                if (_reported.Count >= MaxEntries)
                {
                    // 极端防泄漏：整表清空重来（丢的是「已报过」的记忆，最多导致多报一次 halfway，可接受）
                    _reported.Clear();
                }

                _reported.Add(key);
                return true;
            }
        }

        /// <summary>清除某 item 的去重记录（播放停止时调用；换片后同 item 重新播放要能再报）。</summary>
        /// <param name="itemId">条目内部 id。</param>
        public void ResetItem(long itemId)
        {
            var prefix = itemId.ToString(CultureInfo.InvariantCulture) + "|";
            lock (_lock)
            {
                var toRemove = new List<string>();
                foreach (var key in _reported)
                {
                    if (key.StartsWith(prefix, StringComparison.Ordinal))
                    {
                        toRemove.Add(key);
                    }
                }

                foreach (var key in toRemove)
                {
                    _reported.Remove(key);
                }
            }
        }

        /// <summary>当前记录数（诊断/单测用）。</summary>
        public int Count
        {
            get
            {
                lock (_lock)
                {
                    return _reported.Count;
                }
            }
        }
    }

    /// <summary>
    /// 单 item 播放进度限流器（R18）：同一 item 每秒最多 <c>limit</c> 次。
    /// 滑动窗口按秒分桶实现（够用且 O(1)）：记「当前秒」与「当前秒已放行数」。
    /// </summary>
    public sealed class ProgressRateLimiter
    {
        private readonly int _limit;
        private readonly Func<DateTime> _clock;
        private readonly Dictionary<long, Bucket> _buckets = new Dictionary<long, Bucket>();
        private readonly object _lock = new object();

        /// <summary>构造限流器。</summary>
        /// <param name="limit">每秒放行上限（&lt;=0 时视为不限流——TryAcquire 恒 true）。</param>
        /// <param name="clock">时钟注入（单测用；生产传 UtcNow）。</param>
        public ProgressRateLimiter(int limit, Func<DateTime> clock)
        {
            _limit = limit;
            _clock = clock ?? (() => DateTime.UtcNow);
        }

        /// <summary>是否放行本次进度上报。</summary>
        /// <param name="itemId">条目内部 id。</param>
        /// <returns>放行 true；本秒配额已满返回 false。</returns>
        public bool TryAcquire(long itemId)
        {
            if (_limit <= 0)
            {
                return true;
            }

            var nowSecond = _clock().Ticks / TimeSpan.TicksPerSecond;
            lock (_lock)
            {
                Bucket bucket;
                if (!_buckets.TryGetValue(itemId, out bucket) || bucket.Second != nowSecond)
                {
                    // 换秒或首次：重置配额。字典条目按 item 覆盖，不膨胀。
                    _buckets[itemId] = new Bucket { Second = nowSecond, Count = 1 };
                    return true;
                }

                if (bucket.Count >= _limit)
                {
                    return false;
                }

                bucket.Count++;
                return true;
            }
        }

        private sealed class Bucket
        {
            internal long Second;
            internal int Count;
        }
    }

    /// <summary>
    /// halfway 阈值判定（U-5 边界用例的纯函数）：
    /// `PositionTicks / RunTimeTicks >= 0.5`；RunTimeTicks 无值或 &lt;=0 时**不产事件**（不除零）。
    /// </summary>
    /// <param name="positionTicks">当前进度。</param>
    /// <param name="runTimeTicks">总时长。</param>
    /// <returns>到达 halfway 返回 true。</returns>
    public static class HalfwayThreshold
    {
        /// <summary>判定是否到达 halfway。</summary>
        /// <param name="positionTicks">当前进度 ticks。</param>
        /// <param name="runTimeTicks">总时长 ticks。</param>
        /// <returns>到达（&gt;=0.5）返回 true。</returns>
        public static bool IsHalfway(long? positionTicks, long? runTimeTicks)
        {
            if (!positionTicks.HasValue || !runTimeTicks.HasValue || runTimeTicks.Value <= 0)
            {
                return false;
            }

            // 双 long 相除前转 double：ticks 量级（1e12+）平方会溢出，不能交叉相乘
            var ratio = (double)positionTicks.Value / (double)runTimeTicks.Value;
            return ratio >= 0.5d;
        }
    }
}
