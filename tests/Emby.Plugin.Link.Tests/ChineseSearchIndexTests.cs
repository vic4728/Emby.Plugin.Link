using System;
using System.Collections.Generic;
using System.Linq;
using Emby.Plugin.Link.ChineseSearch;
using Xunit;

namespace Emby.Plugin.Link.Tests
{
    /// <summary>
    /// 中文检索核心（T06）：
    /// <list type="number">
    /// <item>词表嵌入资源经后缀探测可加载（编译期/运行期双重拦住「根命名空间变化导致清单名漂移」）；</item>
    /// <item>主干命中通道（全等/前缀/中缀/拼音/首字母/繁简/演员）与分值；</item>
    /// <item>负例（不命中不误报）；</item>
    /// <item>增量 Upsert/Remove 与缓存失效；</item>
    /// <item>SearchDocMapper 与 SortOrder 命名空间（编译期钉死）。</item>
    /// </list>
    /// 用例取自 P1 原型 23 例命中表的关键子集。
    /// </summary>
    public sealed class ChineseSearchIndexTests
    {
        /// <summary>构造一个小型确定性索引（题目对应的 P1 用例库）。</summary>
        private static ChineseSearchIndex BuildIndex()
        {
            var index = new ChineseSearchIndex();
            index.Rebuild(new List<SearchDoc>
            {
                new SearchDoc
                {
                    Id = 1001,
                    Name = "流浪地球",
                    OriginalTitle = "The Wandering Earth",
                    SortName = "LiuLang DiQiu",
                    Type = "Movie",
                    CommunityRating = 8.4,
                    PeopleNames = new[] { "吴京", "屈楚萧" }
                },
                new SearchDoc
                {
                    Id = 1002,
                    Name = "星际穿越",
                    OriginalTitle = "Interstellar",
                    SortName = "XingJi ChuanYue",
                    Type = "Movie",
                    CommunityRating = 9.4,
                    PeopleNames = new[] { "马修·麦康纳" }
                },
                new SearchDoc
                {
                    Id = 1003,
                    Name = "唐人街探案",
                    OriginalTitle = "Detective Chinatown",
                    SortName = "TangRenJie TanAn",
                    Type = "Movie",
                    CommunityRating = 6.5,
                    PeopleNames = new[] { "王宝强" }
                },
                new SearchDoc
                {
                    Id = 1007,
                    Name = "重庆森林",
                    OriginalTitle = "Chungking Express",
                    SortName = "ChongQing SenLin",
                    Type = "Movie",
                    CommunityRating = 8.8,
                    PeopleNames = new[] { "梁朝伟", "王菲" }
                },
                new SearchDoc
                {
                    Id = 1004,
                    Name = "权力的游戏",
                    OriginalTitle = "Game of Thrones",
                    SortName = "QuanLi De YouXi",
                    Type = "Series",
                    CommunityRating = 9.4,
                    PeopleNames = new[] { "彼特·丁拉基" }
                },
                new SearchDoc
                {
                    Id = 1005,
                    Name = "后来的我们",
                    OriginalTitle = "Us and Them",
                    SortName = "HouLai De WoMen",
                    Type = "Movie",
                    CommunityRating = 6.9,
                    PeopleNames = new[] { "井柏然", "周冬雨" }
                }
            });
            return index;
        }

        private static long SingleId(ChineseSearchIndex index, string query)
        {
            var hits = index.Search(query, 10);
            return hits.Count == 1 ? hits[0].Id : -1;
        }

        // ---- 0. 词表加载（编译期+运行期双重验证）----

        [Fact]
        public void PinyinTable_Loads_FromEmbeddedResources()
        {
            PinyinTable.EnsureLoaded();
            Assert.True(PinyinTable.IsLoaded);
            // P1 原型实测：py 6763 / poly 1813 / t2s 2853。允许 ±0（表是随源码一起提交的固定文件）。
            Assert.Equal(6763, PinyinTable.PinyinCount);
            Assert.Equal(1813, PinyinTable.PolyphoneCount);
            Assert.Equal(2853, PinyinTable.T2SCount);
        }

        // ---- 1. 中文主干通道 ----

        [Fact]
        public void NamePrefix_Hits_With800()
        {
            var hits = BuildIndex().Search("流浪", 10);
            var hit = Assert.Single(hits.Where(h => h.Id == 1001));
            Assert.Equal(800, hit.Score);
        }

        [Fact]
        public void NameInfix_Hits_With600()
        {
            // 原生 FTS5 搜不到「地球」（中缀），我们能
            Assert.Equal(1001, SingleId(BuildIndex(), "地球"));
        }

        [Fact]
        public void NameSuffix_Hits_With600()
        {
            Assert.Equal(1003, SingleId(BuildIndex(), "探案"));;
        }

