using Emby.Plugin.Link.Media;
using Emby.Plugin.Link.Refresh;
using Xunit;

namespace Emby.Plugin.Link.Tests
{
    /// <summary>
    /// 刷新通知编排的离线单测：钉死「门控」「删除决策」「路径前缀」三条纯逻辑。
    ///
    /// 为什么只测 <see cref="RefreshResolver"/> 的纯方法、不测 <see cref="RefreshNotifyService.Process"/>：
    /// Process 依赖 <see cref="MediaBrowser.Controller.Library.ILibraryManager"/> 的运行时实现（FindByPath/
    /// GetItemList/DeleteItem/RefreshFullItem 都要真实 Emby），离线无法 mock；而 Process 里真正需要钉死的
    /// 决策（Classify==Leaf 才刷单条目、删除只删条目 DeleteFileLocation=false、库定位前缀判定）都已抽成
    /// <see cref="RefreshResolver"/> 的纯函数，与 09d6df9「分类器抽纯函数钉死」同思路。
    /// </summary>
    public sealed class RefreshNotifyServiceTests
    {
        // ---- 门控：Classify==Leaf 才刷单条目（等价 embyAddCanRefreshItem） ----

        [Fact]
        public void ShouldRefreshLeaf_LeafIsTrue()
        {
            Assert.True(RefreshResolver.ShouldRefreshLeaf(MediaInfoRestoreKind.Leaf));
        }

        [Fact]
        public void ShouldRefreshLeaf_RootIsFalse()
        {
            Assert.False(RefreshResolver.ShouldRefreshLeaf(MediaInfoRestoreKind.Root));
        }

        [Fact]
        public void ShouldRefreshLeaf_SkipIsFalse()
        {
            Assert.False(RefreshResolver.ShouldRefreshLeaf(MediaInfoRestoreKind.Skip));
        }

        /// <summary>
        /// 门控与分类器的组合语义：Movie/Episode→Leaf→刷单条目；
        /// Series/Season/Folder/CollectionFolder/null→Root/Skip→刷库。防止「库级刷新不刷条目」缺陷复现。
        /// </summary>
        [Fact]
        public void ClassifyThenShouldRefreshLeaf_MovieAndEpisodeOnly()
        {
            Assert.True(RefreshResolver.ShouldRefreshLeaf(
                MediaInfoRestoreKindClassifier.Classify(new MediaBrowser.Controller.Entities.Movies.Movie())));
            Assert.True(RefreshResolver.ShouldRefreshLeaf(
                MediaInfoRestoreKindClassifier.Classify(new MediaBrowser.Controller.Entities.TV.Episode())));

            Assert.False(RefreshResolver.ShouldRefreshLeaf(
                MediaInfoRestoreKindClassifier.Classify(new MediaBrowser.Controller.Entities.TV.Series())));
            Assert.False(RefreshResolver.ShouldRefreshLeaf(
                MediaInfoRestoreKindClassifier.Classify(new MediaBrowser.Controller.Entities.TV.Season())));
            Assert.False(RefreshResolver.ShouldRefreshLeaf(
                MediaInfoRestoreKindClassifier.Classify(new MediaBrowser.Controller.Entities.Folder())));
            Assert.False(RefreshResolver.ShouldRefreshLeaf(
                MediaInfoRestoreKindClassifier.Classify(new MediaBrowser.Controller.Entities.CollectionFolder())));
            Assert.False(RefreshResolver.ShouldRefreshLeaf(
                MediaInfoRestoreKindClassifier.Classify(null)));
        }

        // ---- 删除决策：只删条目不碰磁盘 ----

        [Fact]
        public void BuildDeleteOptions_NeverDeletesFiles()
        {
            var options = RefreshResolver.BuildDeleteOptions();

            Assert.False(options.DeleteFileLocation);
            Assert.False(options.DeleteFromExternalProvider);
        }

        // ---- 路径前缀（库定位用） ----

        [Theory]
        [InlineData("/mnt/share1/电影/a.strm", "/mnt/share1", true)]
        [InlineData("/mnt/share1/电影/a.strm", "/mnt/share1/电影", true)]
        [InlineData("/mnt/share1/电影/a.strm", "/mnt/share1/电影/a.strm", true)]
        [InlineData("/mnt/share1/电影/a.strm", "/mnt/share1/", true)]
        [InlineData("/mnt/share1/电影/a.strm", "/mnt/share1/电影2", false)]
        [InlineData("/mnt/share1/电影/a.strm", "/mnt/share1/电影a", false)]
        [InlineData("/mnt/share1", "/mnt/share1/电影", false)]
        public void IsPathUnder_CoversBoundaries(string path, string location, bool expected)
        {
            Assert.Equal(expected, RefreshResolver.IsPathUnder(path, location));
        }

        [Fact]
        public void IsPathUnder_EmptyOrNull_IsFalse()
        {
            Assert.False(RefreshResolver.IsPathUnder(null, "/mnt/share1"));
            Assert.False(RefreshResolver.IsPathUnder("/mnt/share1", null));
            Assert.False(RefreshResolver.IsPathUnder("", "/mnt/share1"));
            Assert.False(RefreshResolver.IsPathUnder("/mnt/share1", ""));
        }

        [Fact]
        public void IsPathUnder_RootIsMatch()
        {
            Assert.True(RefreshResolver.IsPathUnder("/mnt/share1/电影/a.strm", "/"));
        }
    }
}
