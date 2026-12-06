using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Providers;

namespace Emby.Plugin.Link.Images
{
    /// <summary>
    /// VICETK 图片获取器（T04）。
    ///
    /// **跨包契约（规格 §0/§3.1，P5 §3.1 已登记）**：
    /// <list type="bullet">
    /// <item><see cref="Name"/> 必须逐字等于 <c>"VICETK Images"</c>——P5 的
    /// <c>ImageFetchers=["VICETK Images","TheMovieDb"]</c> 按此名引用；改名必须走
    /// 「P5 §3 delta 表 + embyTypeDesired 常量 + template_version+1」三处联动。</item>
    /// <item><see cref="Order"/> 必须是 <c>-100</c>——P5 的 FetcherOrder 断言值依赖
    /// （排 TheMovieDb 之前）。</item>
    /// </list>
    /// U-1/U-2 契约回归测试已钉死这两个值（改名即红）。
    ///
    /// **H16 自查（ApiProbeResults 固化）**：`IRemoteImageProvider`（GetSupportedImages/
    /// GetImages/GetImageResponse 三方法）、`IHasOrder.Order`、`IForcedProvider` 标记接口、
    /// `HttpResponseInfo` 六属性——4.8.5（编译期 SDK）与 4.10 运行时逐一核对，全部一致。
    ///
    /// **注册机制（t04 规格 §2.1 修正后口径）**：Emby 通过类型发现机制扫描
    /// <c>IRemoteImageProvider</c> 实现（与本插件的 Plugin/ServerEntry 同机制），
    /// 不经过 HostingHost 注册列表；「下拉出现 VICETK Images」（真机 B1）是注册成功的唯一判据。
    /// </summary>
    public class VicetkImageProvider : IRemoteImageProvider, IHasOrder, IForcedProvider
    {
        /// <summary>跨包契约名（逐字写死，禁止配置化；U-1 回归）。</summary>
        public const string ContractName = "VICETK Images";

        /// <summary>跨包契约排序（排 TheMovieDb 之前；U-2 回归）。</summary>
        public const int ContractOrder = -100;

        private readonly ILibraryManager _libraryManager;
        private readonly ILogger _logger;

        /// <summary>构造（Emby 类型发现按构造参数注入；参数缺解析时该 Provider 不被实例化——降级不炸）。</summary>
        /// <param name="libraryManager">媒体库管理器（按条目取 Path / 库选项）。</param>
        /// <param name="logManager">日志。</param>
        public VicetkImageProvider(ILibraryManager libraryManager, ILogManager logManager)
        {
            _libraryManager = libraryManager;
            _logger = logManager == null ? null : logManager.GetLogger(typeof(VicetkImageProvider).ToString());
        }

        /// <summary>Provider 名（跨包契约，逐字）。</summary>
        public string Name
        {
            get { return ContractName; }
        }

        /// <summary>排序（跨包契约，排 TheMovieDb 之前）。</summary>
        public int Order
        {
            get { return ContractOrder; }
        }

        /// <summary>支持的图片类型（照抄 VICETK 库策略字段，规格 §3.1）。</summary>
        /// <param name="item">条目。</param>
        /// <returns>类型列表。</returns>
        public IEnumerable<ImageType> GetSupportedImages(BaseItem item)
        {
            return new[]
            {
                ImageType.Primary,
                ImageType.Backdrop,
                ImageType.Logo,
                ImageType.Thumb,
                ImageType.Art,
                ImageType.Disc,
                ImageType.Banner
            };
        }

        /// <summary>接口要求（IImageProvider.Supports）：本 Provider 对所有条目可用——
        /// 实际候选由 GetImages 决定（无候选返回空集）。</summary>
        /// <param name="item">条目。</param>
        /// <returns>恒 true。</returns>
        public bool Supports(BaseItem item)
        {
            return item != null;
        }

