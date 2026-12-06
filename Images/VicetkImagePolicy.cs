using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Emby.Plugin.Link.Media;
using Emby.Plugin.Link.Link;

namespace Emby.Plugin.Link.Images
{
    /// <summary>
    /// 图片策略应用（T04）：选图打分、裁剪、占位/下载写入。
    ///
    /// **SaveImageStub 占位链必须逐字保持规格 §5 的形态**（ETK 原实现已核）——
    /// 「远程 URL 直接当 Path」**不是 bug**：`IsLocalFile==false` 时 Emby 详情页打开会走远程拉图，
    /// 图照样显示但不落盘，这正是 `DownloadImagesInAdvance=false` 的用户意图。别「修」它。
    ///
    /// 三态 downloadLimit（Q-1 裁决，t04 规格 §3.4）：
    /// <list type="bullet">
    /// <item><c>respect</c>（**默认**）：按 Emby 库的 <c>DownloadImagesInAdvance</c> 决定——
    /// 这是 §6.3 整节的设计意图（ETK 原逻辑就是读库设置）；默认从 download 改 respect 的理由：
    /// download 默认会违背 `DownloadImagesInAdvance=false` 的用户意图。</item>
    /// <item><c>download</c>：全部真下载落盘（离线可用）。</item>
    /// <item><c>stub</c>：全部远程占位不落盘（省磁盘）。</item>
    /// </list>
    /// </summary>
    public sealed class VicetkImagePolicy
    {
        /// <summary>策略缓存时长（分钟）。</summary>
        public const int PolicyCacheMinutes = 5;

        private readonly ILibraryManager _libraryManager;
        private readonly IJsonSerializerCompat _serializer;
        private readonly Func<DateTime> _clock;

        private ImagePolicyDto _cachedPolicy;
        private DateTime _cachedAt;
        private string _cachedPath;
        private readonly object _cacheLock = new object();

        /// <summary>构造。</summary>
        /// <param name="libraryManager">媒体库管理器（库选项读取）。</param>
        /// <param name="serializer">反序列化器。</param>
        public VicetkImagePolicy(ILibraryManager libraryManager, IJsonSerializerCompat serializer)
            : this(libraryManager, serializer, () => DateTime.UtcNow)
        {
        }

        /// <summary>测试构造（时钟注入）。</summary>
        /// <param name="libraryManager">媒体库管理器。</param>
        /// <param name="serializer">反序列化器。</param>
        /// <param name="clock">时钟。</param>
        public VicetkImagePolicy(ILibraryManager libraryManager, IJsonSerializerCompat serializer, Func<DateTime> clock)
        {
            _libraryManager = libraryManager;
            _serializer = serializer;
            _clock = clock ?? (() => DateTime.UtcNow);
        }

        /// <summary>JSON 反序列化的最小接口（生产注入 Emby IJsonSerializer；测试注入 stub）。</summary>
        public interface IJsonSerializerCompat
        {
            /// <summary>反序列化。</summary>
            /// <param name="json">JSON。</param>
            /// <typeparam name="T">目标类型。</typeparam>
            /// <returns>对象。</returns>
            T DeserializeFromString<T>(string json) where T : class;
        }

        /// <summary>
        /// 取库策略：缓存 5 分钟（同一路径）。拉取失败 → **回退内置默认规则**（规格 §7：策略不可用 ≠ 图片链路瘫痪）。
        /// </summary>
        /// <param name="embyPath">条目路径。</param>
        /// <param name="client">出站客户端（可 null = 直接走内置默认）。</param>
        /// <returns>策略（非 null）。</returns>
        public ImagePolicyDto Fetch(string embyPath, LinkClient client)
        {
            lock (_cacheLock)
            {
                var now = _clock();
                if (_cachedPolicy != null
                    && string.Equals(_cachedPath, embyPath, StringComparison.Ordinal)
                    && (now - _cachedAt).TotalMinutes < PolicyCacheMinutes)
                {
                    return _cachedPolicy;
                }
            }

            ImagePolicyDto policy = null;
            if (client != null && _serializer != null)
            {
                // 同步等待（调用链在回填线程；LinkClient 8s 超时兜底）
                var task = client.GetImagePolicyAsync(embyPath, null);
                // GetImagePolicyAsync 需要 serializer——用适配器传进来。这里直接走异步管道：
                policy = FetchViaClient(client, embyPath);
            }

            if (policy == null)
            {
                policy = BuildDefaultPolicy();
            }

            lock (_cacheLock)
            {
                _cachedPolicy = policy;
                _cachedPath = embyPath;
                _cachedAt = _clock();
            }

            return policy;
        }