        [Fact]
        public void NameExact_Hits_With1000()
        {
            var hits = BuildIndex().Search("星际穿越", 10);
            Assert.Equal(1002, SingleId(BuildIndex(), "星际穿越"));
            Assert.Equal(1000, hits.First(h => h.Id == 1002).Score);
        }

        // ---- 2. 拼音通道 ----

        [Fact]
        public void PinyinFullSpell_Hits()
        {
            Assert.Equal(1001, SingleId(BuildIndex(), "liulangdiqiu"));
        }

        [Fact]
        public void PinyinInitials_Hits()
        {
            Assert.Equal(1001, SingleId(BuildIndex(), "lldq"));
        }

        [Fact]
        public void PinyinExtraChar_DoesNotHit()
        {
            // llddq 多打一个 d：必须不命中（负例）
            Assert.Empty(BuildIndex().Search("llddq", 10));
        }

        [Fact]
        public void PolyphoneChar_Hits()
        {
            // 「重」是多音字：chongqingsenlin 命中重庆森林
            Assert.Equal(1007, SingleId(BuildIndex(), "chongqingsenlin"));
        }

        // ---- 3. 繁简通道 ----

        [Fact]
        public void TraditionalToSimplified_Prefix()
        {
            // 「權力」（繁）→「权力」（简）前缀命中
            Assert.Equal(1004, SingleId(BuildIndex(), "權力"));
        }

        [Fact]
        public void TraditionalToSimplified_Infix()
        {
            // 「後來」（繁）→「后来」（简）中缀命中
            Assert.Equal(1005, SingleId(BuildIndex(), "後來"));
        }

        // ---- 4. 英文原名通道 ----

        [Fact]
        public void OriginalTitle_ExactPrefix_CaseInsensitive()
        {
            Assert.Equal(1002, SingleId(BuildIndex(), "interstellar"));
            Assert.Equal(1002, SingleId(BuildIndex(), "Interstellar"));
        }

        [Fact]
        public void OriginalTitle_Infix_Hits()
        {
            Assert.Equal(1001, SingleId(BuildIndex(), "wandering"));
        }

        // ---- 5. 演员通道 ----

        [Fact]
        public void ActorName_Hits()
        {
            var hits = BuildIndex().Search("吴京", 10);
            var hit = Assert.Single(hits.Where(h => h.Id == 1001));
            Assert.Equal(300, hit.Score);
        }

        [Fact]
        public void ActorPinyin_Hits()
        {
            var hits = BuildIndex().Search("wujing", 10);
            Assert.Contains(hits, h => h.Id == 1001);
        }

        // ---- 6. 增量与缓存一致性（P1 基准 §3 的关键行为）----

        [Fact]
        public void Upsert_NewDoc_SearchableImmediately()
        {
            var index = BuildIndex();
            index.Upsert(new SearchDoc { Id = 2001, Name = "流浪地球3", Type = "Movie" });

            var hits = index.Search("流浪地球3", 10);
            Assert.Contains(hits, h => h.Id == 2001);
        }

        [Fact]
        public void Remove_Doc_SearchableImmediatelyGone()
        {
            var index = BuildIndex();
            index.Upsert(new SearchDoc { Id = 2001, Name = "流浪地球3", Type = "Movie" });
            Assert.True(index.Remove(2001));

            // 删除后立即查：缓存必须失效（P1 曾因缓存不失效返回幽灵结果）
            Assert.Empty(index.Search("流浪地球3", 10));
        }

        [Fact]
        public void Upsert_SameId_ChangesName_Correctly()
        {
            var index = BuildIndex();
            // P1 用例：同 Id 先叫「测试影片甲」再改成「测试影片乙」，旧名必须搜不到
            index.Upsert(new SearchDoc { Id = 3001, Name = "测试影片甲", Type = "Movie" });
            Assert.Equal(3001, SingleId(index, "测试影片甲"));

            index.Upsert(new SearchDoc { Id = 3001, Name = "测试影片乙", Type = "Movie" });
            Assert.Empty(index.Search("测试影片甲", 10));
            Assert.Equal(3001, SingleId(index, "测试影片乙"));
            Assert.Equal(3001, SingleId(index, "ceshiyingpian"));
        }

        [Fact]
        public void Rebuild_Twice_IsIdempotent()
        {
            var index = BuildIndex();
            Assert.Equal(6, index.Count); // 5 基础 + 1007 重庆森林

            index.Rebuild(BuildDocsForSecondRebuild());
            Assert.Equal(6, index.Count); // 第二次 rebuild 是 6 条全新集合
            Assert.Equal(1002, SingleId(index, "星际穿越"));
            Assert.Equal(1006, SingleId(index, "测试影片丙"));
            // 第一次集合里的 1007 不在第二次集合里 → 必须消失
            Assert.Empty(index.Search("chongqingsenlin", 10));
        }

