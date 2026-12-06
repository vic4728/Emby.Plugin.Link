using System;
using System.Collections.Generic;
using Xunit;

namespace Emby.Plugin.Link.Tests
{
    /// <summary>
    /// T03 播放三件套纯逻辑单测（规格 §7 U-3/U-4/U-5/U-7 + 边沿）。
    /// <see cref="Emby.Plugin.Link.Events.PlaybackGuards"/> 系列全部零 Emby 依赖，源码链接直测。
    /// </summary>
    public sealed class PlaybackGuardsTests
    {
        // ---------- U-3：IsPaused 边沿检测 ----------

        [Fact]
        public void Edge_FalseToTrue_IsPaused()
        {
            Assert.Equal(Events.PlaybackEdge.Kind.Paused, Events.PlaybackEdge.Detect(false, true));
        }

        [Fact]
        public void Edge_TrueToFalse_IsResumed()
        {
            Assert.Equal(Events.PlaybackEdge.Kind.Resumed, Events.PlaybackEdge.Detect(true, false));
        }

        [Fact]
        public void Edge_SameLevel_ProducesNone()
        {
            // 连续两个 true 电平 → 不是边沿（U-3 断言）
            Assert.Equal(Events.PlaybackEdge.Kind.None, Events.PlaybackEdge.Detect(true, true));
            Assert.Equal(Events.PlaybackEdge.Kind.None, Events.PlaybackEdge.Detect(false, false));
        }

        [Fact]
        public void Edge_FirstObservation_IsNone()
        {
            // 首个观测点没有「上一次」可比，不产事件
            Assert.Equal(Events.PlaybackEdge.Kind.None, Events.PlaybackEdge.Detect(null, true));
            Assert.Equal(Events.PlaybackEdge.Kind.None, Events.PlaybackEdge.Detect(null, false));
        }

        // ---------- U-4：halfway 去重 ----------

        [Fact]
        public void Halfway_SameSession_SecondMarkFails()
        {
            var tracker = new Events.HalfwayTracker();
            Assert.True(tracker.TryMark(42, "sess-1"));
            Assert.False(tracker.TryMark(42, "sess-1"));
        }

        [Fact]
        public void Halfway_DifferentSessions_EachReportsOnce()
        {
            var tracker = new Events.HalfwayTracker();
            Assert.True(tracker.TryMark(42, "sess-1"));
            Assert.True(tracker.TryMark(42, "sess-2"));
        }

        [Fact]
        public void Halfway_ResetItem_AllowsNewSession()
        {
            var tracker = new Events.HalfwayTracker();
            Assert.True(tracker.TryMark(42, "sess-1"));
            tracker.ResetItem(42);
            Assert.True(tracker.TryMark(42, "sess-1"));
        }

        // ---------- U-5：halfway 阈值边界 ----------

        [Fact]
        public void Halfway_Threshold_499NoEvent_500Event()
        {
            long runTime = 1000;
            Assert.False(Events.HalfwayThreshold.IsHalfway(499, runTime));
            Assert.True(Events.HalfwayThreshold.IsHalfway(500, runTime));
        }

        [Fact]
        public void Halfway_ZeroRuntime_NoDivideByZero()
        {
            Assert.False(Events.HalfwayThreshold.IsHalfway(500, 0));
            Assert.False(Events.HalfwayThreshold.IsHalfway(500, null));
            Assert.False(Events.HalfwayThreshold.IsHalfway(null, 1000));
        }

        // ---------- U-7：限流 ----------

        [Fact]
        public void RateLimit_OnePerSecond_AllowsFirstBlocksRest()
        {
            var ticks = new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
            var limiter = new Events.ProgressRateLimiter(1, () => ticks);

            Assert.True(limiter.TryAcquire(42));
            Assert.False(limiter.TryAcquire(42));
            Assert.False(limiter.TryAcquire(42));
        }

        [Fact]
        public void RateLimit_NextSecond_ResetsQuota()
        {
            var ticks = new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
            var limiter = new Events.ProgressRateLimiter(1, () => ticks);
            Assert.True(limiter.TryAcquire(42));
            Assert.False(limiter.TryAcquire(42));

            // 时钟推进 1 秒 → 配额重置
            ticks = ticks.AddSeconds(1);
            Assert.True(limiter.TryAcquire(42));
        }

        [Fact]
        public void RateLimit_DifferentItems_Independent()
        {
            var ticks = new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
            var limiter = new Events.ProgressRateLimiter(1, () => ticks);
            Assert.True(limiter.TryAcquire(1));
            Assert.True(limiter.TryAcquire(2));
            Assert.False(limiter.TryAcquire(1));
        }

        [Fact]
        public void RateLimit_ZeroLimit_Unlimited()
        {
            var limiter = new Events.ProgressRateLimiter(0, () => DateTime.UtcNow);
            for (var i = 0; i < 10; i++)
            {
                Assert.True(limiter.TryAcquire(42));
            }
        }
    }
}
