using Emby.Plugin.Link.Media;
using Xunit;

namespace Emby.Plugin.Link.Tests
{
    /// <summary>
    /// 刷新意图分类：ETK 口径的 5 种组合。
    /// 数值常量：ValidationOnly=1 / Default=2 / FullRefresh=3（Emby 4.8 与 4.10 一致）。
    /// </summary>
    public sealed class RefreshActionClassifierTests
    {
        private const int ValidationOnly = RefreshActionClassifier.ModeValidationOnly;
        private const int DefaultMode = RefreshActionClassifier.ModeDefault;
        private const int FullRefresh = RefreshActionClassifier.ModeFullRefresh;

        [Fact]
        public void ReplaceAllImages_IsReplaceImages()
        {
            // 最高优先级：只要「替换所有图片」成立，无论元数据模式
            Assert.Equal("replace_images",
                RefreshActionClassifier.Classify(FullRefresh, FullRefresh, false, true));
            Assert.Equal("replace_images",
                RefreshActionClassifier.Classify(DefaultMode, ValidationOnly, false, true));
        }

        [Fact]
        public void MetadataFullRefresh_ImageNotFullRefresh_IsMetadata()
        {
            Assert.Equal("metadata",
                RefreshActionClassifier.Classify(FullRefresh, DefaultMode, false, false));
            Assert.Equal("metadata",
                RefreshActionClassifier.Classify(FullRefresh, ValidationOnly, false, false));
        }

        [Fact]
        public void MetadataDefault_ImageValidationOnly_IsMetadata()
        {
            Assert.Equal("metadata",
                RefreshActionClassifier.Classify(DefaultMode, ValidationOnly, false, false));
        }

        [Fact]
        public void BothFullRefresh_WithoutReplaceAll_IsMissingMetadata()
        {
            Assert.Equal("missing_metadata",
                RefreshActionClassifier.Classify(FullRefresh, FullRefresh, false, false));
        }

        [Fact]
        public void ReplaceAllMetadata_IsNotClassifiedAsMetadataOrMissing()
        {
            // ReplaceAllMetadata=true 时前三条规则都不命中 → default
            Assert.Equal("default",
                RefreshActionClassifier.Classify(FullRefresh, FullRefresh, true, false));
            Assert.Equal("default",
                RefreshActionClassifier.Classify(FullRefresh, ValidationOnly, true, false));
        }

        [Fact]
        public void OtherCombinations_AreDefault()
        {
            Assert.Equal("default",
                RefreshActionClassifier.Classify(DefaultMode, DefaultMode, false, false));
            Assert.Equal("default",
                RefreshActionClassifier.Classify(ValidationOnly, ValidationOnly, false, false));
        }
    }
}
