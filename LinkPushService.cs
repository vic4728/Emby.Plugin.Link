using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Emby.Plugin.Link.Model;
using MediaBrowser.Common.Net;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Serialization;

namespace Emby.Plugin.Link
{
    /// <summary>
    /// 出站推送服务：插件 -&gt; 联动服务 HTTP POST。
    /// 使用 Emby 注入的 IHttpClient 与 IJsonSerializer，保证单 DLL 无第三方依赖。
    /// </summary>
    public class LinkPushService
    {
        private readonly IHttpClient _httpClient;
        private readonly IJsonSerializer _jsonSerializer;
        private readonly ILogger _logger;

        public LinkPushService(IHttpClient httpClient, IJsonSerializer jsonSerializer, ILogManager logManager)
        {
            _httpClient = httpClient;
            _jsonSerializer = jsonSerializer;
            _logger = logManager.GetLogger(GetType().ToString());
        }

        private static string NormalizeUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return string.Empty;
            return url.EndsWith("/", StringComparison.Ordinal) ? url : url + "/";
        }

        /// <summary>
        /// 推送事件批次到联动服务 POST {ServerUrl}/api/link/events
        /// </summary>
        public async Task PushEventsAsync(List<LinkItemDto> events, string batchType)
        {
            var config = Plugin.Instance?.Configuration;
            if (config == null || string.IsNullOrWhiteSpace(config.ServerUrl))
            {
                _logger.Info("Link: 未配置联动服务地址，跳过推送");
                return;
            }

            var batch = new LinkEventBatchDto
            {
                ServerName = Plugin.Instance?.Name ?? "Emby",
                BatchType = batchType,
                Timestamp = DateTime.UtcNow.ToString("o"),
                Events = events ?? new List<LinkItemDto>()
            };

            var url = NormalizeUrl(config.ServerUrl) + "api/link/events";

            var options = new HttpRequestOptions
            {
                Url = url,
                LogErrorResponseBody = true,
                RequestContentType = "application/json"
            };
            options.RequestHeaders["X-Link-Token"] = config.ApiKey ?? string.Empty;
            options.RequestHeaders["Accept"] = "application/json";

            // 已核实形态（danmu 同款）：RequestContent 为 ReadOnlyMemory&lt;char&gt;
            var body = _jsonSerializer.SerializeToString(batch);
            options.RequestContent = body.ToCharArray();

            try
            {
                // 已核实的 SDK 签名：SendAsync(HttpRequestOptions, string httpMethod)
                using (var response = await _httpClient.SendAsync(options, "POST").ConfigureAwait(false))
                {
                    _logger.Info("Link: 推送 {0} 条事件({1})完成，HTTP {2}", batch.Events.Count, batchType, response.StatusCode);
                }
            }
            catch (Exception ex)
            {
                _logger.Error("Link: 推送失败 ({0}): {1}", url, ex.Message);
                throw;
            }
        }
    }
}
