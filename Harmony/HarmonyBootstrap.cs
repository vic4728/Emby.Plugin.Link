using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using MediaBrowser.Model.Logging;

namespace Emby.Plugin.Link.Patching
{
    /// <summary>
    /// 0Harmony 装载与补丁装配。
    ///
    /// **两条硬约束（P0/P0b 真机验证结论，改之前先读）**：
    /// <list type="number">
    /// <item><b>加载顺序</b>：<see cref="EnsureLoaded"/> 里只允许出现纯反射代码，绝不能出现 HarmonyLib 强类型；
    /// 强类型（<c>using HarmonyLib;</c>）只能在 <see cref="Install"/> / <see cref="Uninstall"/> 里用，
    /// 且这两个方法必须 <c>[MethodImpl(MethodImplOptions.NoInlining)]</c>。
    /// 同一方法内混写「反射加载 0Harmony」和「强类型使用 HarmonyLib」会在 **JIT 阶段** 就找不到类型而炸。</item>
    /// <item><b>单 DLL</b>：0Harmony.dll 以嵌入资源随插件走（Emby 用 <c>Assembly.Load(byte[])</c> 装载插件，
    /// <c>Assembly.Location</c> 不可用），装载目标是 <c>AssemblyLoadContext.Default</c>。</item>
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

        private static readonly object Sync = new object();
        private static readonly List<string> PatchReport = new List<string>();

        private static bool _loaded;
        private static string _loadSource = "未加载";
        private static string _loadedVersion = "-";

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

        /// <summary>
        /// 确保 0Harmony 已装载。**纯反射实现，绝不抛异常**——失败只返回 false 并打 Error 日志，
        /// 让插件退化为「纯标准接口模式」而不是把 Emby 启动带崩。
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
                    // 路径 1：扫描已加载程序集，命中就复用（多插件共存时避免装第二份 0Harmony）
                    var existing = FindLoadedZeroHarmony();
                    if (existing != null)
                    {
                        MarkLoaded(existing, "已加载程序集");
                        Info(logger, "Harmony: 已加载 0Harmony {0} (来源: 已加载程序集)", _loadedVersion);
                        return true;
                    }

                    // 路径 2：从嵌入资源流式装载
                    var fromResource = LoadFromEmbeddedResource(logger);
                    if (fromResource != null)
                    {
                        MarkLoaded(fromResource, "内嵌资源");
                        Info(logger, "Harmony: 已加载 0Harmony {0} (来源: 内嵌资源)", _loadedVersion);
                        return true;
                    }

