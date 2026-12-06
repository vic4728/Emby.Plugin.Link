using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;

namespace Emby.Plugin.Link.Media
{
    /// <summary>
    /// 回填条目种类：跳过 / 叶子（单条目）/ 根（整树递归）。
    /// </summary>
    public enum MediaInfoRestoreKind
    {
        /// <summary>不处理（既不是叶子也不是容器）。</summary>
        Skip = 0,

        /// <summary>叶子条目：电影 / 分集，排单条目回填（延迟 3s）。</summary>
        Leaf = 1,

        /// <summary>容器条目：剧集根 / 季 / 合集 / 库文件夹等，排整树回填（延迟 12s）。</summary>
        Root = 2
    }

    /// <summary>
    /// 回填条目类型分类器（**纯类型判断，无 IO / 无服务依赖**，便于单测）。
    ///
    /// 从 <see cref="MediaInfoRestoreService.ScheduleItem"/> 抽出，原因有二：
    /// <list type="number">
    /// <item>类型分支是「库级刷新不回填」这个缺陷的唯一根因，必须能离线钉死，不能在真机才暴露。</item>
    /// <item>分类本身与延迟、并发槽、VICETK 查询无关，抽成纯函数才不会为了测一个 if 拖进一堆 mock。</item>
    /// </list>
    ///
    /// **为什么容器分支用 <c>item is Folder</c> 一个判断就够**：
    /// Emby 实体继承链里 <c>CollectionFolder</c> / <c>UserRootFolder</c> / <c>UserView</c> /
    /// <c>AggregateFolder</c> 以及普通文件夹，全部派生自 <c>Folder</c>。而「刷新媒体库」走库级刷新，
    /// 刷新条目的 <c>Id</c> 正是 <c>CollectionFolder</c>（真机证据：5996/5998/6000/6002/6004）。
    /// 所以只写 <c>CollectionFolder</c> 会漏掉根文件夹与普通文件夹；写全基类 <c>Folder</c> 最稳。
    /// 被顺带覆盖的非视频容器（播放列表 / 相册 / 音乐专辑等）走整树时 <c>IncludeItemTypes</c>
    /// 只查 <c>Episode/Movie</c>，子树必然为空 → 记一条 Debug 就返回，无副作用。
    /// </summary>
    public static class MediaInfoRestoreKindClassifier
    {
        /// <summary>
        /// 按条目运行时类型分类。
        /// </summary>
        /// <param name="item">待分类条目，可为 null。</param>
        /// <returns>分类结果（null → <see cref="MediaInfoRestoreKind.Skip"/>）。</returns>
        public static MediaInfoRestoreKind Classify(BaseItem item)
        {
            if (item == null)
            {
                return MediaInfoRestoreKind.Skip;
            }

            // 叶子：电影 / 分集。Movie 与 Episode 都继承自 Video，但 Video 本身不在此列，
            // 避免把其它 Video 派生类型误当叶子。
            if (item is Episode || item is MediaBrowser.Controller.Entities.Movies.Movie)
            {
                return MediaInfoRestoreKind.Leaf;
            }

            // 容器：剧集根 / 季 / 合集（显式列出，保持意图可读）+ 一切文件夹（库文件夹等）。
            // Folder 是 Series/Season/BoxSet/CollectionFolder/UserRootFolder/UserView 的基类。
            if (item is Series || item is Season || item is BoxSet || item is Folder)
            {
                return MediaInfoRestoreKind.Root;
            }

            return MediaInfoRestoreKind.Skip;
        }
    }
}
