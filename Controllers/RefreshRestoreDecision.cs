using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;

namespace Emby.Plugin.Link.Controllers
{
    /// <summary>
    /// QA-01 修复的决策核心：refresh 指令受理后，回填调度该不该发生、以什么形态发生。
    ///
    /// 从 <see cref="LinkController.ScheduleRestoreAfterRefresh"/> 抽成纯函数的原因
    /// （与 <c>MediaInfoRestoreKindClassifier</c> / <c>RefreshResolver</c> 同一哲学）：
    /// 控制器本体依赖 Emby.Api / 运行时库服务，离线无法实例化；而这里真正要钉死的是
    /// 「Movie/Episode → tree=false」「Series/Season/Folder → tree=true」「其余/Skip → 不调度」
    /// 的门控矩阵——错一行就是「整棵剧被清流不回填」或「对不支持的条目瞎排回填」。
    /// </summary>
    public static class RefreshRestoreDecision
    {
        /// <summary>
        /// 判定回填调度形态。叶子（Movie/Episode）单条目；容器（Series/Season/BoxSet/Folder）
        /// 整树递归；其余（Person/Playlist/音乐等）不调度。
        /// </summary>
        /// <param name="item">refresh 指令解析到的条目（可为 null）。</param>
        /// <returns>(shouldTrigger, tree)：shouldTrigger=false 表示该条目不调度回填。</returns>
        public static System.Tuple<bool, bool> Decide(BaseItem item)
        {
            if (item == null)
            {
                return System.Tuple.Create(false, false);
            }

            if (item is Episode || item is MediaBrowser.Controller.Entities.Movies.Movie)
            {
                return System.Tuple.Create(true, false); // 叶子：单条目回填（3s 延迟）
            }

            if (item is Series || item is Season || item is BoxSet || item is Folder)
            {
                return System.Tuple.Create(true, true); // 容器：整树回填（12s 延迟）
            }

            return System.Tuple.Create(false, false); // Skip：类型不处理
        }
    }
}
