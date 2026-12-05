using System;
using HarmonyLib;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Logging;
using Emby.Plugin.Link.Media;

namespace Emby.Plugin.Link.Patching
{
    /// <summary>
    /// 一次「刷新元数据」请求的意图快照。由前缀补丁填充，供回填服务（T02+）决定要不要替换旧轨道/图片。
    /// </summary>
    public sealed class RefreshContext
    {
        /// <summary>Emby 内部 id（<c>BaseItem.InternalId</c>）；解析失败时为 0。</summary>
        public long ItemId { get; set; }

        /// <summary>请求里原始的条目 id 字符串（Emby 对外是 GUID N 格式，也可能直接是内部数字 id）。</summary>
        public string ItemIdHex { get; set; }

        /// <summary>分类结果：replace_images / metadata / missing_metadata / default。</summary>
        public string Action { get; set; }

        /// <summary>是否命中「自触发刷新」抑制窗口（命中即消费，一次有效）。</summary>
        public bool Suppressed { get; set; }

        /// <summary>发起刷新的 HTTP User-Agent（用于识别调用方：Emby Web / VICETK / 其他）。</summary>
        public string UserAgent { get; set; }

        /// <summary>是否递归刷新（子级）。</summary>
        public bool Recursive { get; set; }

        /// <summary>归一化后的元数据刷新模式（1=ValidationOnly / 2=Default / 3=FullRefresh）。</summary>
        public int MetadataRefreshMode { get; set; }

        /// <summary>归一化后的图片刷新模式（1=ValidationOnly / 2=Default / 3=FullRefresh）。</summary>
        public int ImageRefreshMode { get; set; }

        /// <summary>是否「替换所有元数据」。</summary>
        public bool ReplaceAllMetadata { get; set; }

        /// <summary>是否「替换所有图片」。</summary>
        public bool ReplaceAllImages { get; set; }

        /// <summary>捕获时间（UTC）。</summary>
        public DateTime CapturedAtUtc { get; set; }
    }

    /// <summary>
    /// 刷新意图拦截器：patch <c>Emby.Api.ItemRefreshService.Post(RefreshItem)</c>。
    ///
    /// **只补 Post，不补 QueueRefresh**：<c>Post</c> 内部会调 <c>QueueRefresh</c>，
    /// 两个都补会让一次用户刷新被记录两遍。
    ///
    /// **硬约束：前缀只读不写。** 绝不把 <c>MetadataRefreshMode</c> 改成 <c>ValidationOnly</c>：
    /// 用户要保留「个别影片在 Emby 内手动识别、编辑图片」的能力，压掉模式等于废掉手动识别。
    /// </summary>
    [HarmonyPatch(typeof(Emby.Api.ItemRefreshService), "Post")]
    public static class RefreshItemInterceptor
    {
        /// <summary>
        /// 捕获到一次刷新意图时触发。T02 的回填服务挂这里；没人订阅也不影响。
        /// 订阅方必须自己保证快速返回（前缀跑在 Emby 请求线程上）。
        /// </summary>
        public static event Action<RefreshContext> Captured;

        private static ILogger _logger;

        /// <summary>注入日志器（<see cref="HarmonyBootstrap"/> 安装前调用；未注入时静默）。</summary>
        /// <param name="logger">插件日志。</param>
        public static void SetLogger(ILogger logger)
        {
            _logger = logger;
        }

        /// <summary>
        /// 前缀：读取刷新意图 → 消费抑制窗口 → 打日志 → 抛 <see cref="Captured"/>。
        /// 恒返回 true（不改变原方法行为），且**内部绝不抛异常**。
        /// </summary>
        /// <param name="__instance">目标实例（<c>ItemRefreshService</c>，继承 <c>BaseApiService</c>）。</param>
        /// <param name="__0">目标方法第 1 个实参（<c>RefreshItem</c>）。</param>
        /// <param name="__state">传给后缀的状态令牌（本类后缀只做占位，避免 Harmony 对孤立的 __state 报警）。</param>
        /// <returns>恒为 true。</returns>
        [HarmonyPrefix]
        public static bool Prefix(
            Emby.Api.ItemRefreshService __instance,
            Emby.Api.RefreshItem __0,
            out RefreshContext __state)
        {
            __state = null;
            try
            {
                if (__0 == null)
                {
                    return true;
                }

                var metaMode = NormalizeRefreshMode(__0.MetadataRefreshMode);
                var imageMode = NormalizeRefreshMode(__0.ImageRefreshMode);

                var context = new RefreshContext
                {
                    ItemIdHex = __0.Id,
                    Recursive = __0.Recursive,
                    MetadataRefreshMode = metaMode,
                    ImageRefreshMode = imageMode,
                    ReplaceAllMetadata = __0.ReplaceAllMetadata,
                    ReplaceAllImages = __0.ReplaceAllImages,
                    Action = RefreshActionClassifier.Classify(
                        metaMode,
                        imageMode,
                        __0.ReplaceAllMetadata,
                        __0.ReplaceAllImages),
                    UserAgent = ReadUserAgent(__instance),
                    CapturedAtUtc = DateTime.UtcNow
                };

                context.ItemId = ResolveInternalId(__instance, __0.Id);

                // 抑制窗口：命中即消费（一次有效）。用于区分「VICETK/插件自己触发的刷新」与「用户在 Emby 点刷新」。
                context.Suppressed = context.ItemId != 0
                    && MediaInfoRefreshGuard.Instance.TryConsumeRefreshSuppression(context.ItemId);

                Info(
                    _logger,
                    "RefreshContext: itemId={0}, action={1}, suppressed={2}, ua={3}",
                    context.ItemId,
                    context.Action,
                    context.Suppressed,
                    string.IsNullOrEmpty(context.UserAgent) ? "<none>" : context.UserAgent);

                __state = context;
                RaiseCaptured(context);
            }
            catch (Exception ex)
            {
                // 补丁里的异常会污染 Emby 的刷新请求，一律吞掉
                Error(_logger, "RefreshContext: 前缀异常（已忽略）: {0}", ex);
            }

            return true;
        }