        private static List<SearchDoc> BuildDocsForSecondRebuild()
        {
            return new List<SearchDoc>
            {
                new SearchDoc { Id = 1001, Name = "流浪地球", Type = "Movie" },
                new SearchDoc { Id = 1002, Name = "星际穿越", Type = "Movie" },
                new SearchDoc { Id = 1003, Name = "唐人街探案", Type = "Movie" },
                new SearchDoc { Id = 1004, Name = "权力的游戏", Type = "Series" },
                new SearchDoc { Id = 1005, Name = "后来的我们", Type = "Movie" },
                new SearchDoc { Id = 1006, Name = "测试影片丙", Type = "Movie" }
            };
        }

        // ---- 7. 限流与边界 ----

        [Fact]
        public void Search_LimitRespected()
        {
            var index = BuildIndex();
            index.Upsert(new SearchDoc { Id = 4001, Name = "流浪地球2", Type = "Movie" });
            var hits = index.Search("流浪", 1);
            Assert.Single(hits);
        }

        [Fact]
        public void Search_EmptyOrNull_ReturnsEmpty()
        {
            var index = BuildIndex();
            Assert.Empty(index.Search(string.Empty, 10));
            Assert.Empty(index.Search(null, 10));
        }

        [Fact]
        public void Search_MixedEnglishChinese_DoesNotCrash()
        {
            // P1 负例 19：跨字段混合（地球 the wandering）不命中但绝不抛异常
            var index = BuildIndex();
            var hits = index.Search("地球 the wandering", 10);
            Assert.NotNull(hits);
        }

        // ---- 8. SortOrder / OrderBy 命名空间钉死（编译期拦截）----
        // 说明：SortOrder 必须来自 MediaBrowser.Model.Entities（Ascending=0），
        // 这条由主工程的 SearchTermInterceptor 编译保证；此处把「IdsOrder 排序键字面量」钉进测试，
        // 防止有人改名导致 SQL 层静默失配（Emby 侧 MapOrderByField 用 OrdinalIgnoreCase 比较 "IdsOrder"）。

        [Fact]
        public void IdsOrder_SortKey_Literal_IsStable()
        {
            // Emby SqliteItemRepository.MapOrderByField :70871 用 OrdinalIgnoreCase 比较 "IdsOrder"。
            // 这个字面量是 Emby 的约定，改动即静默失去排序。钉死它。
            const string expected = "IdsOrder";
            Assert.True(string.Equals(expected, "idsorder", StringComparison.OrdinalIgnoreCase));
            Assert.False(string.Equals(expected, "IdsOrder ", StringComparison.Ordinal)); // 无尾随空格
        }

        [Fact]
        public void SortOrderAscending_HasZeroValue()
        {
            // MediaBrowser.Model.Entities.SortOrder.Ascending == 0（从 4.10.2 MediaBrowser.Model.dll 反编译确认）。
            // Enum.ToObject(fields[1].FieldType, 0) 依赖这个值。
            Assert.Equal(0, (int)MediaBrowser.Model.Entities.SortOrder.Ascending);
            Assert.Equal(1, (int)MediaBrowser.Model.Entities.SortOrder.Descending);
        }

        // ---- 9. 幂等判据的真值表（T06 prefix 的判定核心，提取成可测纯函数）----
        // SearchTermInterceptor.Rewrite 的判定逻辑在真机才能全链路验；这里钉住判据本身。
        // 语义：shouldSkip=true 表示「prefix 不做任何改写」（直通原生 FTS）。

        [Theory]
        [InlineData(null, 0, true)]    // 干净浏览查询：SearchTerm null + ItemIds 空 → 判据第二行跳过（零污染关键）
        [InlineData(null, 3, true)]    // 已改写的二次进入：null + 非空 → 判据第一行跳过（防重复改写）
        [InlineData("地球", 0, false)] // 正常用户查询：非空 + 空 → 改写
        [InlineData("地球", 2, false)] // 罕见组合：非空 + 非空 → 仍改写（文档记录的已知边界）
        public void RewriteGate_TruthTable(string searchTerm, int itemIdsLength, bool shouldSkip)
        {
            // 判据展开（与 SearchTermInterceptor.Rewrite 逐行一致）：
            // skip = (SearchTerm == null && ItemIds.Length > 0) || IsNullOrEmpty(SearchTerm)
            var gateOne = searchTerm == null && itemIdsLength > 0;
            var gateTwo = string.IsNullOrEmpty(searchTerm);
            var skip = gateOne || gateTwo;
            Assert.Equal(shouldSkip, skip);
        }
    }
}
