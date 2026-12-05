using System;
using System.Globalization;
using System.Threading;
using Emby.Plugin.Link.ChineseSearch;
using Emby.Plugin.Link.Search;
using HarmonyLib;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Logging;

namespace Emby.Plugin.Link.Patching
{
    /// <summary>
    /// 中文搜索 11 点共用 prefix。**静态、无实例状态**：所有状态走 query 对象或 AsyncLocal。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 11 个目标重载返回形态各异（BaseItem[] / QueryResult&lt;BaseItem&gt; / Guid[] / long[]），
    /// 但我们**只改写入参、不碰返回值**（没有 postfix），所以一个 prefix 方法通吃 11 点。
    /// </para>
    /// <para>
    /// <b>幂等判据</b>（第一行，性能关键路径）：
    /// <c>SearchTerm == null &amp;&amp; ItemIds.Length &gt; 0</c> = 已改写过的二次进入，直通。
    /// 这同时挡住内部干净查询（GetNextUpEpisodes / ResolveIntro 都是 SearchTerm==null + ItemIds 空，
    /// 由第二行 <c>IsNullOrEmpty(SearchTerm)</c> 直通）。
    /// </para>
    /// <para>
    /// <b>fail-open</b>：任何异常都吞掉直通——搜索是热路径，补丁异常不能污染 Emby 的搜索请求；
    /// 原生 FTS 永远是兜底。
    /// </para>
    /// <para>
    /// <b>命中 0 条</b>：原样返回。**绝不写空 ItemIds**——空数组 + IdsOrder 会生成 <c>VALUES ()</c>
    /// 触发 SQLite 语法错误（P1b 真机实证 500）；写空数组不设 IdsOrder 则变成「列全库」（TRC=2451 实证）。
    /// </para>
    /// </remarks>
    public static class SearchTermInterceptor
    {
        /// <summary>AsyncLocal 深度守卫上限。P1b 实测真实深度 1；8 是纯防御值。</summary>
        private const int MaxDepth = 8;

        /// <summary>搜索词最小长度。1 个字也允许（球 → 流浪地球，P1 用例 5）。</summary>
        private const int MinTermLength = 1;

        private static readonly AsyncLocal<int> Depth = new AsyncLocal<int>();

        private static ILogger _logger;

        /// <summary>连续失败计数（Debug 日志升级 Warn 的阈值控制）。</summary>
        private static int _consecutiveErrors;

        /// <summary>
        /// 注入依赖（<see cref="ChineseSearchService"/> 装好后调用一次）。
        /// null = 功能未就绪，prefix 全部直通。
        /// </summary>
        /// <param name="service">索引服务；null 表示禁用。</param>
        /// <param name="maxResults">单次注入的 Id 数上限（配置 ChineseSearchMaxResults）。</param>
        /// <param name="logger">插件日志。</param>
        public static void Configure(ChineseSearchService service, int maxResults, ILogger logger)
        {
            Service = service;
            MaxResults = maxResults <= 0 ? 200 : maxResults;
            _logger = logger;
        }

        /// <summary>索引服务；null 时 prefix 直通。</summary>
        internal static ChineseSearchService Service { get; private set; }

        /// <summary>单次注入的 Id 数上限。</summary>
        internal static int MaxResults { get; private set; }

        /// <summary>
        /// 统一 prefix。**只改写入参**：换 ItemIds/OuterItemIds/SearchTerm/OrderBy，
        /// 不碰 Limit/StartIndex/EnableTotalRecordCount，不碰返回值。
        /// </summary>
        /// <param name="__0">目标方法第 1 个实参（InternalItemsQuery）。</param>
        [HarmonyPrefix]
        public static void Prefix(InternalItemsQuery __0)
        {
            // 深度守卫：只允许最外层改写（P1b 证实 4.10.2 上实际深度恒 1，保留防未来重载内部实现变化）
            var depth = Depth.Value;
            if (depth < 0 || depth > MaxDepth)
            {
                // 异常路径导致深度泄漏时兜底归零
                depth = 0;
            }

            Depth.Value = depth + 1;
            try
            {
                Rewrite(__0);
            }
            catch (Exception ex)
            {
                // fail-open：任何异常都放行到原生搜索
                var errors = Interlocked.Increment(ref _consecutiveErrors);
                if (errors == 10)
                {
                    Warn(_logger, "Search: 检索连续失败 {0} 次（降级为原生搜索）: {1}", errors, ex.Message);
                    Interlocked.Exchange(ref _consecutiveErrors, 0);
                }
                else
                {
                    Debug(_logger, "Search: 检索失败（fail-open）: {0}", ex.Message);
                }
            }
            finally
            {
                Depth.Value = depth;
            }
        }

