using System;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Emby.Plugin.Link.Media;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Serialization;

namespace Emby.Plugin.Link.Link
{
    /// <summary>
    /// 联动服务（VICETK）出站客户端。T01 只做「声明抑制窗口」，T02 增加「拿媒体信息目标」。
    ///
    /// 用静态 <see cref="HttpClient"/>（连接复用，不要每次 new）。两个超时分开：
    /// POST 抑制 5s（旁路优化，慢了一律放弃），GET 媒体信息 8s（VICETK 侧可能要现场换算路径）。
    ///
    /// 失败只打 Debug 并返回 null/false，**绝不抛异常** —— 这两条都是旁路链路，
    /// 抛出去只会污染 Emby 的刷新/回填线程。
    /// </summary>
    public sealed class LinkClient
    {
        /// <summary>抑制类 POST 的超时。</summary>
        private static readonly HttpClient SharedPost = CreateHttpClient(5);

        /// <summary>媒体信息 GET 的超时（比抑制宽，VICETK 侧要换算路径+查库）。</summary>
        private static readonly HttpClient SharedGet = CreateHttpClient(8);

        private readonly string _baseUrl;
        private readonly string _token;
        private readonly ILogger _logger;
        private readonly IJsonSerializer _jsonSerializer;

        /// <summary>构造客户端。</summary>
        /// <param name="baseUrl">联动服务基地址（如 http://192.168.1.10:5257）。</param>
        /// <param name="token">入站/出站共用令牌，随 <c>X-Link-Token</c> 头发送。</param>
        /// <param name="logger">插件日志。</param>
        /// <param name="jsonSerializer">响应反序列化（Emby 自带 IJsonSerializer，禁止引第三方 JSON 库）。</param>
        public LinkClient(string baseUrl, string token, ILogger logger, IJsonSerializer jsonSerializer = null)
        {
            _baseUrl = NormalizeUrl(baseUrl);
            _token = token ?? string.Empty;
            _logger = logger;
            _jsonSerializer = jsonSerializer;
        }

        /// <summary>当前基地址（去掉尾部斜杠；未配置时为空串）。</summary>
        public string BaseUrl
        {
            get { return _baseUrl; }
        }

        /// <summary>当前基地址是否为空（空 = 一切调用直接跳过）。</summary>
        public bool IsConfigured
        {
            get { return !string.IsNullOrEmpty(_baseUrl); }
        }

        /// <summary>
        /// 从插件配置构造（事件推送通道：<c>ServerUrl</c> + <c>ApiKey</c>）。配置缺失时返回 null。
        /// </summary>
        /// <param name="logger">插件日志。</param>
        /// <returns>客户端实例或 null。</returns>
        public static LinkClient FromConfiguration(ILogger logger)
        {
            var configuration = Plugin.Instance == null ? null : Plugin.Instance.Configuration;
            if (configuration == null)
            {
                return null;
            }

            return new LinkClient(configuration.ServerUrl, configuration.ApiKey, logger);
        }

