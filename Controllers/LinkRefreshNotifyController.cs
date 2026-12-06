using System;
using System.Collections.Generic;
using Emby.Plugin.Link.Refresh;
using MediaBrowser.Controller.Api;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Services;

namespace Emby.Plugin.Link.Controllers
{
    /// <summary>
    /// 刷新通知端点：VICETK 增量同步完成后，把片目清单交给插件，由插件在 Emby 进程内执行刷新 + 回填。
    ///
    /// 鉴权沿用 <c>/api/link/*</c> 现有规则（复制版 <c>CheckToken()</c>，不抽取以免改动既有 controller）：
    /// 未配置 EventToken 则不校验；配置了则接受 <c>X-Link-Token</c> 头或 <c>token</c> 查询参数。
    /// 调用方必须同时带 <c>X-Emby-Token</c>（过 Emby 4.10 全局鉴权）。
    /// </summary>
    public class LinkRefreshNotifyController : BaseApiService
    {
        private readonly ILibraryManager _libraryManager;
        private readonly ILogger _logger;
        private readonly RefreshNotifyService _service;

        /// <summary>构造控制器。</summary>
        /// <param name="libraryManager">媒体库管理器。</param>
        /// <param name="logManager">日志管理器。</param>
        public LinkRefreshNotifyController(ILibraryManager libraryManager, ILogManager logManager)
        {
            _libraryManager = libraryManager;
            _logger = logManager.GetLogger(GetType().ToString());
            _service = new RefreshNotifyService(libraryManager, logManager);
        }

        /// <summary>
        /// 处理刷新通知。请求体：<c>{"items":[{"path":"...","action":"added","restoreMedia":true,"reScrape":false}]}</c>。
        /// </summary>
        /// <param name="request">请求。</param>
        /// <returns>响应（Accepted/Rejected/Results）。</returns>
        public object Post(LinkRefreshNotifyRequest request)
        {
            CheckToken();

            if (request == null)
            {
                throw new ResourceNotFoundException("缺少请求体");
            }

            var items = request.Items ?? new List<LinkRefreshNotifyItem>();
            var results = _service.Process(items);

            var response = new LinkRefreshNotifyResponse
            {
                Accepted = 0,
                Rejected = 0,
                Results = results
            };

            foreach (var result in results)
            {
                if (result == null)
                {
                    continue;
                }

                if (IsAccepted(result.Status))
                {
                    response.Accepted++;
                }
                else
                {
                    response.Rejected++;
                }
            }

            _logger.Info("LinkRefreshNotify: accepted={0} rejected={1}", response.Accepted, response.Rejected);
            return response;
        }

        /// <summary>
        /// 令牌校验（与 <see cref="LinkController"/> / <see cref="LinkMediaInfoController"/> /
        /// <see cref="LinkSuppressController"/> 同款规则）。复制而不抽取，避免改动既有 controller 的鉴权行为。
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

        private static bool IsAccepted(string status)
        {
            return status == RefreshNotifyService.StatusScheduled
                || status == RefreshNotifyService.StatusLibraryRefresh
                || status == RefreshNotifyService.StatusDeleted;
        }
    }
}
