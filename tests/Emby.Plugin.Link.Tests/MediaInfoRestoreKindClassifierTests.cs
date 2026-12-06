using Emby.Plugin.Link.Media;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using Xunit;

namespace Emby.Plugin.Link.Tests
{
    /// <summary>
    /// 回填条目类型分类器（「库级刷新不回填」缺陷的根因）单测。
    ///
    /// 背景：<see cref="MediaInfoRestoreService.ScheduleItem"/> 原来只处理
    /// Episode/Movie（叶子）与 Series/Season/BoxSet（整树），<c>CollectionFolder</c>
    /// 等库级类型落到「跳过」分支。而 Emby「刷新媒体库」的 RefreshItem.Id 正是
    /// CollectionFolder，于是库级刷新一条子项都不会回填。这里把分类器抽成纯函数钉死。
    /// </summary>
    public sealed class MediaInfoRestoreKindClassifierTests
    {
        [Fact]
        public void Movie_IsLeaf()
        {
            Assert.Equal(
                MediaInfoRestoreKind.Leaf,
                MediaInfoRestoreKindClassifier.Classify(new MediaBrowser.Controller.Entities.Movies.Movie()));
        }

        [Fact]
        public void Episode_IsLeaf()
        {
            Assert.Equal(MediaInfoRestoreKind.Leaf, MediaInfoRestoreKindClassifier.Classify(new Episode()));
        }

        [Fact]
        public void Series_IsRoot()
        {
            Assert.Equal(MediaInfoRestoreKind.Root, MediaInfoRestoreKindClassifier.Classify(new Series()));
        }

        [Fact]
        public void Season_IsRoot()
        {
            Assert.Equal(MediaInfoRestoreKind.Root, MediaInfoRestoreKindClassifier.Classify(new Season()));
        }

        [Fact]
        public void BoxSet_IsRoot()
        {
            Assert.Equal(MediaInfoRestoreKind.Root, MediaInfoRestoreKindClassifier.Classify(new BoxSet()));
        }

        /// <summary>缺陷主路径：库文件夹必须走整树回填。</summary>
        [Fact]
        public void CollectionFolder_IsRoot()
        {
            Assert.Equal(MediaInfoRestoreKind.Root, MediaInfoRestoreKindClassifier.Classify(new CollectionFolder()));
        }

        /// <summary>所有库的根（Media Folders 顶层节点）同样走整树。</summary>
        [Fact]
        public void UserRootFolder_IsRoot()
        {
            Assert.Equal(MediaInfoRestoreKind.Root, MediaInfoRestoreKindClassifier.Classify(new UserRootFolder()));
        }

        /// <summary>普通文件夹（文件夹视图里的物理目录）也走整树。</summary>
        [Fact]
        public void PlainFolder_IsRoot()
        {
            Assert.Equal(MediaInfoRestoreKind.Root, MediaInfoRestoreKindClassifier.Classify(new Folder()));
        }

        /// <summary>UserView 派生自 Folder，同样落到整树分支（子树查询只取 Episode/Movie，无副作用）。</summary>
        [Fact]
        public void UserView_IsRoot()
        {
            Assert.Equal(MediaInfoRestoreKind.Root, MediaInfoRestoreKindClassifier.Classify(new UserView()));
        }

        [Fact]
        public void Null_IsSkip()
        {
            Assert.Equal(MediaInfoRestoreKind.Skip, MediaInfoRestoreKindClassifier.Classify(null));
        }

        /// <summary>既非叶子也非容器的条目（例如照片）不处理。</summary>
        [Fact]
        public void UnhandledItem_IsSkip()
        {
            Assert.Equal(MediaInfoRestoreKind.Skip, MediaInfoRestoreKindClassifier.Classify(new Photo()));
        }
    }
}
