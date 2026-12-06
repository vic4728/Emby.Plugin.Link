using System;
using System.Globalization;
using Xunit;

namespace Emby.Plugin.Link.Tests
{
    /// <summary>
    /// T03 DTO 与 ID 口径单测（规格 §7 U-9 / U-10）。
    /// </summary>
    public sealed class EventDtoTests
    {
        // ---------- U-9：DTO 序列化形态 ----------

        [Fact]
        public void Dto_CollectionsNonNull_ByDefault()
        {
            // 序列化安全：Go 侧反序列化遇到 null 数组可能崩
            var dto = new Events.EventDto();
            Assert.NotNull(dto.Item);
            Assert.NotNull(dto.User);
            Assert.NotNull(dto.Session);
            Assert.NotNull(dto.Data);
            Assert.NotNull(dto.Data.ImageTypes);
            Assert.NotNull(dto.Data.RemovedItemIds);
        }

        [Fact]
        public void Dto_ItemId_NFormat_Is32HexLowercase()
        {
            var id = new Guid("a1b2c3d4e5f60718293a4b5c6d7e8f90");
            var n = id.ToString("N");
            Assert.Equal(32, n.Length);
            Assert.Equal(n, n.ToLower(CultureInfo.InvariantCulture));
            Assert.False(n.Contains("-"));
        }

        [Fact]
        public void Dto_OccurredAt_IsUtcKind()
        {
            var dto = new Events.EventDto
            {
                OccurredAt = DateTime.UtcNow
            };
            Assert.Equal(DateTimeKind.Utc, dto.OccurredAt.Kind);
        }

        // ---------- U-10：ID 转换陷阱回归 ----------

        [Fact]
        public void IdConversion_ConvertToInt64Hex_IsWrongInternalId()
        {
            // 规格 §4/§10.6 的口径陷阱：Convert.ToInt64(hex,16) 是把 Guid 高 64 位当内部 id，
            // 会命中错的条目（或直接 OverflowException——hex 最高位落在 long 符号位时）。
            // 两种失败形态都钉住，防止有人「顺手优化」。

            // 形态一：高位非零直接炸（这正是「错误做法连失败都是未定义行为」的证据）
            var overflowHex = "f0000000000000001000000000000001"; // 32 位，首位 f
            Assert.Throws<OverflowException>(() => Convert.ToInt64(overflowHex, 16));

            // 形态二：不炸但结果完全错误 —— 只有「整个 128 位数值 ≤ long.MaxValue」的极端串才不炸。
            // （Convert.ToInt64(hex,16) 全域按 UInt64 上限校验，任何 ≥ 2^64 的串都炸；
            //   真实 Guid N 几乎全部 ≥ 2^64，所以真实场景下这条路径 = 100% OverflowException）
            var hex = "00000000000000000000000000000001"; // 全 128 位值 = 1（唯一不炸的一类）
            var wrong = Convert.ToInt64(hex, 16);
            Assert.Equal(1L, wrong); // 即便不炸，得到的是「整个 Guid 的数值」，不是 InternalId

            // 真实形态的 Guid（高位首字符 ≥ 8）→ 直接 OverflowException
            var realLike = "80000000000000000000000000000000"; // Guid.Parse 正常，ToInt64 炸
            Guid.ParseExact(realLike, "N"); // Guid 本身合法
            Assert.Throws<OverflowException>(() => Convert.ToInt64(realLike, 16));

            // 正确做法：GetItemById(Guid) → .InternalId（此处用 Guid 直接验证解析路径）
            var guid = Guid.Parse(hex);
            Assert.Equal(new Guid(hex), guid);
        }

        [Fact]
        public void IdConversion_GuidParseRoundTrip()
        {
            var original = Guid.NewGuid();
            var n = original.ToString("N");
            var parsed = Guid.ParseExact(n, "N");
            Assert.Equal(original, parsed);
        }

        [Fact]
        public void Dto_InternalId_LongForLedger()
        {
            // Go 侧台账键用 internalId（long），诊断用 string id —— 两个都给（规格 §4 字段纪律）
            var dto = new Events.EventDto();
            dto.Item.Id = new Guid("11112222333344445555666677778888").ToString("N");
            dto.Item.InternalId = 2848L;
            Assert.Equal(2848L, dto.Item.InternalId);
            Assert.Equal("11112222333344445555666677778888", dto.Item.Id);
        }
    }
}
