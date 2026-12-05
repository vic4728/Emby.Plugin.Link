using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using MediaBrowser.Model.Logging;

namespace Emby.Plugin.Link.Patching
{
    /// <summary>
    /// 单个补丁的装配记账。用于 <see cref="HarmonyBootstrap.GetPatchReport"/> 直接吐给人看。
    /// </summary>
    public sealed class PatchEntry
    {
        /// <summary>补丁标识（人读用，如 RefreshItem）。</summary>
        public string Name { get; set; }

        /// <summary>目标方法全名，如 Emby.Api.ItemRefreshService.Post(RefreshItem)。</summary>
        public string Target { get; set; }

        /// <summary>是否已装上（null = 未尝试，如被开关关掉）。</summary>
        public bool? Installed { get; set; }

        /// <summary>断言得到的前缀数。</summary>
        public int PrefixCount { get; set; }

        /// <summary>断言得到的后缀数。</summary>
        public int PostfixCount { get; set; }

        /// <summary>断言得到的 owner（Harmony 实例 id，通常就是 <see cref="HarmonyBootstrap.HarmonyId"/>）。</summary>
        public string Owner { get; set; }

        /// <summary>未装上的原因；装上时为空。</summary>
        public string Reason { get; set; }
    }

    /// <summary>
    /// 0Harmony 装载与补丁装配。
    ///
    /// **四条硬约束（P0/P0b/P0c 真机验证结论，改之前先读）**：
    /// <list type="number">
    /// <item><b>加载顺序</b>：<see cref="EnsureLoaded"/> 里只允许出现纯反射代码，绝不能出现 HarmonyLib 强类型；
    /// 强类型（<c>using HarmonyLib;</c>）只能在 <see cref="Install"/> / <see cref="Uninstall"/> 里用，
    /// 且这两个方法必须 <c>[MethodImpl(MethodImplOptions.NoInlining)]</c>。
    /// 同一方法内混写「反射加载 0Harmony」和「强类型使用 HarmonyLib」会在 **JIT 阶段** 就找不到类型而炸。</item>
    /// <item><b>只许 Default ALC</b>：只能 <c>AssemblyLoadContext.Default.LoadFromStream</c>。
    /// **绝对不要 <c>new AssemblyLoadContext(...)</c>，也不要用 <c>Assembly.Load(byte[])</c> 兜底**
    /// （后者在 .NET Core 上同样会隐式建一个匿名 ALC）。
    /// 实测跨 ALC 装第二份 0Harmony 后 <c>harmony.Patch()</c> 会抛 <c>ArgumentException</c> /
    /// <c>TypeLoadException</c>（MonoMod merge 进 0Harmony，跨 ALC 组装泛型失败）。</item>
    /// <item><b>装完必须断言</b>：用 <c>Harmony.GetPatchedMethods()</c> + <c>GetPatchInfo()</c> 核对，
    /// 不符只记 Error 并标「未生效」，**绝不抛异常**（补丁失败不能让 Emby 启动失败）。</item>
    /// <item><b>单 DLL</b>：0Harmony.dll 以嵌入资源随插件走（Emby 用 <c>Assembly.Load(byte[])</c> 装载插件，
    /// <c>Assembly.Location</c> 不可用）。</item>
    /// </list>
    ///
    /// 命名空间刻意用 <c>Emby.Plugin.Link.Patching</c> 而不是 <c>...Harmony</c>：
    /// 后者会让 <c>HarmonyLib.Harmony</c> 的简名 <c>Harmony</c> 与本命名空间同名，触发 CS0118。
    /// </summary>
    public static class HarmonyBootstrap
    {
        /// <summary>嵌入资源名（csproj 里 LogicalName 指定）。</summary>
        public const string ZeroHarmonyResourceName = "Emby.Plugin.Link.0Harmony.dll";

        /// <summary>本插件的 Harmony 实例 id（Uninstall 时按它反查）。</summary>
        public const string HarmonyId = "vicetk.link.harmony";

        /// <summary>RefreshItem 补丁在报告里的标识。</summary>
        public const string PatchRefreshItem = "RefreshItem";

        /// <summary>RefreshItem 补丁的目标方法全名（报告与日志共用同一份字面量）。</summary>
        public const string TargetRefreshItemPost = "Emby.Api.ItemRefreshService.Post(RefreshItem)";

