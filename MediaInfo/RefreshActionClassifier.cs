namespace Emby.Plugin.Link.Media
{
    /// <summary>
    /// 刷新意图分类器（ETK 分类口径，**纯逻辑无 Emby 依赖**，便于单测）。
    ///
    /// 分类只用于「记录这一次刷新用户想要什么」，**绝不改写刷新模式**：
    /// 用户要保留「个别影片在 Emby 内手动识别 / 编辑图片」的能力，压掉模式等于废掉手动识别。
    ///
    /// 入参是归一化后的模式数值，常量见下（Emby 4.8 / 4.10 的
    /// <c>MediaBrowser.Controller.Providers.MetadataRefreshMode</c> 均为 ValidationOnly=1 / Default=2 / FullRefresh=3，
    /// 4.8 与 4.10 实测一致）。
    /// </summary>
    public static class RefreshActionClassifier
    {
        /// <summary><c>MetadataRefreshMode.ValidationOnly</c> 的数值。</summary>
        public const int ModeValidationOnly = 1;

        /// <summary><c>MetadataRefreshMode.Default</c> 的数值。</summary>
        public const int ModeDefault = 2;

        /// <summary><c>MetadataRefreshMode.FullRefresh</c> 的数值。</summary>
        public const int ModeFullRefresh = 3;

        /// <summary>「替换所有图片」。</summary>
        public const string ActionReplaceImages = "replace_images";

        /// <summary>「补缺失元数据 / 常规元数据刷新」。</summary>
        public const string ActionMetadata = "metadata";

        /// <summary>「补缺失元数据 + 补缺失图片」。</summary>
        public const string ActionMissingMetadata = "missing_metadata";

        /// <summary>「补缺失元数据 + 补缺失图片（含替换图）」——按 ETK 口径标注，见下方说明。</summary>
        public const string ActionMissingMetadataImages = "missing_metadata_images";

        /// <summary>其他组合（Emby 默认刷新入口）。</summary>
        public const string ActionDefault = "default";

        /// <summary>
        /// 按 ETK 口径给一次刷新分类。规则顺序即优先级：
        /// <list type="number">
        /// <item><c>ReplaceAllImages</c> → <c>replace_images</c></item>
        /// <item>元数据 FullRefresh 且图片非 FullRefresh → <c>metadata</c></item>
        /// <item>元数据 Default 且图片 ValidationOnly → <c>metadata</c></item>
        /// <item>元数据 FullRefresh 且图片 FullRefresh（未替换元数据）→ <c>missing_metadata</c></item>
        /// <item>其余 → <c>default</c></item>
        /// </list>
        /// </summary>
        /// <param name="metadataRefreshMode">归一化后的元数据刷新模式（1/2/3）。</param>
        /// <param name="imageRefreshMode">归一化后的图片刷新模式（1/2/3）。</param>
        /// <param name="replaceAllMetadata">是否「替换所有元数据」。</param>
        /// <param name="replaceAllImages">是否「替换所有图片」。</param>
        /// <returns>动作名（见 <c>Action*</c> 常量）。</returns>
        public static string Classify(
            int metadataRefreshMode,
            int imageRefreshMode,
            bool replaceAllMetadata,
            bool replaceAllImages)
        {
            if (replaceAllImages)
            {
                return ActionReplaceImages;
            }

            if (metadataRefreshMode == ModeFullRefresh
                && imageRefreshMode != ModeFullRefresh
                && !replaceAllMetadata
                && !replaceAllImages)
            {
                return ActionMetadata;
            }

            if (metadataRefreshMode == ModeDefault
                && imageRefreshMode == ModeValidationOnly
                && !replaceAllMetadata
                && !replaceAllImages)
            {
                return ActionMetadata;
            }

            if (metadataRefreshMode == ModeFullRefresh
                && imageRefreshMode == ModeFullRefresh
                && !replaceAllMetadata)
            {
                // 第一条规则已拦下 replaceAllImages=true，所以这里实际只会走 missing_metadata；
                // 保留 ETK 的 missing_metadata_images 分支只为口径对齐与文档可追溯。
                return replaceAllImages ? ActionMissingMetadataImages : ActionMissingMetadata;
            }

            return ActionDefault;
        }
    }
}