        /// <summary>核心改写逻辑。所有提前 return 都是「原样放行」。</summary>
        /// <param name="query">Emby 查询对象。</param>
        private static void Rewrite(InternalItemsQuery query)
        {
            if (query == null)
            {
                return;
            }

            var service = Service;
            if (service == null || !service.Ready)
            {
                return;
            }

            // ---- 幂等判据（方案规格首行）----
            // 已改写过的二次进入：SearchTerm 被我们置 null + ItemIds 非空
            if (query.SearchTerm == null && query.ItemIds.Length > 0)
            {
                return;
            }

            // 干净查询（无 SearchTerm）：浏览路径（GetNextUpEpisodes/ResolveIntro/CollectDocs 全在这）
            if (string.IsNullOrEmpty(query.SearchTerm))
            {
                return;
            }

            var term = query.SearchTerm;
            if (term.Length < MinTermLength)
            {
                return;
            }

            var hits = service.Search(term, ResolveLimit(query));
            if (hits == null || hits.Count == 0)
            {
                // 命中 0：原样返回。不写 ItemIds（写空=列全库）、不动 OrderBy，
                // 让原生 FTS 兜底（哪怕返回空集也是正确语义）。
                return;
            }

            var ids = new long[hits.Count];
            for (var i = 0; i < hits.Count; i++)
            {
                ids[i] = hits[i].Id;
            }

            // 主规格（2026-12-06 裁定）：双数组同内容。
            // OuterItemIds 全代码只有 3 处引用（CTE/排序映射/WHERE），与 ItemIds 同序时
            // WHERE 变成两条相同 IN（冗余但零行为差异），且不赌「回退分支在未来版本存在」。
            query.ItemIds = ids;
            query.OuterItemIds = ids;
            query.SearchTerm = null;

            // IdsOrder 只在 ItemIds 非空时设置（此处必然非空）。
            // SQL 层 ORDER BY：分页全局正确（P1b 真机实证），TRC 由 count(*) OVER() 自动算对。
            query.OrderBy = new (string, SortOrder)[]
            {
                ("IdsOrder", SortOrder.Ascending)
            };

            Debug(
                _logger,
                "Search: 改写 term={0} ids={1} topScore={2}",
                term,
                ids.Length,
                hits.Count > 0 ? hits[0].Score.ToString(GlobalizationCulture) : "-");
        }

        /// <summary>
        /// 计算本次注入的 Id 数上限：Limit + StartIndex + 余量，封顶 MaxResults。
        /// 不带 Limit 的内部调用按默认 20，防止全库注入。
        /// </summary>
        /// <param name="query">Emby 查询对象。</param>
        /// <returns>搜索请求数。</returns>
        private static int ResolveLimit(InternalItemsQuery query)
        {
            var limit = query.Limit ?? 20;
            var start = query.StartIndex ?? 0;
            var want = limit + start + 20; // +20 余量吸收类型过滤损耗
            if (want < 20)
            {
                want = 20;
            }

            return want > MaxResults ? MaxResults : want;
        }

        private static readonly CultureInfo GlobalizationCulture = CultureInfo.InvariantCulture;

        private static void Debug(ILogger logger, string format, params object[] args)
        {
            try
            {
                logger?.Debug(format, args);
            }
            catch (Exception)
            {
                // 日志不能抛
            }
        }

        private static void Warn(ILogger logger, string format, params object[] args)
        {
            try
            {
                logger?.Warn(format, args);
            }
            catch (Exception)
            {
                // 日志不能抛
            }
        }
    }
}