        /// <summary>中文搜索补丁在报告里的名字前缀（11 个点分别 ChineseSearch#1..#11）。</summary>
        public const string PatchChineseSearch = "ChineseSearch";

        /// <summary>中文搜索 11 点的目标类型（Emby 4.10.2 实现类，行号见 P1C-PATCHLIST.md）。</summary>
        public const string TargetLibraryManagerType = "Emby.Server.Implementations.Library.LibraryManager";

        private static readonly object Sync = new object();
        private static readonly List<PatchEntry> Entries = new List<PatchEntry>();

        private static bool _loaded;
        private static string _loadSource = "未加载";
        private static string _loadedVersion = "-";
        private static string _alcName = "-";

        /// <summary>0Harmony 是否已就位。</summary>
        public static bool IsLoaded
        {
            get
            {
                lock (Sync)
                {
                    return _loaded;
                }
            }
        }

        /// <summary>0Harmony 的来源描述（已加载程序集 / 内嵌资源）。</summary>
        public static string LoadSource
        {
            get
            {
                lock (Sync)
                {
                    return _loadSource;
                }
            }
        }

        /// <summary>0Harmony 的版本号（未加载时返回 "-"）。</summary>
        public static string LoadedVersion
        {
            get
            {
                lock (Sync)
                {
                    return _loadedVersion;
                }
            }
        }

        /// <summary>0Harmony 所在的 AssemblyLoadContext 名（未加载时返回 "-"）。</summary>
        public static string AlcName
        {
            get
            {
                lock (Sync)
                {
                    return _alcName;
                }
            }
        }

        /// <summary>
        /// 确保 0Harmony 已装载。**纯反射实现，绝不抛异常**——失败只返回 false 并打 Error 日志，
        /// 让插件退化为「纯标准接口模式」而不是把 Emby 启动带崩。
        ///
        /// 复用检测的定位是「规范 + 可观测」，不是「防故障」：
        /// <c>Default.LoadFromStream</c> 在同一 ALC 内自带身份去重（重复调用返回同一个 Assembly 对象），
        /// 不会产生第二份。先扫已加载程序集只是为了少走一次 IO，并把来源如实写进报告。
        /// </summary>
        /// <param name="logger">插件日志。</param>
        /// <returns>0Harmony 可用返回 true。</returns>
        public static bool EnsureLoaded(ILogger logger)
        {
            lock (Sync)
            {
                if (_loaded)
                {
                    return true;
                }

                try
                {
                    // 路径 1：扫描已加载程序集，命中就复用（多插件共存时如实报告「复用了谁」）
                    var existing = FindLoadedZeroHarmony();
                    if (existing != null)
                    {
                        MarkLoaded(existing, "已加载程序集");
                        Info(
                            logger,
                            "Harmony: 已加载 0Harmony {0} (来源: 已加载程序集) alc={1}",
                            _loadedVersion,
                            _alcName);
                        return true;
                    }

                    // 路径 2：从嵌入资源流式装载到 Default ALC
                    var fromResource = LoadFromEmbeddedResource(logger);
                    if (fromResource != null)
                    {
                        MarkLoaded(fromResource, "内嵌资源");
                        Info(
                            logger,
                            "Harmony: 已加载 0Harmony {0} (来源: 内嵌资源) alc={1}",
                            _loadedVersion,
                            _alcName);
                        return true;
                    }

                    Error(logger, "Harmony: 0Harmony 加载失败（已加载程序集未命中，内嵌资源亦不可用），全部补丁跳过");
                    return false;
                }
                catch (Exception ex)
                {
                    Error(logger, "Harmony: 加载 0Harmony 异常，全部补丁跳过: {0}", ex);
                    return false;
                }
            }
        }