        /// <summary>
        /// 从插件配置构造（媒体信息通道：<c>VicetkUrl</c> + <c>VicetkToken</c>）。
        /// **<c>VicetkUrl</c> 为空则返回 null —— 整个回填功能静默禁用**（单库、未部署 VICETK 的用户零感知）。
        /// </summary>
        /// <param name="logger">插件日志。</param>
        /// <param name="jsonSerializer">响应反序列化器。</param>
        /// <returns>客户端实例；<c>VicetkUrl</c> 未配置时返回 null。</returns>
        public static LinkClient ForMediaInfo(ILogger logger, IJsonSerializer jsonSerializer)
        {
            var configuration = Plugin.Instance == null ? null : Plugin.Instance.Configuration;
            if (configuration == null || string.IsNullOrWhiteSpace(configuration.VicetkUrl))
            {
                return null;
            }

            return new LinkClient(configuration.VicetkUrl, configuration.VicetkToken, logger, jsonSerializer);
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

        /// <summary>
        /// 取媒体信息回填目标：<c>GET {VicetkUrl}/api/emby/mediaInfo?token=&amp;path=&lt;Emby 路径&gt;</c>。
        ///
        /// <b>token 必须放 query 参数，不能放 <c>X-Link-Token</c> 头</b>（T02 真机实测：VICETK 的
        /// mediaInfo handler 只解析 <c>URL 未带 token</c>，header 形态直接 <c>token 无效</c> 拒绝）。
        ///
        /// <b>整条路径用 <see cref="Uri.EscapeDataString(string)"/> 编码</b>（连 <c>/</c> 一起编码），
        /// 因为路径里会出现中文、空格、<c>#</c>、<c>?</c>、<c>{}</c>；只编码文件名会漏掉上级目录里的特殊字符。
        ///
        /// 任何失败（未配置 / 超时 / 非 2xx / JSON 解析失败）都返回 null，由调用方按「无数据」处理。
        /// </summary>
        /// <param name="embyPath">条目路径（口径①，Emby 视角的 strm 路径）。</param>
        /// <returns>目标对象；失败返回 null。</returns>
        public async Task<MediaInfoTarget> GetMediaInfoAsync(string embyPath)
        {
            if (string.IsNullOrEmpty(_baseUrl) || string.IsNullOrEmpty(embyPath))
            {
                return null;
            }

            if (_jsonSerializer == null)
            {
                Debug("Link: 缺少 IJsonSerializer，无法解析 mediaInfo 响应");
                return null;
            }

            var url = _baseUrl + "api/emby/mediaInfo?token=" + Uri.EscapeDataString(_token)
                + "&path=" + Uri.EscapeDataString(embyPath);

            try
            {
                using (var request = new HttpRequestMessage(HttpMethod.Get, url))
                {
                    request.Headers.TryAddWithoutValidation("User-Agent", "Link-Plugin/" + Plugin.VersionString);

                    using (var response = await SharedGet.SendAsync(request).ConfigureAwait(false))
                    {
                        if (!response.IsSuccessStatusCode)
                        {
                            Debug("Link: mediaInfo 返回 HTTP {0} path={1}", (int)response.StatusCode, embyPath);
                            return null;
                        }

                        var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                        if (string.IsNullOrWhiteSpace(json))
                        {
                            Debug("Link: mediaInfo 响应为空 path={0}", embyPath);
                            return null;
                        }

                        var target = _jsonSerializer.DeserializeFromString<MediaInfoTarget>(json);
                        if (target == null)
                        {
                            Debug("Link: mediaInfo 反序列化得到 null path={0}", embyPath);
                            return null;
                        }

                        return target;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug("Link: mediaInfo 调用失败 path={0}: {1}", embyPath, ex.Message);
                return null;
            }
        }

        /// <summary>
        /// 出站单个行为事件：<c>POST {VicetkUrl}/api/emby/events</c>（T03 第 8 个方法）。
        ///
        /// **鉴权走 <c>X-Link-Token</c> 头**（与抑制端点同形态；VICETK 自己的接收端校验这个头。
        /// 注意：VICETK 的 *mediaInfo* 端点只认 query token，是那个 handler 的特殊行为，
        /// events 端点按契约 §4 用头——两种形态各归各，不要「统一」）。
        ///
        /// 序列化用 Emby 自带 <c>IJsonSerializer</c>（不许引 Newtonsoft / System.Text.Json）。
        /// 失败（未配置 / 超时 / 非 2xx / 序列化异常）返回 false 不抛——契约 §4：
        /// VICETK 侧 4xx/5xx 一律由调用方（relay 的 flush 循环）进重试队列。
        /// </summary>
        /// <param name="dto">事件 DTO。</param>
        /// <returns>HTTP 2xx 返回 true。</returns>
        public async Task<bool> PostEventAsync(object dto)
        {
            if (string.IsNullOrEmpty(_baseUrl))
            {
                Debug("Link: 未配置 VicetkUrl，跳过事件出站");
                return false;
            }

            if (_jsonSerializer == null || dto == null)
            {
                Debug("Link: 缺少 IJsonSerializer 或事件为空，跳过事件出站");
                return false;
            }

            string jsonBody;
            try
            {
                jsonBody = _jsonSerializer.SerializeToString(dto);
            }
            catch (Exception ex)
            {
                Debug("Link: 事件序列化失败: {0}", ex.Message);
                return false;
            }

            try
            {
                using (var request = new HttpRequestMessage(HttpMethod.Post, _baseUrl + "api/emby/events"))
                {
                    if (!string.IsNullOrEmpty(_token))
                    {
                        request.Headers.TryAddWithoutValidation("X-Link-Token", _token);
                    }

                    request.Headers.TryAddWithoutValidation("User-Agent", "Link-Plugin/" + Plugin.VersionString);
                    request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");

                    using (var response = await SharedPost.SendAsync(request).ConfigureAwait(false))
                    {
                        if (response.IsSuccessStatusCode)
                        {
                            return true;
                        }

                        Debug("Link: events 出站返回 HTTP {0}", (int)response.StatusCode);
                        return false;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug("Link: events 出站失败: {0}", ex.Message);
                return false;
            }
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

                    using (var response = await SharedPost.SendAsync(request).ConfigureAwait(false))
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

        private static HttpClient CreateHttpClient(int timeoutSeconds)
        {
            var client = new HttpClient
            {
                Timeout = TimeSpan.FromSeconds(timeoutSeconds)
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
                if (_logger != null)
                {
                    _logger.Debug(format, args);
                }
            }
            catch (Exception)
            {
                // 日志失败不影响主链路
            }
        }
    }
}