        private ImagePolicyDto FetchViaClient(LinkClient client, string embyPath)
        {
            // VicetkImagePolicy 只持有 IJsonSerializerCompat（可注入 stub 供单测）；
            // 生产路径由调用方（MediaInfoApplier）直接传 Emby 的 IJsonSerializer 给 LinkClient。
            var embySerializer = _serializer as MediaBrowser.Model.Serialization.IJsonSerializer;
            if (embySerializer == null)
            {
                return null;
            }

            try
            {
                var task = client.GetImagePolicyTaskAsync(embyPath, embySerializer);
                return task.GetAwaiter().GetResult();
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>内置默认策略（规格 §7：Primary=1 / Backdrop=3 / Logo=1 / Thumb=1）。</summary>
        /// <returns>策略。</returns>
        public static ImagePolicyDto BuildDefaultPolicy()
        {
            var policy = new ImagePolicyDto();
            policy.SupportedTypes.Add("Primary");
            policy.SupportedTypes.Add("Backdrop");
            policy.SupportedTypes.Add("Logo");
            policy.SupportedTypes.Add("Thumb");
            policy.Rules.Add(new ImageRuleDto { Type = "Primary", Limit = 1, MinWidth = 0 });
            policy.Rules.Add(new ImageRuleDto { Type = "Backdrop", Limit = 3, MinWidth = 0 });
            policy.Rules.Add(new ImageRuleDto { Type = "Logo", Limit = 1, MinWidth = 0 });
            policy.Rules.Add(new ImageRuleDto { Type = "Thumb", Limit = 1, MinWidth = 0 });
            return policy;
        }

        /// <summary>
        /// 选图打分委托给 <see cref="ImageCore.Apply"/>（纯逻辑在 ImageCore，可单测）。
        /// </summary>
        /// <param name="candidates">候选。</param>
        /// <param name="rule">规则。</param>
        /// <returns>按分排序后的候选（≤ rule.Limit 条）。</returns>
        public static List<ImageCandidateDto> Apply(List<ImageCandidateDto> candidates, ImageRuleDto rule)
        {
            if (rule == null)
            {
                return new List<ImageCandidateDto>();
            }

            return ImageCore.Apply(candidates, rule.Limit, rule.MinWidth);
        }

        /// <summary>
        /// 裁剪：现有同类型图片超过 rule.Limit 时，**index 大的先删**（规格 §5 坑 1：
        /// SetImage 在 index 有空洞时会异常/丢图，裁剪必须发生在写之前）。
        /// 每次 DeleteImage 前调 <see cref="SuppressForWrite"/>（自激防御）。
        /// </summary>
        /// <param name="item">条目。</param>
        /// <param name="type">图片类型。</param>
        /// <param name="limit">上限。</param>
        /// <returns>删除的张数。</returns>
        public int PruneImages(BaseItem item, ImageType type, int limit)
        {
            var removed = 0;
            if (item == null || limit <= 0)
            {
                return 0;
            }

            // 收集同类型现有图（index 升序）
            var existing = new List<ItemImageInfo>();
            for (var i = 0; i < 50; i++)
            {
                // 上限 50 防御异常数据；正常不会超过
                var image = item.GetImageInfo(type, i);
                if (image == null)
                {
                    break;
                }

                existing.Add(image);
            }

            if (existing.Count <= limit)
            {
                return 0;
            }

            // index 大的先删（保留前 limit 张）
            for (var i = existing.Count - 1; i >= limit; i--)
            {
                var image = existing[i];
                if (image == null)
                {
                    continue;
                }

                SuppressForWrite(item);
                item.RemoveImage(image);
                removed++;
            }

            return removed;
        }

        /// <summary>
        /// 占位写入（规格 §5 **逐字形态**，注释保留防误修）。
        /// </summary>
        /// <param name="item">条目。</param>
        /// <param name="type">图片类型。</param>
        /// <param name="index">index（Backdrop 系列）。</param>
        /// <param name="originalUrl">原始图源 URL。</param>
        /// <param name="vicetkBase">VICETK 基址（占位 URL 指向代理）。</param>
        /// <param name="replaceExisting">是否覆盖已有。</param>
        /// <returns>写入成功 true。</returns>
        public bool SaveImageStub(BaseItem item, ImageType type, int index, string originalUrl, string vicetkBase, bool replaceExisting)
        {
            if (item == null || string.IsNullOrEmpty(originalUrl))
            {
                return false;
            }

            // U-8：已存在且不允许覆盖 → 返回 false（不覆盖）
            if (!replaceExisting && item.HasImage(type, index))
            {
                return false;
            }

            // 占位 URL 指向 VICETK 代理而非直连 TMDB：宿主机常连不上 TMDB；代理带磁盘缓存（规格 §5）
            var placeholder = BuildPlaceholderUrl(vicetkBase, originalUrl);

            // 每次写前 Suppress（SetImage 会触发 ImageUpdate，不抑制会自激；规格 §5）
            SuppressForWrite(item);

            item.SetImage(new ItemImageInfo
            {
                Path = placeholder,
                Type = type,
                DateModified = DateTimeOffset.UtcNow
            }, index);

            item.UpdateToRepository(ItemUpdateType.ImageUpdate);
            return true;
        }

        /// <summary>
        /// 占位 URL 构造（U-9）：委托 <see cref="ImageCore.BuildPlaceholderUrl"/>（纯逻辑）。
        /// </summary>
        /// <param name="vicetkBase">VICETK 基址。</param>
        /// <param name="originalUrl">原始 URL。</param>
        /// <returns>占位 URL。</returns>
        public static string BuildPlaceholderUrl(string vicetkBase, string originalUrl)
        {
            return ImageCore.BuildPlaceholderUrl(vicetkBase, originalUrl);
        }

        /// <summary>占位 URL 解码（U-9 往返验证用）：委托 ImageCore。</summary>
        /// <param name="placeholder">占位 URL。</param>
        /// <returns>原始 URL。</returns>
        public static string DecodePlaceholderUrl(string placeholder)
        {
            return ImageCore.DecodePlaceholderUrl(placeholder);
        }

        /// <summary>
        /// downloadLimit 判定（U-10/U-11 三态）：委托 <see cref="ImageCore.ComputeDownloadLimit"/>。
        /// </summary>
        /// <param name="mode">配置三态。</param>
        /// <param name="downloadInAdvance">库设置（respect 时读取）。</param>
        /// <param name="candidateCount">候选数。</param>
        /// <param name="ruleLimit">规则上限。</param>
        /// <returns>真下载的张数上限（0 = 全占位）。</returns>
        public static int ComputeDownloadLimit(string mode, bool downloadInAdvance, int candidateCount, int ruleLimit)
        {
            return ImageCore.ComputeDownloadLimit(mode, downloadInAdvance, candidateCount, ruleLimit);
        }

        /// <summary>
        /// 真下载写入（T04）：字节落盘到条目（借 SetImage 的本地文件路径形态——
        /// 交给 Emby 的图片管道管理实际文件；这里只负责把字节交给 Emby 的临时图片流）。
        /// **写前 Suppress**（同 stub）。
        /// </summary>
        /// <param name="item">条目。</param>
        /// <param name="type">图片类型。</param>
        /// <param name="index">index。</param>
        /// <param name="bytes">图片字节。</param>
        public static void SaveImageFromBytes(BaseItem item, ImageType type, int index, byte[] bytes)
        {
            if (item == null || bytes == null || bytes.Length == 0)
            {
                return;
            }

            SuppressInternal(item.InternalId);

            // Emby 的图片落盘需要真实文件路径——写临时文件再 SetImage（IsLocalFile=true）。
            // 临时目录用 Emby 的标准图片缓存位（ApplicationPaths 不可从静态类拿，走 item 自身路径域）。
            var tempPath = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "vicetk-img-" + Guid.NewGuid().ToString("N") + SniffExtension(bytes));
            System.IO.File.WriteAllBytes(tempPath, bytes);

            try
            {
                item.SetImage(new ItemImageInfo
                {
                    Path = tempPath,
                    Type = type,
                    DateModified = DateTimeOffset.UtcNow
                }, index);
                item.UpdateToRepository(ItemUpdateType.ImageUpdate);
            }
            catch
            {
                try
                {
                    System.IO.File.Delete(tempPath);
                }
                catch
                {
                    // 清理失败无所谓
                }

                throw;
            }
        }

        /// <summary>按魔数给临时文件扩展名：委托 <see cref="ImageCore.SniffExtension"/>。</summary>
        /// <param name="bytes">字节。</param>
        /// <returns>扩展名（含点）。</returns>
        private static string SniffExtension(byte[] bytes)
        {
            return ImageCore.SniffExtension(bytes);
        }

        /// <summary>写前抑制（实例路径）。</summary>
        /// <param name="item">条目。</param>
        private static void SuppressForWrite(BaseItem item)
        {
            if (item != null && item.InternalId > 0)
            {
                MediaInfoRefreshGuard.Instance.Suppress(item.InternalId);
            }
        }

        /// <summary>写前抑制（静态路径）。</summary>
        /// <param name="itemId">内部 id。</param>
        private static void SuppressInternal(long itemId)
        {
            if (itemId > 0)
            {
                MediaInfoRefreshGuard.Instance.Suppress(itemId);
            }
        }

        /// <summary>格式化数字（日志用）。</summary>
        /// <param name="value">数字。</param>
        /// <returns>字符串。</returns>
        private static string N(int value)
        {
            return value.ToString(CultureInfo.InvariantCulture);
        }
    }
}