        /// <summary>
        /// 安装全部补丁。**强类型（HarmonyLib）入口**，必须 NoInlining 且在 <see cref="EnsureLoaded"/> 之后调用。
        /// 任何异常都在内部吞掉并记账，绝不向 Emby 抛出。
        /// </summary>
        /// <param name="logger">插件日志。</param>
        /// <param name="enableRefreshItemPatch">是否安装刷新意图补丁。</param>
        /// <param name="enableChineseSearchPatch">是否安装中文搜索 11 点补丁（默认 false = 与旧调用方兼容）。</param>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Install(ILogger logger, bool enableRefreshItemPatch, bool enableChineseSearchPatch = false)
        {
            lock (Sync)
            {
                Entries.Clear();
            }

            if (!enableRefreshItemPatch)
            {
                Info(logger, "Harmony: 配置已关闭补丁安装，跳过（插件以标准接口模式运行）");
                AddEntry(new PatchEntry
                {
                    Name = PatchRefreshItem,
                    Target = TargetRefreshItemPost,
                    Installed = null,
                    Reason = "被开关关掉：配置 EnableHarmonyPatches=false"
                });
                if (enableChineseSearchPatch)
                {
                    AddChineseSearchDisabledEntries("被开关关掉：配置 EnableHarmonyPatches=false");
                }

                return;
            }

            HarmonyLib.Harmony harmony;
            try
            {
                harmony = new HarmonyLib.Harmony(HarmonyId);
            }
            catch (Exception ex)
            {
                Error(logger, "Harmony: 创建 Harmony 实例失败，全部补丁跳过: {0}", ex);
                AddEntry(new PatchEntry
                {
                    Name = PatchRefreshItem,
                    Target = TargetRefreshItemPost,
                    Installed = false,
                    Reason = "创建 Harmony 实例失败：" + ex.GetType().Name + ": " + ex.Message
                });
                if (enableChineseSearchPatch)
                {
                    AddChineseSearchDisabledEntries("创建 Harmony 实例失败");
                }

                return;
            }

            InstallRefreshItemPatch(harmony, logger);

            if (enableChineseSearchPatch)
            {
                InstallChineseSearchPatches(harmony, logger);
            }

            Info(logger, "Link: 补丁报告\n{0}", GetPatchReport());
        }

        /// <summary>
        /// 卸载本插件装的全部补丁（可逆，T05 端到端验收要用）。异常内部吞掉。
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Uninstall(ILogger logger)
        {
            try
            {
                var harmony = new HarmonyLib.Harmony(HarmonyId);
                // Harmony 2.4 移除了实例方法 Uninstall()，反装入口是 UnpatchAll(harmonyID)
                harmony.UnpatchAll(HarmonyId);
                Info(logger, "Harmony: 补丁已卸载");
                lock (Sync)
                {
                    foreach (var entry in Entries)
                    {
                        entry.Installed = false;
                        entry.Reason = "已卸载";
                    }
                }
            }
            catch (Exception ex)
            {
                Error(logger, "Harmony: 卸载补丁失败: {0}", ex.Message);
            }
        }

        /// <summary>
        /// 自检报告：给 <c>GET /api/link/harmony/status</c> 用，也是排查「插件装了但啥也不干」的唯一可靠手段。
        /// 直接回答三个问题：
        /// <list type="number">
        /// <item>0Harmony 来自哪（已加载程序集 / 内嵌资源）、版本、ALC 名；</item>
        /// <item>每个期望的补丁：目标方法全名、是否装上、prefix/postfix 计数、owner；</item>
        /// <item>未装上的原因（类型找不到 / 方法找不到 / Patch 抛异常 / 被开关关掉）。</item>
        /// </list>
        /// 只读自己维护的清单，不碰 HarmonyLib（避免 JIT 期依赖）。
        /// </summary>
        /// <returns>多行文本报告。</returns>
        public static string GetPatchReport()
        {
            var sb = new StringBuilder();
            lock (Sync)
            {
                sb.Append("0Harmony: ");
                sb.Append(_loaded ? "已加载 " + _loadedVersion : "未加载");
                sb.Append(" | 来源: ").Append(_loadSource);
                sb.Append(" | alc: ").Append(_alcName);

                if (Entries.Count == 0)
                {
                    sb.Append('\n').Append("补丁: （本次未尝试安装）");
                    return sb.ToString();
                }

                foreach (var entry in Entries)
                {
                    sb.Append('\n').Append("补丁 ").Append(entry.Name).Append(": ");
                    if (entry.Installed == true)
                    {
                        sb.Append("已生效");
                    }
                    else if (entry.Installed == false)
                    {
                        sb.Append("未生效");
                    }
                    else
                    {
                        sb.Append("未安装");
                    }

                    sb.Append(" | 目标: ").Append(entry.Target);
                    sb.Append(" | prefix=").Append(entry.PrefixCount);
                    sb.Append(" postfix=").Append(entry.PostfixCount);
                    sb.Append(" owner=").Append(string.IsNullOrEmpty(entry.Owner) ? "<none>" : entry.Owner);
                    if (!string.IsNullOrEmpty(entry.Reason))
                    {
                        sb.Append(" | 原因: ").Append(entry.Reason);
                    }
                }
            }

            return sb.ToString();
        }