        /// <summary>
        /// 候选获取：条目 Path → VICETK <c>/api/emby/images</c> → 过滤 → <see cref="RemoteImageInfo"/>。
        /// 失败（VICETK 不可达/超时）→ **空集 + Debug，不抛**——Emby 会把 Provider 异常当「无图」，
        /// 返回空是等价且安静的（规格 §3.2）。
        /// </summary>
        /// <param name="item">条目。</param>
        /// <param name="libraryOptions">库选项（含语言偏好）。</param>
        /// <param name="cancellationToken">取消。</param>
        /// <returns>候选列表（失败为空集）。</returns>
        public async Task<IEnumerable<RemoteImageInfo>> GetImages(
            BaseItem item,
            LibraryOptions libraryOptions,
            CancellationToken cancellationToken)
        {
            var empty = Enumerable.Empty<RemoteImageInfo>();
            if (item == null || string.IsNullOrEmpty(item.Path))
            {
                return empty;
            }

            // 规格 §3.2：allLang 来自 T05 拦截器写的「手动搜图」30s 状态（TryGetManualImageSearch）。
            // 该 API 归 T05，未落地前恒 false（等价于「非手动搜图」）——挂点已留，T05 接上一行即可。
            var allLang = false;

            var client = Link.LinkClient.ForImages(_logger);
            if (client == null)
            {
                Debug("GetImages 跳过：VicetkUrl 未配置 item={0}", item.Name);
                return empty;
            }

            var response = await client.GetImagesAsync(item.Path, null, allLang).ConfigureAwait(false);
            if (response == null || response.Candidates == null)
            {
                Debug("GetImages 无候选 item={0}", item.Name);
                return empty;
            }

            var results = new List<RemoteImageInfo>();
            foreach (var candidate in response.Candidates)
            {
                if (candidate == null || string.IsNullOrEmpty(candidate.Url))
                {
                    continue;
                }

                // 语言过滤（规格 §3.2）：allLang=false 时只留 zh-CN 与无语言标注
                if (!allLang && !LanguageAllowed(candidate.Language))
                {
                    continue;
                }

                // Q-2 裁决：直传原始 URL 也过白名单（host 不在 → 跳过该候选，不抛）
                var host = ExtractHost(candidate.Url);
                if (host == null || !DefaultAllowedHosts.Contains(host))
                {
                    Debug("GetImages 候选被白名单拒绝 host={0}", host ?? "<null>");
                    continue;
                }

                var info = new RemoteImageInfo
                {
                    ProviderName = ContractName,
                    Url = candidate.Url,
                    Language = candidate.Language
                };
                if (candidate.Width > 0)
                {
                    info.Width = candidate.Width;
                }

                if (candidate.Height > 0)
                {
                    info.Height = candidate.Height;
                }

                ImageType type;
                if (Enum.TryParse(candidate.Type, true, out type))
                {
                    info.Type = type;
                }

                if (candidate.CommunityRating.HasValue)
                {
                    info.CommunityRating = candidate.CommunityRating.Value;
                }

                if (candidate.Votes.HasValue)
                {
                    info.VoteCount = candidate.Votes.Value;
                }

                results.Add(info);
            }

            return results;
        }

        /// <summary>
        /// 按需代理下载。**白名单检查在前、放行在后**（team-lead 派单第 3 条：顺序别反）——
        /// host 不在白名单 → 返回空流（403 语义），白名单内 → 代理 GET 流式返回。
        /// VICETK 停服 → 5s 超时异常抛给 Emby（图裂但不卡，t04 验收 B7）。
        /// </summary>
        /// <param name="url">图源 URL（占位 URL 会在代理侧解出原始 URL；直传 URL 在这里过白名单）。</param>
        /// <param name="cancellationToken">取消。</param>
        /// <returns>响应信息。</returns>
        public async Task<HttpResponseInfo> GetImageResponse(string url, CancellationToken cancellationToken)
        {
            var host = ExtractHost(url);
            if (host == null || !DefaultAllowedHosts.Contains(host))
            {
                // Provider 层白名单拒绝 = 空响应（不抛；Emby 显示裂图；VICETK 日志 proxy-denied 指路）
                Warn("GetImageResponse 白名单拒绝 host={0}", host ?? "<null>");
                return new HttpResponseInfo
                {
                    ContentType = "image/jpeg",
                    StatusCode = HttpStatusCode.Forbidden,
                    Content = new MemoryStreamHolder(Array.Empty<byte>())
                };
            }

            var client = Link.LinkClient.ForImages(_logger);
            if (client == null)
            {
                throw new InvalidOperationException("VicetkUrl 未配置，无法代理图片");
            }

            var bytes = await client.GetImageBytesAsync(url).ConfigureAwait(false);
            if (bytes == null)
            {
                throw new InvalidOperationException("图片代理返回空（VICETK 不可达？）");
            }

            return new HttpResponseInfo
            {
                ContentType = SniffContentType(bytes),
                ContentLength = bytes.LongLength,
                Content = new MemoryStreamHolder(bytes)
            };
        }

