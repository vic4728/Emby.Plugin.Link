using System;

namespace Emby.Plugin.Link.Media
{
    /// <summary>
    /// 路径口径防御（设计 §5.0）。三种路径千万不能混：
    ///
    /// <list type="number">
    /// <item>① <b>Emby 视角的 strm 路径</b>：<c>/mnt/share1/电影/x/x.strm</c> —— <c>item.Path</c> 永远是这一种；</item>
    /// <item>② <b>VICETK 本地 strm 路径</b>：<c>/media/电影/x/x.strm</c> —— VICETK 侧用，需换算；</item>
    /// <item>③ <b>挂载真实文件</b>：<c>/mnt/cloudnas/115open/电影/x/x.mkv</c> —— ffprobe 的输入，需从 ② 换。</item>
    /// </list>
    ///
    /// ① 与 ② 是**不同前缀**，③ 与 Emby 是**同前缀**。把 ① 当 ③ 送进 ffprobe 会 100% 失败，
    /// 因为 Emby 容器里 <c>/mnt/share1</c> 指向的是 <c>115-station/media</c>，里面只有 <c>.strm</c> 没有真实视频。
    /// 这种失败如果只是「探测不到」就静默返回，排查成本极高（看起来像挂载坏了），
    /// 所以这里显式识别并**报 Error**，把口径错误和真实的探测失败区分开。
    /// </summary>
    public static class MediaInfoPathGuard
    {
        /// <summary>Emby 侧 strm 挂载前缀（口径①）。送进 ffprobe 必然失败。</summary>
        private const string StrmRootPrefix = "/mnt/share1/";

        /// <summary>判断路径是否是「Emby 视角的 strm 路径」（口径①，不能当 probePath 用）。</summary>
        /// <param name="path">待判断路径。</param>
        /// <returns>是 strm 挂载前缀返回 true。</returns>
        public static bool IsStrmRootPath(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return false;
            }

            return path.StartsWith(StrmRootPrefix, StringComparison.Ordinal);
        }

        /// <summary>口径错误时的固定提示（日志里带上，省得下次再查一遍）。</summary>
        /// <param name="path">被拒的路径。</param>
        /// <returns>人类可读的说明。</returns>
        public static string DescribeMismatch(string path)
        {
            return "probePath 是口径①（Emby strm 路径 " + (path ?? "<空>")
                + "），该目录下只有 .strm 没有真实媒体文件，ffprobe 必然失败；"
                + "正确口径是③（挂载真实文件，如 /mnt/cloudnas/…/x.mkv）";
        }
    }
}