                    Error(logger, "Harmony: 0Harmony 加载失败（已加载程序集未命中，内嵌资源不可用），全部补丁跳过");
                    AddReport("0Harmony 加载失败：全部补丁跳过（插件退化为标准接口模式）");
                    return false;
                }
                catch (Exception ex)
                {
                    Error(logger, "Harmony: 加载 0Harmony 异常: {0}", ex);
                    AddReport("0Harmony 加载异常：" + ex.Message);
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
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Install(ILogger logger, bool enableRefreshItemPatch)
        {
            if (!enableRefreshItemPatch)
            {
                Info(logger, "Harmony: 配置已关闭补丁安装，跳过（插件以标准接口模式运行）");
                AddReport("配置关闭 EnableHarmonyPatches：全部补丁跳过");
                return;
            }

            try
            {
                var harmony = new HarmonyLib.Harmony(HarmonyId);

                // 刷新意图补丁：Emby.Api.ItemRefreshService.Post(RefreshItem)
                // 只补 Post，不补 QueueRefresh —— Post 内部会调 QueueRefresh，两个都补会让一次用户刷新走两遍。
                try
                {
                    var processor = harmony.CreateClassProcessor(typeof(RefreshItemInterceptor));
                    var patched = processor.Patch();

                    var count = 0;
                    if (patched != null)
                    {
                        foreach (var method in patched)
                        {
                            // PatchClassProcessor.Patch() 返回的是 DynamicMethod（DeclaringType == null），
                            // 直接取 .DeclaringType.Name 会 NRE —— 这里只计数，不碰 DeclaringType。
                            if (method != null)
                            {
                                count++;
                            }
                        }
                    }

                    var target = HarmonyLib.AccessTools.Method(
                        typeof(Emby.Api.ItemRefreshService),
                        "Post",
                        new[] { typeof(Emby.Api.RefreshItem) });
                    var patchInfo = target == null ? null : HarmonyLib.Harmony.GetPatchInfo(target);
                    var prefixCount = patchInfo == null || patchInfo.Prefixes == null ? 0 : patchInfo.Prefixes.Count;

                    if (count <= 0)
                    {
                        Warn(logger, "RefreshItem: 补丁跳过（PatchClassProcessor 未返回任何补丁方法）");
                        AddReport("RefreshItem: 补丁跳过（无补丁方法）");
                    }
                    else
                    {
                        Info(
                            logger,
                            "RefreshItem: 补丁成功 (Emby.Api.ItemRefreshService.Post) 方法数={0} 前缀数={1}",
                            count,
                            prefixCount);
                        AddReport(string.Format(
                            "RefreshItem: 补丁成功 (Emby.Api.ItemRefreshService.Post) 方法数={0} 前缀数={1}",
                            count,
                            prefixCount));
                    }
                }
                catch (Exception ex)
                {
                    // 典型场景：目标方法名/签名在目标 Emby 版本上不存在 —— 跳过即可，Emby 照常启动
                    Error(logger, "RefreshItem: 补丁跳过（{0}: {1}）", ex.GetType().Name, ex.Message);
                    AddReport("RefreshItem: 补丁跳过（" + ex.GetType().Name + ": " + ex.Message + "）");
                }
            }
            catch (Exception ex)
            {
                Error(logger, "Harmony: 补丁装配异常，全部跳过: {0}", ex);
                AddReport("补丁装配异常：" + ex.Message);
            }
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
                AddReport("补丁已卸载");
            }
            catch (Exception ex)
            {
                Error(logger, "Harmony: 卸载补丁失败: {0}", ex.Message);
            }
        }

        /// <summary>
        /// 供自检端点展示的补丁报告（0Harmony 来源 + 每条补丁的装配结果）。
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
                sb.Append(" (来源: ").Append(_loadSource).Append(')');
                foreach (var line in PatchReport)
                {
                    sb.Append('\n').Append(line);
                }
            }

            return sb.ToString();
        }

        /// <summary>追加一条补丁报告（线程安全）。</summary>
        /// <param name="line">报告内容。</param>
        public static void AddReport(string line)
        {
            if (string.IsNullOrEmpty(line))
            {
                return;
            }

            lock (Sync)
            {
                PatchReport.Add(line);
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

            // 首选 AssemblyLoadContext.Default.LoadFromStream：插件自己跑在隔离 ALC 里，
            // 装到 Default 才能让强类型 HarmonyLib 解析到同一份（P0b 已实测 sameAsEmbedded=True）。
            try
            {
                var alcType = Type.GetType(
                    "System.Runtime.Loader.AssemblyLoadContext, System.Runtime.Loader",
                    false);
                if (alcType != null)
                {
                    var defaultContext = alcType
                        .GetProperty("Default", BindingFlags.Public | BindingFlags.Static)
                        ?.GetValue(null, null);
                    var loadFromStream = alcType.GetMethod(
                        "LoadFromStream",
                        BindingFlags.Public | BindingFlags.Instance,
                        null,
                        new[] { typeof(Stream) },
                        null);

                    if (defaultContext != null && loadFromStream != null)
                    {
                        using (var ms = new MemoryStream(bytes, false))
                        {
                            var assembly = loadFromStream.Invoke(defaultContext, new object[] { ms }) as Assembly;
                            if (assembly != null)
                            {
                                return assembly;
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Error(logger, "Harmony: AssemblyLoadContext.LoadFromStream 失败，回退 Assembly.Load: {0}", ex.Message);
            }

            try
            {
                return Assembly.Load(bytes);
            }
            catch (Exception ex)
            {
                Error(logger, "Harmony: Assembly.Load(bytes) 失败: {0}", ex.Message);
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

        private static void Warn(ILogger logger, string format, params object[] args)
        {
            try
            {
                logger?.Warn(format, args);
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