        // ==================== 工具（Provider 内聚，不外泄） ====================

        /// <summary>语言过滤（规格 §3.2）：zh 系放行、无语言标注放行、其他语言（非手动搜图）滤掉。</summary>
        /// <param name="language">ISO 语言码。</param>
        /// <returns>允许返回 true。</returns>
        internal static bool LanguageAllowed(string language)
        {
            return ImageCore.LanguageAllowed(language);
        }

        /// <summary>从 URL 提取 host（无 scheme / 解析失败 → null）。</summary>
        /// <param name="url">URL。</param>
        /// <returns>host 小写或 null。</returns>
        internal static string ExtractHost(string url)
        {
            return ImageCore.ExtractHost(url);
        }

        /// <summary>按魔数嗅探 Content-Type（jpeg/png/webp/gif；未知 → application/octet-stream）。</summary>
        /// <param name="bytes">图片字节。</param>
        /// <returns>MIME。</returns>
        internal static string SniffContentType(byte[] bytes)
        {
            return ImageCore.SniffContentType(bytes);
        }

        /// <summary>Provider 层默认白名单（与配置 ImageProxyAllowedHosts 缺省值一致；Go 侧仍是权威防线）。</summary>
        internal static readonly HashSet<string> DefaultAllowedHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "image.tmdb.org",
            "assets.fanart.tv",
            "doubanio.com"
        };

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
            }
        }

        private void Warn(string format, params object[] args)
        {
            try
            {
                if (_logger != null)
                {
                    _logger.Warn(format, args);
                }
            }
            catch (Exception)
            {
            }
        }

        /// <summary>内存流的 Stream 适配（HttpResponseInfo.Content 需要 Stream；不引额外依赖）。</summary>
        internal sealed class MemoryStreamHolder : System.IO.Stream
        {
            private readonly System.IO.MemoryStream _inner;

            /// <summary>构造。</summary>
            /// <param name="bytes">字节。</param>
            public MemoryStreamHolder(byte[] bytes)
            {
                _inner = new System.IO.MemoryStream(bytes ?? Array.Empty<byte>(), false);
            }

            /// <inheritdoc/>
            public override bool CanRead
            {
                get { return _inner.CanRead; }
            }

            /// <inheritdoc/>
            public override bool CanSeek
            {
                get { return _inner.CanSeek; }
            }

            /// <inheritdoc/>
            public override bool CanWrite
            {
                get { return false; }
            }

            /// <inheritdoc/>
            public override long Length
            {
                get { return _inner.Length; }
            }

            /// <inheritdoc/>
            public override long Position
            {
                get { return _inner.Position; }
                set { _inner.Position = value; }
            }

            /// <inheritdoc/>
            public override void Flush()
            {
            }

            /// <inheritdoc/>
            public override int Read(byte[] buffer, int offset, int count)
            {
                return _inner.Read(buffer, offset, count);
            }

            /// <inheritdoc/>
            public override long Seek(long offset, System.IO.SeekOrigin origin)
            {
                return _inner.Seek(offset, origin);
            }

            /// <inheritdoc/>
            public override void SetLength(long value)
            {
                throw new NotSupportedException();
            }

            /// <inheritdoc/>
            public override void Write(byte[] buffer, int offset, int count)
            {
                throw new NotSupportedException();
            }
        }
    }
}
