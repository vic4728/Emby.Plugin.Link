using System;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using MediaBrowser.Model.Logging;

namespace Emby.Plugin.Link.Link
{
    /// <summary>
    /// 联动服务（VICETK）出站客户端。T01 只实现「声明抑制窗口」这一件事。
    ///
    /// 用静态 <see cref="HttpClient"/>（连接复用，不要每次 new），超时 5s；
    /// 失败只打 Debug/Info 日志并返回 false，**绝不抛异常**——抑制是旁路优化，不能影响刷新主链路。
    /// </summary>
    public sealed class LinkClient
    {
        private static readonly HttpClient Shared = CreateHttpClient();

        private readonly string _baseUrl;
        private readonly string _token;
        private readonly ILogger _logger;

        /// <summary>构造客户端。</summary>
        /// <param name="baseUrl">联动服务基地址（如 http://192.168.1.10:5257）。</param>
        /// <param name="token">入站/出站共用令牌，随 <c>X-Link-Token</c> 头发送。</param>
        /// <param name="logger">插件日志。</param>
        public LinkClient(string baseUrl, string token, ILogger logger)
        {
            _baseUrl = NormalizeUrl(baseUrl);
            _token = token ?? string.Empty;
            _logger = logger;
        }

        /// <summary>当前基地址（去掉尾部斜杠；未配置时为空串）。</summary>
        public string BaseUrl => _baseUrl;

        /// <summary>从插件配置构造；配置缺失时返回 null（调用方需判空）。</summary>
        /// <param name="logger">插件日志。</param>
        /// <returns>客户端实例或 null。</returns>
        public static LinkClient FromConfiguration(ILogger logger)
        {
            var configuration = Plugin.Instance?.Configuration;
            if (configuration == null)
            {
                return null;
            }

            return new LinkClient(configuration.ServerUrl, configuration.ApiKey, logger);
        }

        /// <summary>
        /// 声明「接下来 N 秒内该条目的变化是我自己写的」。失败返回 false，不抛异常。
        /// </summary>
        /// <param name="itemId">Emby 内部 id。</param>
        /// <param name="seconds">抑制窗口秒数。</param>
        /// <returns>HTTP 2xx 返回 true。</returns>
        public async Task<bool> SuppressAsync(long itemId, int seconds)
        {
            var body = "{\"itemId\":" + itemId.ToString() + ",\"seconds\":" + seconds.ToString() + "}";
            return await PostAsync("/api/link/suppress", body).ConfigureAwait(false);
        }

        /// <summary>
        /// 批量声明抑制窗口。失败返回 false，不抛异常。
        /// </summary>
        /// <param name="itemIds">Emby 内部 id 数组。</param>
        /// <param name="seconds">抑制窗口秒数。</param>
        /// <returns>HTTP 2xx 返回 true。</returns>
        public async Task<bool> SuppressBatchAsync(long[] itemIds, int seconds)
        {
            if (itemIds == null || itemIds.Length == 0)
            {
                return false;
            }

            var body = new StringBuilder();
            body.Append("{\"itemIds\":[");
            for (var i = 0; i < itemIds.Length; i++)
            {
                if (i > 0)
                {
                    body.Append(',');
                }

                body.Append(itemIds[i].ToString());
            }

            body.Append("],\"seconds\":").Append(seconds.ToString()).Append('}');
            return await PostAsync("/api/link/suppress-batch", body.ToString()).ConfigureAwait(false);
        }

        private async Task<bool> PostAsync(string path, string jsonBody)
        {
            if (string.IsNullOrEmpty(_baseUrl))
            {
                Debug("Link: 未配置联动服务地址，跳过 {0}", path);
                return false;
            }

            try
            {
                using (var request = new HttpRequestMessage(HttpMethod.Post, _baseUrl + path.TrimStart('/')))
                {
                    if (!string.IsNullOrEmpty(_token))
                    {
                        request.Headers.TryAddWithoutValidation("X-Link-Token", _token);
                    }

                    request.Headers.TryAddWithoutValidation("User-Agent", "Link-Plugin/" + Plugin.VersionString);
                    request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");

                    using (var response = await Shared.SendAsync(request).ConfigureAwait(false))
                    {
                        if (response.IsSuccessStatusCode)
                        {
                            return true;
                        }

                        Debug("Link: {0} 返回 HTTP {1}", path, (int)response.StatusCode);
                        return false;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug("Link: {0} 调用失败: {1}", path, ex.Message);
                return false;
            }
        }

        private static HttpClient CreateHttpClient()
        {
            var client = new HttpClient
            {
                Timeout = TimeSpan.FromSeconds(5)
            };
            return client;
        }

        private static string NormalizeUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url))
            {
                return string.Empty;
            }

            var trimmed = url.Trim();
            return trimmed.EndsWith("/", StringComparison.Ordinal) ? trimmed : trimmed + "/";
        }

        private void Debug(string format, params object[] args)
        {
            try
            {
                _logger?.Debug(format, args);
            }
            catch (Exception)
            {
                // 日志失败不影响主链路
            }
        }
    }
}
