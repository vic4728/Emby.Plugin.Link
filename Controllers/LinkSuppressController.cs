using System;
using MediaBrowser.Controller.Api;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Services;
using Emby.Plugin.Link.Media;

namespace Emby.Plugin.Link.Controllers
{
    /// <summary>
    /// 单条抑制请求。
    /// <c>ItemId</c> 收 Emby 内部 id（long，VICETK 侧自用，快路径）；
    /// <c>ItemIdHex</c> 收 Emby 对外 id（GUID N 格式 32 位十六进制，前端/第三方用）。
    /// 两者都传时以 <c>ItemId</c> 为准。
    /// </summary>
    [Route("/plugin/link/suppress", "POST")]
    [Route("/api/link/suppress", "POST")]
    public class LinkSuppressRequest : IReturn<LinkSuppressResponse>
    {
        /// <summary>Emby 内部 id。</summary>
        public long? ItemId { get; set; }

        /// <summary>Emby 对外 id（GUID N 格式）。</summary>
        public string ItemIdHex { get; set; }

        /// <summary>抑制窗口（秒）；不传用配置值。</summary>
        public int? Seconds { get; set; }
    }

    /// <summary>
    /// 批量抑制请求。<c>ItemIds</c> 为内部 id，<c>ItemIdsHex</c> 为对外 GUID，规则同上。
    /// </summary>
    [Route("/plugin/link/suppress-batch", "POST")]
    [Route("/api/link/suppress-batch", "POST")]
    public class LinkSuppressBatchRequest : IReturn<LinkSuppressResponse>
    {
        /// <summary>Emby 内部 id 列表。</summary>
        public long[] ItemIds { get; set; }

        /// <summary>Emby 对外 id 列表（GUID N 格式）。</summary>
        public string[] ItemIdsHex { get; set; }

        /// <summary>抑制窗口（秒）；不传默认 30。</summary>
        public int? Seconds { get; set; }
    }

    /// <summary>抑制接口响应。</summary>
    public class LinkSuppressResponse
    {
        /// <summary>是否成功。</summary>
        public bool Ok { get; set; }

        /// <summary>实际写入抑制表的条目数。</summary>
        public int Count { get; set; }

        /// <summary>补充说明（跳过的 id 等）。</summary>
        public string Detail { get; set; }
    }

    /// <summary>
    /// 抑制端点：联动服务/VICETK 在写 Emby 之前声明「接下来的变化是我自己写的」，
    /// 避免被当成用户手动编辑（那样会让自动刮削永久停摆）。
    ///
    /// 状态放在 <see cref="MediaInfoRefreshGuard"/> 的「自触发刷新抑制」表里：
    /// 单条默认 30s（批量默认 30s），由请求的 <c>Seconds</c> 覆盖。
    /// </summary>
    public class LinkSuppressController : BaseApiService
    {
        private readonly ILibraryManager _libraryManager;
        private readonly ILogger _logger;

        public LinkSuppressController(ILibraryManager libraryManager, ILogManager logManager)
        {
            _libraryManager = libraryManager;
            _logger = logManager.GetLogger(GetType().ToString());
        }

        /// <summary>
        /// 单条抑制。Body: <c>{"itemId":123,"seconds":5}</c> 或 <c>{"itemIdHex":"a1b2…","seconds":5}</c>
        /// </summary>
        /// <param name="request">请求。</param>
        /// <returns>响应。</returns>
        public object Post(LinkSuppressRequest request)
        {
            CheckToken();

            if (request == null)
            {
                throw new ResourceNotFoundException("缺少请求体");
            }

            var seconds = NormalizeSeconds(request.Seconds, 30);
            var itemId = ResolveInternalId(request.ItemId, request.ItemIdHex);

            if (itemId == 0)
            {
                _logger.Info("LinkSuppress: 条目解析失败（itemId={0}, hex={1}），跳过",
                    request.ItemId, request.ItemIdHex ?? "<none>");
                return new LinkSuppressResponse
                {
                    Ok = false,
                    Count = 0,
                    Detail = "未解析到条目"
                };
            }

            MediaInfoRefreshGuard.Instance.SuppressRefresh(itemId, seconds);
            _logger.Info("LinkSuppress: itemId={0} 抑制 {1}s", itemId, seconds);

            return new LinkSuppressResponse { Ok = true, Count = 1 };
        }

        /// <summary>
        /// 批量抑制。Body: <c>{"itemIds":[1,2,3],"seconds":30}</c>
        /// </summary>
        /// <param name="request">请求。</param>
        /// <returns>响应。</returns>
        public object Post(LinkSuppressBatchRequest request)
        {
            CheckToken();

            if (request == null)
            {
                throw new ResourceNotFoundException("缺少请求体");
            }

            var seconds = NormalizeSeconds(request.Seconds, 30);
            var guard = MediaInfoRefreshGuard.Instance;
            var count = 0;

            if (request.ItemIds != null)
            {
                foreach (var itemId in request.ItemIds)
                {
                    if (itemId == 0)
                    {
                        continue;
                    }

                    guard.SuppressRefresh(itemId, seconds);
                    count++;
                }
            }

            if (request.ItemIdsHex != null)
            {
                foreach (var hex in request.ItemIdsHex)
                {
                    var itemId = ResolveInternalId(null, hex);
                    if (itemId == 0)
                    {
                        continue;
                    }

                    guard.SuppressRefresh(itemId, seconds);
                    count++;
                }
            }

            _logger.Info("LinkSuppress: 批量抑制 {0} 条 {1}s", count, seconds);
            return new LinkSuppressResponse { Ok = true, Count = count };
        }

        /// <summary>
        /// 令牌校验（与 <see cref="LinkController"/> / <see cref="LinkMediaInfoController"/> 同款规则：
        /// 未配置 EventToken 则不校验；配置了则接受 <c>X-Link-Token</c> 头或 <c>token</c> 查询参数）。
        /// 复制而不抽取，避免改动既有 controller 的鉴权行为。
        /// </summary>
        private void CheckToken()
        {
            var expected = Plugin.Instance?.Configuration?.EventToken;
            if (string.IsNullOrEmpty(expected))
            {
                return;
            }

            var provided = Request.Headers["X-Link-Token"];
            if (string.IsNullOrEmpty(provided))
            {
                provided = Request.QueryString["token"];
            }

            if (!string.Equals(provided, expected, StringComparison.Ordinal))
            {
                throw new SecurityException("Link: 回调令牌校验失败");
            }
        }

        private long ResolveInternalId(long? internalId, string hex)
        {
            if (internalId.HasValue && internalId.Value != 0)
            {
                return internalId.Value;
            }

            if (string.IsNullOrEmpty(hex))
            {
                return 0;
            }

            Guid guid;
            if (Guid.TryParse(hex, out guid))
            {
                var item = _libraryManager == null ? null : _libraryManager.GetItemById(guid);
                return item == null ? 0 : item.InternalId;
            }

            long parsed;
            if (long.TryParse(hex, out parsed))
            {
                return parsed;
            }

            return 0;
        }

        private static int NormalizeSeconds(int? seconds, int fallback)
        {
            if (!seconds.HasValue || seconds.Value <= 0)
            {
                return fallback;
            }

            return Math.Min(seconds.Value, 3600);
        }
    }
}
