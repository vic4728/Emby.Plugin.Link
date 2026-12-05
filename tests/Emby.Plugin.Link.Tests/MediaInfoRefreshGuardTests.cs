using System;
using System.Threading;
using Emby.Plugin.Link.Media;
using Xunit;

namespace Emby.Plugin.Link.Tests
{
    /// <summary>
    /// 「写入抑制」(5s) 与「自触发刷新抑制」(30s) 两张表的 TTL 行为。
    /// 绝大部分用例用可控时钟（<see cref="ManualClock"/>）保证确定性；
    /// 另有一条用真实 UTC 时钟 + 1s TTL 的用例，证明「真的会过期」。
    /// </summary>
    public sealed class MediaInfoRefreshGuardTests
    {
        [Fact]
        public void Suppress_WithinWindow_IsSuppressed()
        {
            var clock = new ManualClock(new DateTime(2026, 12, 6, 0, 0, 0, DateTimeKind.Utc));
            var guard = new MediaInfoRefreshGuard(5, 30, clock.Now);

            guard.Suppress(42);

            Assert.True(guard.IsSuppressed(42));
            Assert.False(guard.IsSuppressed(43));
        }

        [Fact]
        public void Suppress_AfterWindow_IsNotSuppressed_AndEntryIsDropped()
        {
            var clock = new ManualClock(new DateTime(2026, 12, 6, 0, 0, 0, DateTimeKind.Utc));
            var guard = new MediaInfoRefreshGuard(5, 30, clock.Now);

            guard.Suppress(42);
            clock.Advance(TimeSpan.FromSeconds(4.9));
            Assert.True(guard.IsSuppressed(42));

            clock.Advance(TimeSpan.FromSeconds(0.2));
            Assert.False(guard.IsSuppressed(42));

            // 惰性清理：过期条目读一次即移除
            Assert.Equal(0, guard.SuppressedCount);
        }

        [Fact]
        public void Suppress_RealClock_ExpiresAfterOneSecond()
        {
            var guard = new MediaInfoRefreshGuard(1, 30);

            guard.Suppress(7);
            Assert.True(guard.IsSuppressed(7));

            Thread.Sleep(1200);
            Assert.False(guard.IsSuppressed(7));
        }

        [Fact]
        public void SuppressRefresh_TryConsume_IsSingleUse()
        {
            var clock = new ManualClock(new DateTime(2026, 12, 6, 0, 0, 0, DateTimeKind.Utc));
            var guard = new MediaInfoRefreshGuard(5, 30, clock.Now);

            guard.SuppressRefresh(99);

            Assert.True(guard.TryConsumeRefreshSuppression(99));
            // 消费即失效：第二次必须是 false
            Assert.False(guard.TryConsumeRefreshSuppression(99));
            Assert.Equal(0, guard.PendingRefreshCount);
        }

        [Fact]
        public void SuppressRefresh_AfterWindow_ConsumeReturnsFalse()
        {
            var clock = new ManualClock(new DateTime(2026, 12, 6, 0, 0, 0, DateTimeKind.Utc));
            var guard = new MediaInfoRefreshGuard(5, 30, clock.Now);

            guard.SuppressRefresh(100);
            clock.Advance(TimeSpan.FromSeconds(31));

            Assert.False(guard.TryConsumeRefreshSuppression(100));
        }

        [Fact]
        public void TwoTables_DoNotInterfere()
        {
            var clock = new ManualClock(new DateTime(2026, 12, 6, 0, 0, 0, DateTimeKind.Utc));
            var guard = new MediaInfoRefreshGuard(5, 30, clock.Now);

            guard.Suppress(5);
            guard.SuppressRefresh(5);

            // 5s 后写入抑制过期，但 30s 的刷新抑制仍在
            clock.Advance(TimeSpan.FromSeconds(6));
            Assert.False(guard.IsSuppressed(5));
            Assert.True(guard.TryConsumeRefreshSuppression(5));
        }

        [Fact]
        public void ExplicitSeconds_OverrideDefault()
        {
            var clock = new ManualClock(new DateTime(2026, 12, 6, 0, 0, 0, DateTimeKind.Utc));
            var guard = new MediaInfoRefreshGuard(5, 30, clock.Now);

            guard.Suppress(11, 60);
            clock.Advance(TimeSpan.FromSeconds(59));
            Assert.True(guard.IsSuppressed(11));

            guard.SuppressRefresh(12, 90);
            clock.Advance(TimeSpan.FromSeconds(32)); // 累计 91s
            Assert.False(guard.IsSuppressed(11));
            Assert.True(guard.TryConsumeRefreshSuppression(12));
        }

        [Fact]
        public void Clear_RemovesBothTables()
        {
            var clock = new ManualClock(new DateTime(2026, 12, 6, 0, 0, 0, DateTimeKind.Utc));
            var guard = new MediaInfoRefreshGuard(5, 30, clock.Now);

            guard.Suppress(1);
            guard.SuppressRefresh(1);
            guard.Clear(1);

            Assert.False(guard.IsSuppressed(1));
            Assert.False(guard.TryConsumeRefreshSuppression(1));
            Assert.Equal(0, guard.SuppressedCount);
            Assert.Equal(0, guard.PendingRefreshCount);
        }

        [Fact]
        public void ItemIdZero_IsIgnored()
        {
            var clock = new ManualClock(new DateTime(2026, 12, 6, 0, 0, 0, DateTimeKind.Utc));
            var guard = new MediaInfoRefreshGuard(5, 30, clock.Now);

            guard.Suppress(0);
            guard.SuppressRefresh(0);

            Assert.False(guard.IsSuppressed(0));
            Assert.False(guard.TryConsumeRefreshSuppression(0));
            Assert.Equal(0, guard.SuppressedCount);
            Assert.Equal(0, guard.PendingRefreshCount);
        }

        /// <summary>可控时钟：只用于单测。</summary>
        private sealed class ManualClock
        {
            private DateTime _now;

            public ManualClock(DateTime start)
            {
                _now = start;
            }

            /// <summary>当前时间。</summary>
            public DateTime Now()
            {
                return _now;
            }

            /// <summary>前进指定时长。</summary>
            public void Advance(TimeSpan delta)
            {
                _now = _now.Add(delta);
            }
        }
    }
}