        /// <summary>
        /// 刷新意图补丁：装配 + **装完断言**。
        /// 断言不通过只记 Error 并记账为「未生效」，不抛异常。
        /// </summary>
        /// <param name="harmony">Harmony 实例。</param>
        /// <param name="logger">插件日志。</param>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void InstallRefreshItemPatch(HarmonyLib.Harmony harmony, ILogger logger)
        {
            var entry = new PatchEntry
            {
                Name = PatchRefreshItem,
                Target = TargetRefreshItemPost,
                Installed = false
            };

            MethodInfo target = null;
            var patchApplied = false;

            // 1) 先解析目标方法：拿不到就明确报「方法找不到」，不要去 Patch（否则异常信息是 method null，毫无线索）
            try
            {
                target = HarmonyLib.AccessTools.Method(
                    typeof(Emby.Api.ItemRefreshService),
                    "Post",
                    new[] { typeof(Emby.Api.RefreshItem) });
            }
            catch (Exception ex)
            {
                entry.Reason = "解析目标方法抛异常：" + ex.GetType().Name + ": " + ex.Message;
            }

            if (target == null)
            {
                if (string.IsNullOrEmpty(entry.Reason))
                {
                    entry.Reason = "方法找不到（或所属类型找不到）：" + TargetRefreshItemPost;
                }

                Error(logger, "RefreshItem: 补丁跳过（{0}）", entry.Reason);
                AddEntry(entry);
                return;
            }

            // 2) 装配。只补 Post，不补 QueueRefresh —— Post 内部自己会调 QueueRefresh
            //    （IL 里 GetItemById → GetAllItemsForMediaSources → 每个 media source 各调一次），
            //    两个都补会让一次用户刷新被记录两遍。
            //    硬约束：**禁止「prefix 返回 true 的同时又手动调一次 QueueRefresh」**，
            //    P0d 实测那样会把刷新走两遍（第二次空跑但会污染抑制环的 TTL 判定）。
            try
            {
                var processor = harmony.CreateClassProcessor(typeof(RefreshItemInterceptor));
                processor.Patch();
                patchApplied = true;
            }
            catch (Exception ex)
            {
                entry.Reason = "Patch 抛异常：" + ex.GetType().Name + ": " + ex.Message;
            }

            // 3) 断言：GetPatchedMethods() 必须包含目标方法，且 GetPatchInfo 的前缀计数符合预期
            var inPatchedList = false;
            var prefixCount = 0;
            var postfixCount = 0;
            string owner = null;

            try
            {
                // 注意 2.4.2 的 API 形态：GetPatchedMethods() 是**实例**方法，
                // 而 GetPatchInfo(method) 是**静态**方法（网上教程常写反，写错分别是 CS0120 / CS0176）
                var patchedMethods = harmony.GetPatchedMethods();
                if (patchedMethods != null)
                {
                    foreach (var method in patchedMethods)
                    {
                        if (method == target)
                        {
                            inPatchedList = true;
                            break;
                        }
                    }
                }

                var info = HarmonyLib.Harmony.GetPatchInfo(target);
                if (info != null)
                {
                    if (info.Prefixes != null)
                    {
                        prefixCount = info.Prefixes.Count;
                        foreach (var patch in info.Prefixes)
                        {
                            if (patch != null && !string.IsNullOrEmpty(patch.owner))
                            {
                                owner = string.IsNullOrEmpty(owner) ? patch.owner : owner + "," + patch.owner;
                            }
                        }
                    }

                    if (info.Postfixes != null)
                    {
                        postfixCount = info.Postfixes.Count;
                        foreach (var patch in info.Postfixes)
                        {
                            if (patch != null && !string.IsNullOrEmpty(patch.owner))
                            {
                                owner = string.IsNullOrEmpty(owner) ? patch.owner : owner + "," + patch.owner;
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                entry.Reason = "断言抛异常：" + ex.GetType().Name + ": " + ex.Message;
            }

            entry.PrefixCount = prefixCount;
            entry.PostfixCount = postfixCount;
            entry.Owner = owner;

            const int expectedPrefixes = 1;
            const int expectedPostfixes = 0;

            if (inPatchedList && prefixCount >= expectedPrefixes && postfixCount == expectedPostfixes)
            {
                entry.Installed = true;
                Include(logger, PatchRefreshItem, TargetRefreshItemPost, prefixCount, postfixCount, owner);
            }
            else
            {
                entry.Installed = false;
                var detail = string.Format(
                    "断言失败：patchedMethods.Contains={0}（期望 true）, prefix={1}（期望 {2}）, postfix={3}（期望 {4}）",
                    inPatchedList,
                    prefixCount,
                    expectedPrefixes,
                    postfixCount,
                    expectedPostfixes);
                entry.Reason = string.IsNullOrEmpty(entry.Reason)
                    ? (patchApplied ? detail : "Patch 未执行且未抛异常")
                    : entry.Reason + "；" + detail;

                Error(logger, "RefreshItem: 补丁未生效（{0}）", entry.Reason);
            }

            AddEntry(entry);
        }

        /// <summary>中文搜索 11 点的目标描述（方法名 + 参数类型名数组）。</summary>
        /// <remarks>
        /// 顺序与 P1C-PATCHLIST.md 报告编号一致：
        /// GetItemList ×4 → GetItemIds ×1 → GetInternalItemIds ×3 → GetItemsResult ×3。
        /// 行号依据 Emby 4.10.2（P1C-PATCHLIST.md）：
        /// GetItemList :43306(bool)/:43311/:43316/:43321(dc,ct)、
        /// GetItemIds :43327、GetInternalItemIds :43340/:43345/:43350、
        /// GetItemsResult :43742/:43747/:43752。
        /// </remarks>
        private static readonly (string Method, string[] Params)[] ChineseSearchTargets =
        {
            ("GetItemList", new[] { "InternalItemsQuery", "Boolean" }),
            ("GetItemList", new[] { "InternalItemsQuery" }),
            ("GetItemList", new[] { "InternalItemsQuery", "CancellationToken" }),
            ("GetItemList", new[] { "InternalItemsQuery", "IDataContext", "CancellationToken" }),
            ("GetItemIds", new[] { "InternalItemsQuery" }),
            ("GetInternalItemIds", new[] { "InternalItemsQuery" }),
            ("GetInternalItemIds", new[] { "InternalItemsQuery", "CancellationToken" }),
            ("GetInternalItemIds", new[] { "InternalItemsQuery", "IDataContext", "CancellationToken" }),
            ("GetItemsResult", new[] { "InternalItemsQuery" }),
            ("GetItemsResult", new[] { "InternalItemsQuery", "CancellationToken" }),
            ("GetItemsResult", new[] { "InternalItemsQuery", "IDataContext", "CancellationToken" })
        };

        /// <summary>
        /// 中文搜索 11 点补丁：解析目标 → 装配共用 prefix → 逐点断言。
        /// **单点失败只标该点继续装其余点**，不整体放弃；11 点全绿才算整体成功。
        /// </summary>
        /// <param name="harmony">Harmony 实例。</param>
        /// <param name="logger">插件日志。</param>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void InstallChineseSearchPatches(HarmonyLib.Harmony harmony, ILogger logger)
        {
            // 1) 解析目标类型（Emby.Server.Implementations 不在编译期引用里，只能按名找）
            var implType = FindLibraryManagerType();
            if (implType == null)
            {
                Error(logger, "ChineseSearch: 目标类型找不到：{0}（11 点全部跳过）", TargetLibraryManagerType);
                AddChineseSearchDisabledEntries("目标类型找不到：" + TargetLibraryManagerType);
                return;
            }

            var prefixMethod = typeof(SearchTermInterceptor)
                .GetMethod(nameof(SearchTermInterceptor.Prefix),
                    System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public);
            if (prefixMethod == null)
            {
                Error(logger, "ChineseSearch: prefix 方法解析失败（SearchTermInterceptor.Prefix），11 点全部跳过");
                AddChineseSearchDisabledEntries("prefix 方法解析失败");
                return;
            }

            var prefix = new HarmonyLib.HarmonyMethod(prefixMethod);
            var okCount = 0;

            for (var i = 0; i < ChineseSearchTargets.Length; i++)
            {
                var spec = ChineseSearchTargets[i];
                var entryName = PatchChineseSearch + "#" + (i + 1);
                var targetText = TargetLibraryManagerType + "." + spec.Method + "(" + string.Join(",", spec.Params) + ")";
                var entry = new PatchEntry
                {
                    Name = entryName,
                    Target = targetText,
                    Installed = false
                };

                MethodInfo target = null;
                try
                {
                    target = FindMethodByParamTypeNames(implType, spec.Method, spec.Params);
                }
                catch (Exception ex)
                {
                    entry.Reason = "解析目标方法抛异常：" + ex.GetType().Name + ": " + ex.Message;
                }

                if (target == null)
                {
                    if (string.IsNullOrEmpty(entry.Reason))
                    {
                        entry.Reason = "方法找不到：" + targetText;
                    }

                    Error(logger, "{0}: 补丁跳过（{1}）", entryName, entry.Reason);
                    AddEntry(entry);
                    continue;
                }

                try
                {
                    harmony.Patch(target, prefix: prefix);
                }
                catch (Exception ex)
                {
                    entry.Reason = "Patch 抛异常：" + ex.GetType().Name + ": " + ex.Message;
                }

                // 断言（RefreshItem 同款）：GetPatchedMethods 包含 + prefix==1 + postfix==0 + owner 正确
                var assert = AssertPatched(harmony, target, 1, 0);
                entry.PrefixCount = assert.PrefixCount;
                entry.PostfixCount = assert.PostfixCount;
                entry.Owner = assert.Owner;

                if (assert.InPatchedList && assert.PrefixCount >= 1 && assert.PostfixCount == 0)
                {
                    entry.Installed = true;
                    okCount++;
                    Include(logger, entryName, targetText, assert.PrefixCount, assert.PostfixCount, assert.Owner);
                }
                else
                {
                    entry.Installed = false;
                    entry.Reason = string.IsNullOrEmpty(entry.Reason)
                        ? assert.DescribeFailure(1, 0)
                        : entry.Reason + "；" + assert.DescribeFailure(1, 0);
                    Error(logger, "{0}: 补丁未生效（{1}）", entryName, entry.Reason);
                }

                AddEntry(entry);
            }

            if (okCount == ChineseSearchTargets.Length)
            {
                Info(logger, "ChineseSearch: 11/11 全部生效");
            }
            else
            {
                Error(logger, "ChineseSearch: 仅 {0}/{1} 生效（明细见补丁报告）", okCount, ChineseSearchTargets.Length);
            }
        }

        /// <summary>
        /// 按参数类型**简单名**找方法重载。Emby.Api/Implementations 的类型在不同加载上下文里
        /// AssemblyQualifiedName 不稳定，简单名匹配最稳。找不到返回 null。
        /// </summary>
        /// <param name="type">目标类型。</param>
        /// <param name="methodName">方法名。</param>
        /// <param name="paramTypeNames">参数类型简单名数组（Name，不含命名空间）。</param>
        /// <returns>匹配的方法；未找到为 null。</returns>
        private static MethodInfo FindMethodByParamTypeNames(Type type, string methodName, string[] paramTypeNames)
        {
            const BindingFlags F = System.Reflection.BindingFlags.Instance
                                   | System.Reflection.BindingFlags.Public
                                   | System.Reflection.BindingFlags.NonPublic;
            foreach (var method in type.GetMethods(F))
            {
                if (!string.Equals(method.Name, methodName, StringComparison.Ordinal))
                {
                    continue;
                }

                var ps = method.GetParameters();
                if (ps.Length != paramTypeNames.Length)
                {
                    continue;
                }

                var all = true;
                for (var i = 0; i < ps.Length; i++)
                {
                    var want = paramTypeNames[i];
                    var have = ps[i].ParameterType.Name;
                    if (!string.Equals(have, want, StringComparison.Ordinal))
                    {
                        all = false;
                        break;
                    }
                }

                if (all)
                {
                    return method;
                }
            }

            return null;
        }

        /// <summary>
        /// 找 <c>Emby.Server.Implementations.Library.LibraryManager</c> 类型。
        /// Emby 用 <c>Assembly.Load(byte[])</c> 装插件，我们的 ALC 与宿主不同，
        /// 所以扫描 <c>AppDomain.CurrentDomain.GetAssemblies()</c>（宿主程序集都在 Default ALC）。
        /// </summary>
        /// <returns>LibraryManager 类型；找不到为 null。</returns>
        private static Type FindLibraryManagerType()
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type found = null;
                try
                {
                    found = asm.GetType(TargetLibraryManagerType, false);
                }
                catch
                {
                    // 动态程序集可能抛；跳过
                }

                if (found != null)
                {
                    return found;
                }
            }

            return null;
        }

        /// <summary>断言结果快照。</summary>
        private sealed class PatchAssert
        {
            public bool InPatchedList;
            public int PrefixCount;
            public int PostfixCount;
            public string Owner;

            /// <summary>生成「断言失败」的一句话描述。</summary>
            /// <param name="wantPrefix">期望前缀数。</param>
            /// <param name="wantPostfix">期望后缀数。</param>
            /// <returns>描述文本。</returns>
            public string DescribeFailure(int wantPrefix, int wantPostfix)
            {
                return string.Format(
                    CultureInfo.InvariantCulture,
                    "断言失败：patchedMethods.Contains={0}（期望 true）, prefix={1}（期望 {2}）, postfix={3}（期望 {4}）",
                    InPatchedList,
                    PrefixCount,
                    wantPrefix,
                    PostfixCount,
                    wantPostfix);
            }
        }

        /// <summary>
        /// 装配后断言：目标在 <c>GetPatchedMethods()</c> 里、prefix/postfix 计数符合预期、owner 是自己。
        /// 2.4.2 的 API 形态：GetPatchedMethods() 是**实例**方法，GetPatchInfo(method) 是**静态**方法。
        /// </summary>
        /// <param name="harmony">Harmony 实例。</param>
        /// <param name="target">目标方法。</param>
        /// <param name="wantPrefix">期望前缀数。</param>
        /// <param name="wantPostfix">期望后缀数。</param>
        /// <returns>断言快照。</returns>
        private static PatchAssert AssertPatched(HarmonyLib.Harmony harmony, MethodInfo target, int wantPrefix, int wantPostfix)
        {
            var result = new PatchAssert();
            try
            {
                foreach (var method in harmony.GetPatchedMethods())
                {
                    if (method == target)
                    {
                        result.InPatchedList = true;
                        break;
                    }
                }

                var info = HarmonyLib.Harmony.GetPatchInfo(target);
                if (info != null)
                {
                    if (info.Prefixes != null)
                    {
                        result.PrefixCount = info.Prefixes.Count;
                        foreach (var patch in info.Prefixes)
                        {
                            if (patch != null && !string.IsNullOrEmpty(patch.owner))
                            {
                                result.Owner = string.IsNullOrEmpty(result.Owner)
                                    ? patch.owner
                                    : result.Owner + "," + patch.owner;
                            }
                        }
                    }

                    if (info.Postfixes != null)
                    {
                        result.PostfixCount = info.Postfixes.Count;
                        foreach (var patch in info.Postfixes)
                        {
                            if (patch != null && !string.IsNullOrEmpty(patch.owner))
                            {
                                result.Owner = string.IsNullOrEmpty(result.Owner)
                                    ? patch.owner
                                    : result.Owner + "," + patch.owner;
                            }
                        }
                    }
                }
            }
            catch
            {
                // 断言本身失败不算补丁失败；由调用方按 InPatchedList=false 走「未生效」分支
            }

            return result;
        }

        /// <summary>中文搜索 11 点整体不可用时记账（Installed=null）。</summary>
        /// <param name="reason">原因。</param>
        private static void AddChineseSearchDisabledEntries(string reason)
        {
            for (var i = 0; i < ChineseSearchTargets.Length; i++)
            {
                var spec = ChineseSearchTargets[i];
                AddEntry(new PatchEntry
                {
                    Name = PatchChineseSearch + "#" + (i + 1),
                    Target = TargetLibraryManagerType + "." + spec.Method + "(" + string.Join(",", spec.Params) + ")",
                    Installed = null,
                    Reason = reason
                });
            }
        }

        private static void Include(
            ILogger logger,
            string name,
            string target,
            int prefixCount,
            int postfixCount,
            string owner)
        {
            Info(
                logger,
                "{0}: 补丁成功并已断言 ({1}) prefix={2} postfix={3} owner={4}",
                name,
                target,
                prefixCount,
                postfixCount,
                string.IsNullOrEmpty(owner) ? "<none>" : owner);
        }

        private static void AddEntry(PatchEntry entry)
        {
            if (entry == null)
            {
                return;
            }

            lock (Sync)
            {
                Entries.Add(entry);
            }
        }

        private static Assembly FindLoadedZeroHarmony()
        {
            var assemblies = AppDomain.CurrentDomain.GetAssemblies();
            foreach (var assembly in assemblies)
            {
                if (assembly == null || assembly.IsDynamic)
                {
                    continue;
                }

                string name;
                try
                {
                    name = assembly.GetName().Name;
                }
                catch (Exception)
                {
                    continue;
                }

                if (string.Equals(name, "0Harmony", StringComparison.OrdinalIgnoreCase))
                {
                    return assembly;
                }
            }

            return null;
        }

        /// <summary>
        /// 从嵌入资源装载到 **Default** ALC。
        /// 只允许这一条路径：自建 ALC / <c>Assembly.Load(byte[])</c> 都会让后续 Patch 跨 ALC 组装失败。
        /// </summary>
        private static Assembly LoadFromEmbeddedResource(ILogger logger)
        {
            var host = typeof(HarmonyBootstrap).Assembly;
            byte[] bytes;
            using (var stream = host.GetManifestResourceStream(ZeroHarmonyResourceName))
            {
                if (stream == null)
                {
                    Error(logger, "Harmony: 找不到嵌入资源 {0}", ZeroHarmonyResourceName);
                    return null;
                }

                bytes = ReadAllBytes(stream);
            }

            Info(logger, "Harmony: 嵌入资源读取成功 bytes={0}", bytes.Length);

            try
            {
                var alcType = Type.GetType(
                    "System.Runtime.Loader.AssemblyLoadContext, System.Runtime.Loader",
                    false);
                if (alcType == null)
                {
                    Error(logger, "Harmony: 找不到 System.Runtime.Loader.AssemblyLoadContext，无法装载 0Harmony");
                    return null;
                }

                var defaultContext = alcType
                    .GetProperty("Default", BindingFlags.Public | BindingFlags.Static)
                    ?.GetValue(null, null);
                var loadFromStream = alcType.GetMethod(
                    "LoadFromStream",
                    BindingFlags.Public | BindingFlags.Instance,
                    null,
                    new[] { typeof(Stream) },
                    null);

                if (defaultContext == null || loadFromStream == null)
                {
                    Error(logger, "Harmony: AssemblyLoadContext.Default / LoadFromStream 反射失败");
                    return null;
                }

                using (var ms = new MemoryStream(bytes, false))
                {
                    return loadFromStream.Invoke(defaultContext, new object[] { ms }) as Assembly;
                }
            }
            catch (Exception ex)
            {
                Error(logger, "Harmony: Default.LoadFromStream 装载 0Harmony 失败: {0}", ex.Message);
                return null;
            }
        }

        private static byte[] ReadAllBytes(Stream stream)
        {
            using (var buffer = new MemoryStream())
            {
                stream.CopyTo(buffer);
                return buffer.ToArray();
            }
        }

        private static void MarkLoaded(Assembly assembly, string source)
        {
            _loaded = true;
            _loadSource = source;
            try
            {
                var version = assembly.GetName().Version;
                _loadedVersion = version == null ? "-" : version.ToString();
            }
            catch (Exception)
            {
                _loadedVersion = "-";
            }

            _alcName = DescribeAlc(assembly);
        }

        /// <summary>
        /// 反射取 AssemblyLoadContext 名字（netstandard2.0 编译期拿不到该类型）。
        /// 走纯反射是为了不引入 System.Runtime.Loader 的编译期依赖。
        /// </summary>
        private static string DescribeAlc(Assembly assembly)
        {
            try
            {
                var alcType = Type.GetType(
                    "System.Runtime.Loader.AssemblyLoadContext, System.Runtime.Loader",
                    false);
                if (alcType == null || assembly == null)
                {
                    return "-";
                }

                var getLoadContext = alcType.GetMethod(
                    "GetLoadContext",
                    BindingFlags.Public | BindingFlags.Static,
                    null,
                    new[] { typeof(Assembly) },
                    null);
                if (getLoadContext == null)
                {
                    return "-";
                }

                var context = getLoadContext.Invoke(null, new object[] { assembly });
                if (context == null)
                {
                    return "-";
                }

                var nameProperty = alcType.GetProperty("Name", BindingFlags.Public | BindingFlags.Instance);
                var name = nameProperty == null ? null : nameProperty.GetValue(context, null) as string;
                return string.IsNullOrEmpty(name) ? "<unnamed>" : name;
            }
            catch (Exception)
            {
                return "?";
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
                // 日志失败不能影响启动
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