        /// <summary>
        /// 后缀：仅声明与 <see cref="Prefix"/> 同类型的 <c>__state</c>，让 Harmony 正常配对状态令牌。
        /// 不做任何业务逻辑。
        /// </summary>
        /// <param name="__state">前缀写入的上下文。</param>
        [HarmonyPostfix]
        public static void Postfix(RefreshContext __state)
        {
            // 有意留空：T01 只捕获，不做改写。
        }

        /// <summary>
        /// 归一化刷新模式：**按运行时枚举名映射**，避免 4.8 / 4.10 枚举数值漂移
        /// （两版实测都是 1/2/3，这里仍按名字映射，多一层保险）。
        /// </summary>
        /// <param name="mode">运行时枚举值。</param>
        /// <returns>1=ValidationOnly / 2=Default / 3=FullRefresh。</returns>
        private static int NormalizeRefreshMode(MetadataRefreshMode mode)
        {
            switch (Convert.ToString(mode))
            {
                case "ValidationOnly":
                    return RefreshActionClassifier.ModeValidationOnly;
                case "FullRefresh":
                    return RefreshActionClassifier.ModeFullRefresh;
                case "Default":
                    return RefreshActionClassifier.ModeDefault;
                default:
                    return RefreshActionClassifier.ModeDefault;
            }
        }

        /// <summary>
        /// 请求里的条目 id → Emby 内部 id。
        /// Emby 的 <c>/Items/{Id}/Refresh</c> 两种形态都收：GUID N 格式（Web UI 用）或纯数字内部 id。
        /// 所以先按 GUID 解析，失败再按 long 解析；**不能用 <c>Convert.ToInt64(hex, 16)</c> 硬转**。
        /// </summary>
        /// <param name="service">目标实例（取 <c>LibraryManager</c>）。</param>
        /// <param name="rawId">请求里的 id 字符串。</param>
        /// <returns>内部 id；解析失败返回 0。</returns>
        private static long ResolveInternalId(Emby.Api.ItemRefreshService service, string rawId)
        {
            if (string.IsNullOrEmpty(rawId))
            {
                return 0;
            }

            Guid guid;
            if (Guid.TryParse(rawId, out guid))
            {
                var libraryManager = service == null ? null : service.LibraryManager;
                if (libraryManager == null)
                {
                    return 0;
                }

                var item = libraryManager.GetItemById(guid);
                return item == null ? 0 : item.InternalId;
            }

            long internalId;
            if (long.TryParse(rawId, out internalId))
            {
                return internalId;
            }

            return 0;
        }

        private static string ReadUserAgent(Emby.Api.ItemRefreshService service)
        {
            try
            {
                var request = service == null ? null : service.Request;
                return request == null ? null : request.UserAgent;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static void RaiseCaptured(RefreshContext context)
        {
            var handler = Captured;
            if (handler == null)
            {
                return;
            }

            try
            {
                handler(context);
            }
            catch (Exception ex)
            {
                // 订阅方异常不能回溯到 Emby 的刷新调用
                Error(_logger, "RefreshContext: Captured 订阅方异常（已忽略）: {0}", ex.Message);
            }
        }

        private static void Info(ILogger logger, string format, params object[] args)
        {
            try
            {
                logger?.Info(format, args);
            }
            catch (Exception)
            {
            }
        }

        private static void Error(ILogger logger, string format, params object[] args)
        {
            try
            {
                logger?.Error(format, args);
            }
            catch (Exception)
            {
            }
        }
    }
}
