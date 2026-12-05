using Emby.Plugin.Link.Media;
using Xunit;

namespace Emby.Plugin.Link.Tests
{
    /// <summary>
    /// H15 覆盖保护判定表（5 行，设计 §5.5.2）。
    ///
    /// 这是整个 T02 里最值钱的一个纯函数：判定写错不会报错，只会**静默**让字幕轨消失
    /// （我们推 2 条覆盖掉 Emby 探到的 4 条含 2 条 PGSSUB，客户端里字幕选项直接没了）。
    /// 所以每一行都单独钉一个用例，尤其是「顺序不可调换」那一条。
    /// </summary>
    public sealed class StreamWriteDecisionTests
    {
        /// <summary>第 1 行：探测出空 —— 任何情况下都不写，且必须优先于 old=0 的首次写入。</summary>
        [Fact]
        public void EmptyProbe_NeverWrites_EvenWhenOldIsAlsoEmpty()
        {
            var bothEmpty = StreamWriteDecision.Decide(0, 0, false);
            Assert.False(bothEmpty.ShouldWrite);
            Assert.Equal(StreamWriteAction.SkipEmpty, bothEmpty.Action);
            Assert.Equal(StreamWriteDecision.ReasonEmpty, bothEmpty.Reason);

            var oldHasFour = StreamWriteDecision.Decide(0, 4, false);
            Assert.False(oldHasFour.ShouldWrite);
            Assert.Equal(StreamWriteAction.SkipEmpty, oldHasFour.Action);
            Assert.Equal(StreamWriteDecision.ReasonEmpty, oldHasFour.Reason);
        }

        /// <summary>
        /// 判定顺序不可调换：new=0 且 old=4 时必须是 "empty" 而不是 "downgrade-blocked"。
        /// 两种原因指向完全不同的上游问题（探测失败 vs 真的轨道变少），记成同一条日志事后查不出来。
        /// </summary>
        [Fact]
        public void EmptyProbe_WithAllowDowngrade_StillReportsEmpty_NotDowngrade()
        {
            var decision = StreamWriteDecision.Decide(0, 4, true);
            Assert.False(decision.ShouldWrite);
            Assert.Equal(StreamWriteDecision.ReasonEmpty, decision.Reason);
        }

        /// <summary>负数（上游映射出错的防御）与 0 同义：不写。</summary>
        [Fact]
        public void NegativeNewCount_IsTreatedAsEmpty()
        {
            var decision = StreamWriteDecision.Decide(-1, 3, true);
            Assert.False(decision.ShouldWrite);
            Assert.Equal(StreamWriteDecision.ReasonEmpty, decision.Reason);
        }

        /// <summary>第 2 行：Emby 侧本来就没有轨道 —— 首次写入，主场景。</summary>
        [Fact]
        public void OldEmpty_Writes_AsFirstWrite()
        {
            var decision = StreamWriteDecision.Decide(3, 0, false);
            Assert.True(decision.ShouldWrite);
            Assert.Equal(StreamWriteAction.WriteFirst, decision.Action);
            Assert.Equal(StreamWriteDecision.ReasonFirstWrite, decision.Reason);
        }

        /// <summary>第 3 行：流数不减少（相等）—— 正常写入。</summary>
        [Fact]
        public void EqualCounts_Writes_AsOk()
        {
            var decision = StreamWriteDecision.Decide(2, 2, false);
            Assert.True(decision.ShouldWrite);
            Assert.Equal(StreamWriteAction.WriteOk, decision.Action);
            Assert.Equal(StreamWriteDecision.ReasonOk, decision.Reason);
        }

        /// <summary>第 3 行另一半：流数变多 —— 正常写入（字幕轨多出来是好事）。</summary>
        [Fact]
        public void MoreNewStreams_Writes_AsOk()
        {
            var decision = StreamWriteDecision.Decide(6, 4, false);
            Assert.True(decision.ShouldWrite);
            Assert.Equal(StreamWriteAction.WriteOk, decision.Action);
        }

        /// <summary>第 4 行（默认）：流数下降且未允许降级 → 不写。这就是 R33 的防线。</summary>
        [Fact]
        public void FewerNewStreams_DefaultBlocks()
        {
            // 现场场景：Emby 探到 4 条（hevc/dts/PGSSUB/PGSSUB），我们只推 2 条（hevc/dts）
            var decision = StreamWriteDecision.Decide(2, 4, false);
            Assert.False(decision.ShouldWrite);
            Assert.Equal(StreamWriteAction.SkipDowngradeBlocked, decision.Action);
            Assert.Equal(StreamWriteDecision.ReasonDowngradeBlocked, decision.Reason);
        }

        /// <summary>第 5 行：流数下降但显式允许 → 写，且原因必须与默认区分开。</summary>
        [Fact]
        public void FewerNewStreams_AllowedWrites_WithDistinctReason()
        {
            var decision = StreamWriteDecision.Decide(2, 4, true);
            Assert.True(decision.ShouldWrite);
            Assert.Equal(StreamWriteAction.WriteDowngradeAllowed, decision.Action);
            Assert.Equal(StreamWriteDecision.ReasonDowngradeAllowed, decision.Reason);
        }

        /// <summary>
        /// 开关**只**在「流数下降」这一行被读取：其余四行无论开关开不开，动作完全一致。
        /// 否则用户会误以为「勾上 = 用探测结果覆盖一切」。
        /// </summary>
        [Fact]
        public void AllowDowngradeSwitch_DoesNotAffectNonDowngradeRows()
        {
            var cases = new[]
            {
                new { NewCount = 0, OldCount = 0 },
                new { NewCount = 0, OldCount = 4 },
                new { NewCount = 3, OldCount = 0 },
                new { NewCount = 2, OldCount = 2 },
                new { NewCount = 6, OldCount = 4 }
            };

            foreach (var item in cases)
            {
                var off = StreamWriteDecision.Decide(item.NewCount, item.OldCount, false);
                var on = StreamWriteDecision.Decide(item.NewCount, item.OldCount, true);

                Assert.Equal(off.Action, on.Action);
                Assert.Equal(off.ShouldWrite, on.ShouldWrite);
                Assert.Equal(off.Reason, on.Reason);
            }
        }
    }
}
