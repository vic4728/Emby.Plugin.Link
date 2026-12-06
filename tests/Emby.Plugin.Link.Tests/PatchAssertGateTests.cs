using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace Emby.Plugin.Link.Tests
{
    /// <summary>
    /// Harmony 补丁断言口径（T06 后续小版本）：
    /// 「已生效」= 目标在 GetPatchedMethods 里 + owner 列表含本插件（vicetk.link.harmony）。
    /// **绝对计数（prefix==1 && postfix==0）已废弃**——探针窗口 2026-12-06 实测：
    /// 探针 6 点与正式 11 点重叠时 prefix=2 postfix=1，绝对计数把 6 个点误报「未生效」，
    /// 而 owner 列表里 vicetk.link.harmony 都在（五连冒烟证明功能完好）。
    /// 本组用例把新口径的真值表钉死，含第三方共存场景。
    /// </summary>
    public sealed class PatchAssertGateTests
    {
        private const string SelfOwner = "vicetk.link.harmony";
        private const string ThirdPartyOwner = "ThirdParty.Plugin";
        private const string ProbeOwner = "LinkP1bSearch.LibraryProbe";

        /// <summary>
        /// 与 HarmonyBootstrap.AssertPatched 的判定逐行一致：
        /// installed = InPatchedList && OwnerContainsSelf。
        /// </summary>
        private static bool Judge(bool inPatchedList, string owners)
        {
            var ownerContainsSelf = !string.IsNullOrEmpty(owners)
                                    && owners.Split(',').Any(o => string.Equals(o.Trim(), SelfOwner, StringComparison.Ordinal));
            return inPatchedList && ownerContainsSelf;
        }

        private static string Join(params string[] owners)
        {
            return string.Join(",", owners);
        }

        // ---- 常规单插件场景 ----

        [Fact]
        public void OnlySelf_Prefix1_Postfix0_IsInstalled()
        {
            // 标准形态（生产态基线）：自己 prefix=1，无 postfix
            Assert.True(Judge(inPatchedList: true, owners: Join(SelfOwner)));
        }

        [Fact]
        public void NotInPatchedList_IsNotInstalled()
        {
            // Patch 抛异常 / 目标找不到：owner 再对也不算
            Assert.False(Judge(inPatchedList: false, owners: Join(SelfOwner)));
        }

        [Fact]
        public void SelfOwnerMissing_IsNotInstalled()
        {
            // 只有第三方装了（我们 Patch 失败）：owner 不含自己 → 未生效
            Assert.False(Judge(inPatchedList: true, owners: Join(ThirdPartyOwner)));
        }

        [Fact]
        public void EmptyOwner_IsNotInstalled()
        {
            Assert.False(Judge(inPatchedList: true, owners: string.Empty));
            Assert.False(Judge(inPatchedList: true, owners: null));
        }

        // ---- 探针窗口实测的共存场景（本小版本的核心回归）----

        [Fact]
        public void Coexistence_ProbeOverlap_Prefix2Postfix1_IsInstalled()
        {
            // **探针窗口 2026-12-06 的真实形态**：
            // 探针（prefix+postfix）先装，我们（prefix）后装 → prefix=2 postfix=1，
            // owner = 探针,我们,探针。绝对计数口径误报「未生效」，owner 口径判「已生效」。
            var owners = Join(ProbeOwner, SelfOwner, ProbeOwner);
            Assert.Contains(SelfOwner, owners);
            Assert.True(Judge(inPatchedList: true, owners: owners));
        }

        [Fact]
        public void Coexistence_ThirdPartyPrefixAndPostfix_IsInstalled()
        {
            // 第三方 prefix+postfix + 我们 prefix：
            Assert.True(Judge(inPatchedList: true, owners: Join(ThirdPartyOwner, SelfOwner)));
        }

        [Fact]
        public void Coexistence_SelfFirstThenThirdParty_IsInstalled()
        {
            // 装载顺序反转（我们先、第三方后）：owner 顺序不同，判定不变
            Assert.True(Judge(inPatchedList: true, owners: Join(SelfOwner, ThirdPartyOwner)));
        }

        [Fact]
        public void Coexistence_ManyThirdParties_IsInstalled()
        {
            // 极端：四个第三方 + 我们夹在中间
            var owners = Join("A.Plugin", "B.Plugin", SelfOwner, "C.Plugin", "D.Plugin");
            Assert.True(Judge(inPatchedList: true, owners: owners));
        }

        // ---- owner 匹配的严格性 ----

        [Fact]
        public void SimilarButDifferentOwner_DoesNotMatch()
        {
            // 前缀相似但不是自己（防 OrdinalIgnoreCase / 子串误匹配）
            var owners = Join("vicetk.link.harmony2", "vicetk.link.harmony.probe", "xvicetk.link.harmony");
            Assert.False(Judge(inPatchedList: true, owners: owners));
        }

        [Fact]
        public void OwnerMatch_IsOrdinalExact()
        {
            // 大小写不同不算（owner id 是 Ordinal 精确匹配）
            var owners = Join("VICETK.LINK.HARMONY");
            Assert.False(Judge(inPatchedList: true, owners: owners));
        }

        [Fact]
        public void WhitespaceAroundOwner_IsTrimmed()
        {
            // 拼接时允许空格（防御性：Join 侧不会产生，但解析侧容忍）
            var owners = " " + SelfOwner + " , " + ThirdPartyOwner;
            Assert.True(Judge(inPatchedList: true, owners: owners));
        }

        // ---- 探针实机的完整 owner 列表（回归：不得再退化回绝对计数）----

        [Fact]
        public void RealProbeWindowOwnerList_IsInstalled()
        {
            // 从 P1C 窗口日志原样拷贝的 owner 列表（ChineseSearch#1 形态）：
            // prefix=2 postfix=1 owner=LinkP1bSearch.LibraryProbe,vicetk.link.harmony,LinkP1bSearch.LibraryProbe
            // 旧口径：prefix>=1 ✓ 但 postfix==0 ✗ → 误报未生效
            // 新口径：owner 含自己 → 已生效 ✓
            const string realOwners = "LinkP1bSearch.LibraryProbe,vicetk.link.harmony,LinkP1bSearch.LibraryProbe";
            Assert.True(Judge(inPatchedList: true, owners: realOwners));
        }
    }
}
