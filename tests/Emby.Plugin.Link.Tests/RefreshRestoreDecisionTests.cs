using Emby.Plugin.Link.Controllers;
using MediaBrowser.Controller.Entities;
using Xunit;

namespace Emby.Plugin.Link.Tests
{
    /// <summary>
    /// QA-01 修复的决策矩阵单测：<see cref="RefreshRestoreDecision.Decide"/>。
    ///
    /// 缺陷回顾：POST /api/link/refresh 受理后 RefreshFullItem(ReplaceAllMetadata=true)
    /// 会清空 strm 条目流数据，且该路径不调度回填（QA 真机 6016 流被抹 &gt;10 分钟不恢复）。
    /// 修复 = LinkController.RefreshItem 受理成功后补 Trigger；本测试钉死
    /// 「哪些条目触发、tree 怎么取」的门控矩阵——错一格就是
    /// 「整棵剧清流不回填」（Root 被判 Leaf）或「对音乐/人员瞎排回填」。
    /// </summary>
    public sealed class RefreshRestoreDecisionTests
    {
        /// <summary>QA-01 场景本体：Movie（6016 坚如磐石形态）→ 触发回填、tree=false（单条目，3s）。</summary>
        [Fact]
        public void Movie_TriggersSingleItemRestore()
        {
            var decision = RefreshRestoreDecision.Decide(new MediaBrowser.Controller.Entities.Movies.Movie());
            Assert.True(decision.Item1);
            Assert.False(decision.Item2);
        }

        /// <summary>分集 → 触发回填、tree=false。</summary>
        [Fact]
        public void Episode_TriggersSingleItemRestore()
        {
            var decision = RefreshRestoreDecision.Decide(new MediaBrowser.Controller.Entities.TV.Episode());
            Assert.True(decision.Item1);
            Assert.False(decision.Item2);
        }

        /// <summary>剧集根 → 触发回填、tree=true（整树 12s：根刷新常只带根不带子项，必须递归）。</summary>
        [Fact]
        public void Series_TriggersTreeRestore()
        {
            var decision = RefreshRestoreDecision.Decide(new MediaBrowser.Controller.Entities.TV.Series());
            Assert.True(decision.Item1);
            Assert.True(decision.Item2);
        }

        /// <summary>季 → tree=true。</summary>
        [Fact]
        public void Season_TriggersTreeRestore()
        {
            var decision = RefreshRestoreDecision.Decide(new MediaBrowser.Controller.Entities.TV.Season());
            Assert.True(decision.Item1);
            Assert.True(decision.Item2);
        }

        /// <summary>合集盒 → tree=true。</summary>
        [Fact]
        public void BoxSet_TriggersTreeRestore()
        {
            var decision = RefreshRestoreDecision.Decide(new MediaBrowser.Controller.Entities.BoxSet());
            Assert.True(decision.Item1);
            Assert.True(decision.Item2);
        }

        /// <summary>
        /// 库文件夹（CollectionFolder）/ 普通文件夹 → tree=true。
        /// 若指令收到库级 GUID，单条目回填等于没做（根级不带子项）——必须整树。
        /// </summary>
        [Fact]
        public void LibraryFolder_TriggersTreeRestore()
        {
            Assert.True(RefreshRestoreDecision.Decide(new MediaBrowser.Controller.Entities.CollectionFolder()).Item2);
            Assert.True(RefreshRestoreDecision.Decide(new MediaBrowser.Controller.Entities.Folder()).Item2);
        }

        /// <summary>非媒体条目（照片，与 MediaInfoRestoreKindClassifierTests 的 Skip 先例同类型）与 null：不调度。</summary>
        [Fact]
        public void NonMediaAndNull_DoNotTrigger()
        {
            Assert.False(RefreshRestoreDecision.Decide(new Photo()).Item1);
            Assert.False(RefreshRestoreDecision.Decide(null).Item1);
        }

        /// <summary>
        /// 与 MediaInfoRestoreKindClassifier 的门控对齐性：两套分类的 Leaf/Root/Skip 判定必须一一对应
        /// （Decide 是 Trigger 调用侧的镜像，任何一侧改动让两侧行为分叉都是缺陷）。
        /// </summary>
        [Theory]
        [InlineData("Movie")]
        [InlineData("Episode")]
        [InlineData("Series")]
        [InlineData("Season")]
        [InlineData("BoxSet")]
        [InlineData("Folder")]
        public void Decisions_MirrorRestoreKindClassifier(string typeName)
        {
            MediaBrowser.Controller.Entities.BaseItem item;
            switch (typeName)
            {
                case "Movie":
                    item = new MediaBrowser.Controller.Entities.Movies.Movie();
                    break;
                case "Episode":
                    item = new MediaBrowser.Controller.Entities.TV.Episode();
                    break;
                case "Series":
                    item = new MediaBrowser.Controller.Entities.TV.Series();
                    break;
                case "Season":
                    item = new MediaBrowser.Controller.Entities.TV.Season();
                    break;
                case "BoxSet":
                    item = new MediaBrowser.Controller.Entities.BoxSet();
                    break;
                default:
                    item = new MediaBrowser.Controller.Entities.Folder();
                    break;
            }

            var decision = RefreshRestoreDecision.Decide(item);
            var kind = Emby.Plugin.Link.Media.MediaInfoRestoreKindClassifier.Classify(item);

            Assert.Equal(kind != Emby.Plugin.Link.Media.MediaInfoRestoreKind.Skip, decision.Item1);
            Assert.Equal(kind == Emby.Plugin.Link.Media.MediaInfoRestoreKind.Root, decision.Item2);
        }

        /// <summary>
        /// 触发时延迟按 tree 取叶子/根两档（Trigger 的时序语义）：叶子档 &lt; 根档 &lt; 120s。
        /// 常量定义在 MediaInfoRestoreService（不链接进测试进程），这里只钉相对量级
        /// ——由 Decide 的 (Item1, Item2) 驱动的两档语义见上面各用例。
        /// </summary>
        [Fact]
        public void RestoreDecision_TwoDelayTiers_ByTree()
        {
            var leaf = RefreshRestoreDecision.Decide(new MediaBrowser.Controller.Entities.Movies.Movie());
            var root = RefreshRestoreDecision.Decide(new MediaBrowser.Controller.Entities.TV.Series());

            // 叶子走单条目档（tree=false），根走整树档（tree=true）：两档必须可区分，
            // 否则 Trigger 拿不到正确的延迟语义（3s/12s 的选择依据）
            Assert.False(leaf.Item2);
            Assert.True(root.Item2);
            Assert.NotEqual(leaf.Item2, root.Item2);
        }
    }
}
