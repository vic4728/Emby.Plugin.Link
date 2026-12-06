using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Emby.Plugin.Link.Images
{
    /// <summary>
    /// T04 图片链的**纯逻辑核心**（零 Emby 依赖——源码链接进单测工程，规格 §8 测试基建纪律）。
    ///
    /// 三块内容：
    /// <list type="bullet">
    /// <item><see cref="ImageScoring.Apply"/>：选图打分（score → width/MinWidth → votes，规格 U-6）；</item>
    /// <item><see cref="ImagePlaceholder"/>：占位 URL 构造/解码（base64url，规格 U-9）；</item>
    /// <item><see cref="ImageDownloadLimit"/>：三态 downloadLimit（respect/download/stub，Q-1，规格 U-10/11）；</item>
    /// <item><see cref="ImageSniffer"/>：魔数嗅探（ContentType / 扩展名）。</item>
    /// </list>
    ///
    /// 注意：与 Emby 类型交互的部分（SetImage/Prune/Suppress）在 <c>VicetkImagePolicy</c>
    /// （依赖 Controller，无法进测试工程）——那里只做胶水，判定逻辑全部在本类。
    /// </summary>
    public static class ImageCore
    {
        /// <summary>占位 URL 的 ns 段（Go 侧代理缓存命名空间——跨包契约的一部分）。</summary>
        public const string ProxyNamespace = "vicetkimg";

        /// <summary>
        /// 选图打分（规格 U-6）：score 优先 → width 次之（minWidth 以下淘汰）→ votes；截断到 limit。
        /// </summary>
        /// <param name="candidates">候选。</param>
        /// <param name="limit">上限（&lt;=0 时取 1）。</param>
        /// <param name="minWidth">最小宽（0 = 不限；width 未知的候选视为「不限」，交给显示层判断）。</param>
        /// <returns>按分排序后的候选。</returns>
        public static List<ImageCandidateDto> Apply(
            List<ImageCandidateDto> candidates,
            int limit,
            int minWidth)
        {
            var result = new List<ImageCandidateDto>();
            if (candidates == null || candidates.Count == 0)
            {
                return result;
            }

            var effectiveLimit = limit > 0 ? limit : 1;

            IEnumerable<ImageCandidateDto> filtered = candidates;
            if (minWidth > 0)
            {
                filtered = filtered.Where(c => c == null || c.Width <= 0 || c.Width >= minWidth);
            }

            return filtered
                .OrderByDescending(c => c == null ? 0d : (c.Score ?? 0d))
                .ThenByDescending(c => c == null ? 0 : c.Width)
                .ThenByDescending(c => c == null ? 0 : (c.Votes ?? 0))
                .Take(effectiveLimit)
                .ToList();
        }

        /// <summary>
        /// 占位 URL 构造（规格 §5 逐字形态）：`&lt;base&gt;/api/link/image?u=&lt;base64url&gt;&ns=vicetkimg`。
        /// base64url（`-`/`_` 替代 `+`/`/`，无 padding）——URL 安全。
        /// </summary>
        /// <param name="vicetkBase">VICETK 基址（可空）。</param>
        /// <param name="originalUrl">原始图源 URL。</param>
        /// <returns>占位 URL。</returns>
        public static string BuildPlaceholderUrl(string vicetkBase, string originalUrl)
        {
            var base64 = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(originalUrl ?? string.Empty));
            var base64url = base64.Replace('+', '-').Replace('/', '_').TrimEnd('=');
            var prefix = string.IsNullOrEmpty(vicetkBase) ? string.Empty : vicetkBase.TrimEnd('/') + "/";
            return prefix + "api/link/image?u=" + base64url + "&ns=" + ProxyNamespace;
        }

        /// <summary>占位 URL 解码（U-9 往返验证）。</summary>
        /// <param name="placeholder">占位 URL。</param>
        /// <returns>原始 URL。</returns>
        public static string DecodePlaceholderUrl(string placeholder)
        {
            if (string.IsNullOrEmpty(placeholder))
            {
                return string.Empty;
            }

            var marker = "?u=";
            var start = placeholder.IndexOf(marker, StringComparison.Ordinal);
            if (start < 0)
            {
                return string.Empty;
            }

            start += marker.Length;
            var end = placeholder.IndexOf('&', start);
            var encoded = end < 0 ? placeholder.Substring(start) : placeholder.Substring(start, end - start);
            var base64 = encoded.Replace('-', '+').Replace('_', '/');
            switch (base64.Length % 4)
            {
                case 2:
                    base64 += "==";
                    break;
                case 3:
                    base64 += "=";
                    break;
            }

            try
            {
                return System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(base64));
            }
            catch (FormatException)
            {
                return string.Empty;
            }
        }

        /// <summary>
        /// 三态 downloadLimit（U-10/U-11；Q-1 裁决 rev5：默认 respect 而非 download——
        /// 「尊重用户库设置」是主文档 §6.3 的设计意图，download 默认会违背
        /// `DownloadImagesInAdvance=false` 的用户意图）。
        /// </summary>
        /// <param name="mode">配置三态（respect/download/stub；未知值按 respect 保守处理）。</param>
        /// <param name="downloadInAdvance">库设置（respect 态读取）。</param>
        /// <param name="candidateCount">候选数。</param>
        /// <param name="ruleLimit">规则上限。</param>
        /// <returns>真下载的张数上限（0 = 全占位）。</returns>
        public static int ComputeDownloadLimit(string mode, bool downloadInAdvance, int candidateCount, int ruleLimit)
        {
            var modeNormalized = (mode ?? string.Empty).Trim().ToLowerInvariant();
            var limit = ruleLimit > 0 ? ruleLimit : 0;
            if (limit > candidateCount)
            {
                limit = candidateCount;
            }

            switch (modeNormalized)
            {
                case "download":
                    return limit;
                case "stub":
                    return 0;
                case "respect":
                default:
                    return downloadInAdvance ? limit : 0;
            }
        }

        /// <summary>按魔数嗅探 MIME（U 嗅探用例；jpeg/png/gif/webp；未知 octet-stream）。</summary>
        /// <param name="bytes">字节。</param>
        /// <returns>MIME。</returns>
        public static string SniffContentType(byte[] bytes)
        {
            if (bytes == null || bytes.Length < 4)
            {
                return "application/octet-stream";
            }

            if (bytes[0] == 0xFF && bytes[1] == 0xD8)
            {
                return "image/jpeg";
            }

            if (bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
            {
                return "image/png";
            }

            if (bytes[0] == 0x47 && bytes[1] == 0x49 && bytes[2] == 0x46)
            {
                return "image/gif";
            }

            if (bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x46)
            {
                return "image/webp";
            }

            return "application/octet-stream";
        }

        /// <summary>按魔数给扩展名（落盘临时文件用）。</summary>
        /// <param name="bytes">字节。</param>
        /// <returns>扩展名（含点）。</returns>
        public static string SniffExtension(byte[] bytes)
        {
            var mime = SniffContentType(bytes);
            switch (mime)
            {
                case "image/jpeg":
                    return ".jpg";
                case "image/png":
                    return ".png";
                case "image/gif":
                    return ".gif";
                case "image/webp":
                    return ".webp";
                default:
                    return ".bin";
            }
        }

        /// <summary>语言过滤（规格 §3.2）：zh 系放行、无标注放行、其他滤掉（allLang=false 时）。</summary>
        /// <param name="language">ISO 码。</param>
        /// <returns>允许 true。</returns>
        public static bool LanguageAllowed(string language)
        {
            if (string.IsNullOrEmpty(language))
            {
                return true;
            }

            return language.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 从 URL 提取 host 并做 scheme 白名单（R17 防线②；非 http/https → null）。
        /// **不查白名单**——那是调用方（Provider/Go 代理）的职责，这里只负责安全提取。
        /// </summary>
        /// <param name="url">URL。</param>
        /// <returns>host 小写或 null。</returns>
        public static string ExtractHost(string url)
        {
            if (string.IsNullOrEmpty(url))
            {
                return null;
            }

            Uri uri;
            if (!Uri.TryCreate(url, UriKind.Absolute, out uri))
            {
                return null;
            }

            if (!string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return uri.Host.ToLowerInvariant();
        }
    }
}
