using System.Collections.Generic;
using MediaBrowser.Model.Services;

namespace Emby.Plugin.Link.Controllers
{
    /// <summary>
    /// 刷新通知请求：VICETK 增量同步/刮削/翻译完成后，把片目清单交给插件，
    /// 由插件在 Emby 进程内执行「刷新 + 媒体信息回填」。
    ///
    /// 端点：POST /api/link/refresh-notify（双头直调：X-Emby-Token + X-Link-Token）。
    /// 备用：POST /plugin/link/refresh-notify（登录态，本期不用）。
    /// </summary>
    [Route("/api/link/refresh-notify", "POST")]
    [Route("/plugin/link/refresh-notify", "POST")]
    public class LinkRefreshNotifyRequest : IReturn<LinkRefreshNotifyResponse>
    {
        /// <summary>片目清单；单批建议 ≤ 500（对齐 suppress-batch 上限）。</summary>
        public List<LinkRefreshNotifyItem> Items { get; set; }
    }

    /// <summary>
    /// 单条片目通知。字段命名口径：Go 侧发 camelCase，此处 PascalCase
    /// （ServiceStack 反序列化大小写不敏感，与 <c>itemIdHex</c> 命 <c>ItemIdHex</c> 同款）。
    /// </summary>
    public class LinkRefreshNotifyItem
    {
        /// <summary>
        /// 口径①：Emby 视角 strm/目录路径（/mnt/share1/...），与 mediaInfo 的 <c>path</c> 同口径。
        /// <c>ItemId</c> 为空时必填。
        /// </summary>
        public string Path { get; set; }

        /// <summary>
        /// Emby 对外 id（GUID N 32hex）；提供时省一次 FindByPath，<c>Path</c> 仍作日志/兜底。
        /// </summary>
        public string ItemId { get; set; }

        /// <summary>动作：added / updated / deleted。</summary>
        public string Action { get; set; }

        /// <summary>刷新后是否回填 MediaStreams（默认开）。属性初始化保证「省略即 true」。</summary>
        public bool RestoreMedia { get; set; } = true;

        /// <summary>false=Default 重扫读 NFO；true=FullRefresh+ReplaceAllMetadata 重刮。</summary>
        public bool ReScrape { get; set; }
    }

    /// <summary>刷新通知响应（PascalCase，Go 侧按 PascalCase 读）。</summary>
    public class LinkRefreshNotifyResponse
    {
        /// <summary>成功受理的条数（scheduled / library-refresh / deleted）。</summary>
        public int Accepted { get; set; }

        /// <summary>拒绝的条数（not-found / skipped）。</summary>
        public int Rejected { get; set; }

        /// <summary>逐条结果。</summary>
        public List<LinkRefreshNotifyResult> Results { get; set; }
    }

    /// <summary>单条结果。</summary>
    public class LinkRefreshNotifyResult
    {
        /// <summary>请求里的路径。</summary>
        public string Path { get; set; }

        /// <summary>最终定位到的 Emby 条目 id（GUID N）。</summary>
        public string ItemId { get; set; }

        /// <summary>请求里的动作。</summary>
        public string Action { get; set; }

        /// <summary>scheduled / library-refresh / deleted / not-found / skipped。</summary>
        public string Status { get; set; }

        /// <summary>状态原因（leaf-refresh / root-refresh / entry-removed / not-found ...）。</summary>
        public string Reason { get; set; }
    }
}
