using System;
using System.Runtime.CompilerServices;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Serialization;
using Emby.Plugin.Link.Patching;

namespace Emby.Plugin.Link
{
    /// <summary>
    /// 服务器入口：订阅媒体库事件、初始化推送服务与对账服务，并装配 Harmony 补丁。
    /// Emby 自动类型发现机制会在启动时实例化 IServerEntryPoint 实现并按 Run/Dispose 调度。
    ///
    /// **加载顺序硬约束（P0b 实测）**：<see cref="Run"/> 里只能出现纯反射的
    /// <c>EnsureHarmonyLoaded</c>；强类型 HarmonyLib 代码必须在
    /// <see cref="InstallPatchesNoInlining"/>（NoInlining）里。同方法混写会在 JIT 阶段就炸。
    /// </summary>
    public class ServerEntry : IServerEntryPoint
    {
        private readonly ILibraryManager _libraryManager;
        private readonly ILogManager _logManager;
        private readonly IJsonSerializer _jsonSerializer;
        private readonly MediaBrowser.Common.Net.IHttpClient _httpClient;

        private LibraryManagerEventsHelper _eventsHelper;
        private ReconcileService _reconcileService;

        public ServerEntry(
            ILibraryManager libraryManager,
            ILogManager logManager,
            IJsonSerializer jsonSerializer,
            MediaBrowser.Common.Net.IHttpClient httpClient)
        {
            _libraryManager = libraryManager;
            _logManager = logManager;
            _jsonSerializer = jsonSerializer;
            _httpClient = httpClient;
        }

        public void Run()
        {
            var logger = _logManager.GetLogger(GetType().ToString());

            try
            {
                var pushService = new LinkPushService(_httpClient, _jsonSerializer, _logManager);
                _eventsHelper = new LibraryManagerEventsHelper(_libraryManager, _logManager, pushService);
                _reconcileService = new ReconcileService(_libraryManager, _logManager, pushService);

                logger.Info("Link: 插件入口初始化完成，事件监听已启用");
            }
            catch (Exception ex)
            {
                logger.Error("Link: 初始化失败: {0}", ex.Message);
            }

            try
            {
                ApplyGuardConfiguration(logger);

                if (EnsureHarmonyLoaded(logger))
                {
                    InstallPatchesNoInlining(logger);
                }
            }
            catch (Exception ex)
            {
                // 补丁链路任何异常都不允许让 Emby 启动失败
                logger.Error("Link: Harmony 装配失败（插件以标准接口模式继续运行）: {0}", ex.Message);
                HarmonyBootstrap.AddReport("装配异常（已降级）：" + ex.Message);
            }
        }

        public void Dispose()
        {
            _eventsHelper?.Dispose();
            SingletonManager.Reconcile = null;

            if (HarmonyBootstrap.IsLoaded)
            {
                try
                {
                    UninstallPatchesNoInlining(_logManager.GetLogger(GetType().ToString()));
                }
                catch (Exception ex)
                {
                    _logManager.GetLogger(GetType().ToString()).Error("Link: 卸载补丁失败: {0}", ex.Message);
                }
            }

            SingletonManager.Guard.ClearAll();
        }

        /// <summary>
        /// 把配置里的抑制窗口写进抑制表，并刷新出站客户端。
        /// </summary>
        /// <param name="logger">插件日志。</param>
        private void ApplyGuardConfiguration(ILogger logger)
        {
            var configuration = Plugin.Instance?.Configuration;
            if (configuration == null)
            {
                return;
            }

            var guard = SingletonManager.Guard;
            guard.SuppressSeconds = Clamp(configuration.SuppressWindowSeconds, 1, 300, 5);
            SingletonManager.Link = Link.LinkClient.FromConfiguration(logger);

            logger.Info(
                "Link: 配置就绪 版本={0} 补丁开关={1} 允许Emby联网刮削={2} 抑制窗口={3}s",
                Plugin.VersionString,
                configuration.EnableHarmonyPatches,
                configuration.AllowEmbyOnlineScrape,
                guard.SuppressSeconds);
        }

        /// <summary>
        /// 纯反射加载 0Harmony（此方法内**不允许**出现任何 HarmonyLib 强类型）。
        /// </summary>
        /// <param name="logger">插件日志。</param>
        /// <returns>0Harmony 可用返回 true。</returns>
        private static bool EnsureHarmonyLoaded(ILogger logger)
        {
            var loaded = HarmonyBootstrap.EnsureLoaded(logger);
            if (!loaded)
            {
                logger.Error("Link: 0Harmony 不可用，补丁全部跳过（标准接口模式继续运行）");
            }

            return loaded;
        }

        /// <summary>
        /// 强类型补丁安装入口。必须保持 <c>[MethodImpl(MethodImplOptions.NoInlining)]</c>：
        /// 这样 JIT 本方法时 0Harmony 已由 <see cref="EnsureHarmonyLoaded"/> 装载完毕。
        /// </summary>
        /// <param name="logger">插件日志。</param>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void InstallPatchesNoInlining(ILogger logger)
        {
            var configuration = Plugin.Instance?.Configuration;
            var enablePatches = configuration == null || configuration.EnableHarmonyPatches;

            Patching.RefreshItemInterceptor.SetLogger(logger);
            HarmonyBootstrap.Install(logger, enablePatches);

            logger.Info("Link: 补丁报告\n{0}", HarmonyBootstrap.GetPatchReport());
        }

        /// <summary>
        /// 强类型卸载入口（Dispose 用）。
        /// </summary>
        /// <param name="logger">插件日志。</param>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void UninstallPatchesNoInlining(ILogger logger)
        {
            HarmonyBootstrap.Uninstall(logger);
        }

        private static int Clamp(int value, int min, int max, int fallback)
        {
            if (value <= 0)
            {
                return fallback;
            }

            return Math.Min(Math.Max(value, min), max);
        }
    }
}
