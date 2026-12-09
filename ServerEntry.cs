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
        private Media.MediaInfoRestoreService _restoreService;
        private Events.EmbyEventRelay _eventRelay;
        private Search.ChineseSearchService _searchService;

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
                StartRestoreService(logger);
                StartChineseSearchService(logger);
                StartEventRelay(logger);
                LibraryCopyShortcutInstaller.Install(logger);

                if (EnsureHarmonyLoaded(logger))
                {
                    InstallPatchesNoInlining(logger);
                }
            }
            catch (Exception ex)
            {
                // 补丁链路任何异常都不允许让 Emby 启动失败
                logger.Error("Link: Harmony 装配失败（插件以标准接口模式继续运行）: {0}", ex);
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

            try
            {
                var restore = _restoreService;
                _restoreService = null;
                SingletonManager.Restore = null;
                if (restore != null)
                {
                    restore.Dispose();
                }
            }
            catch (Exception ex)
            {
                _logManager.GetLogger(GetType().ToString()).Error("Link: 停止回填服务失败: {0}", ex.Message);
            }

            try
            {
                var search = _searchService;
                _searchService = null;
                Patching.SearchTermInterceptor.Configure(null, 200, null);
                if (search != null)
                {
                    search.Dispose();
                }
            }
            catch (Exception ex)
            {
                _logManager.GetLogger(GetType().ToString()).Error("Link: 停止检索服务失败: {0}", ex.Message);
            }

            try
            {
                var relay = _eventRelay;
                _eventRelay = null;
                if (relay != null)
                {
                    relay.Dispose();
                }
            }
            catch (Exception ex)
            {
                _logManager.GetLogger(GetType().ToString()).Error("Link: 停止事件通道失败: {0}", ex.Message);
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
                "Link: 配置就绪 版本={0} 补丁开关={1} 允许Emby联网刮削={2} 抑制窗口={3}s 回填=VicetkUrl:{4} 降级写入={5}",
                Plugin.VersionString,
                configuration.EnableHarmonyPatches,
                configuration.AllowEmbyOnlineScrape,
                guard.SuppressSeconds,
                string.IsNullOrWhiteSpace(configuration.VicetkUrl) ? "<未配置，禁用>" : configuration.VicetkUrl,
                configuration.AllowStreamDowngrade);
        }

        /// <summary>
        /// 启动媒体信息回填服务。**必须在 Harmony 补丁安装之前**调用 —— 安装补丁时会订阅
        /// <c>RefreshItemInterceptor.Captured</c>，订阅方（<see cref="SingletonManager.Restore"/>）得先就位。
        ///
        /// 与 <c>EnableHarmonyPatches</c> **无关**：开关关掉时它照样 Start，只是永远收不到事件（空转）。
        /// 这样把开关打开后不需要重启 Emby；而且单库用户（VicetkUrl 空）在这里就已经静默返回。
        /// </summary>
        /// <param name="logger">插件日志。</param>
        private void StartRestoreService(ILogger logger)
        {
            try
            {
                var service = new Media.MediaInfoRestoreService(_libraryManager, _logManager, _jsonSerializer);
                service.Start();
                _restoreService = service;
                SingletonManager.Restore = service;
            }
            catch (Exception ex)
            {
                logger.Error("Link: 回填服务启动失败（回填功能关闭，事件推送/Harmony 照常）: {0}", ex);
            }
        }

        /// <summary>
        /// 启动中文检索索引服务。**必须在 Harmony 补丁安装之前**调用：
        /// 安装补丁时 <see cref="HarmonyBootstrap.InstallChineseSearchPatches"/> 会把
        /// service 挂到 <c>SearchTermInterceptor.Configure</c>，订阅方得先就位。
        ///
        /// 与 <c>EnableHarmonyPatches</c> 无关，只看 <c>EnableChineseSearch</c>：
        /// 关闭时不构建 service，11 点补丁报告里记「被开关关掉」。
        /// Start() 立即返回（首建在 30s 后的 Task 里），不阻塞 Emby 启动。
        /// </summary>
        /// <param name="logger">插件日志。</param>
        private void StartChineseSearchService(ILogger logger)
        {
            var configuration = Plugin.Instance?.Configuration;
            if (configuration == null || !configuration.EnableChineseSearch)
            {
                logger.Info("Search: 中文搜索增强已关闭（EnableChineseSearch=false），跳过");
                return;
            }

            try
            {
                var service = new Search.ChineseSearchService(_libraryManager, _logManager);
                service.Start();
                _searchService = service;
                logger.Info(
                    "Search: 中文检索服务已启动（首建 30s 后，上限 {0} 条）",
                    Clamp(configuration.ChineseSearchMaxResults, 20, 1000, 200));
            }
            catch (Exception ex)
            {
                logger.Error("Search: 检索服务启动失败（中文搜索降级为原生 FTS）: {0}", ex);
            }
        }

        /// <summary>
        /// 启动事件通道（T03）。宿主解析任一管理器失败时跳过对应订阅（relay 构造器已判空），
        /// 全部失败（host null）则整个 relay 跳过——降级不炸纪律。
        /// </summary>
        /// <param name="logger">插件日志。</param>
        private void StartEventRelay(ILogger logger)
        {
            try
            {
                var sessionManager = HostingHost.Resolve<MediaBrowser.Controller.Session.ISessionManager>();
                var userDataManager = HostingHost.Resolve<MediaBrowser.Controller.Library.IUserDataManager>();
                var userManager = HostingHost.Resolve<MediaBrowser.Controller.Library.IUserManager>();
                var collectionManager = HostingHost.Resolve<MediaBrowser.Controller.Collections.ICollectionManager>();

                if (sessionManager == null && userDataManager == null && userManager == null && collectionManager == null)
                {
                    logger.Warn("Link: 事件通道跳过（无法解析任何事件源管理器）");
                    return;
                }

                _eventRelay = new Events.EmbyEventRelay(
                    _libraryManager,
                    sessionManager,
                    userDataManager,
                    userManager,
                    collectionManager,
                    _logManager);
                _eventRelay.Run();
            }
            catch (Exception ex)
            {
                logger.Error("Link: 事件通道启动失败（事件上报关闭，其余照常）: {0}", ex);
            }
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
        /// 补丁报告由 <see cref="HarmonyBootstrap.Install"/> 统一输出（避免两处各打一遍）。
        /// </summary>
        /// <param name="logger">插件日志。</param>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void InstallPatchesNoInlining(ILogger logger)
        {
            var configuration = Plugin.Instance?.Configuration;
            var enablePatches = configuration == null || configuration.EnableHarmonyPatches;
            var enableChineseSearch = configuration != null && configuration.EnableChineseSearch;

            Patching.RefreshItemInterceptor.SetLogger(logger);

            // 订阅回填触发器必须放在这里而不是 Run()：访问 RefreshItemInterceptor 会加载它身上的
            // [HarmonyPatch] 特性类型，只有等 0Harmony 就绪之后才能碰。先减后加 = 幂等（防止重复订阅）。
            try
            {
                Patching.RefreshItemInterceptor.Captured -= Media.MediaInfoRestoreService.OnCaptured;
                Patching.RefreshItemInterceptor.Captured += Media.MediaInfoRestoreService.OnCaptured;
            }
            catch (Exception ex)
            {
                logger.Error("Link: 订阅回填触发器失败（回填功能关闭，其余照常）: {0}", ex);
            }

            // 中文搜索依赖注入：service 在 StartChineseSearchService 里已就位（或 null=禁用）
            Patching.SearchTermInterceptor.Configure(
                _searchService,
                configuration == null ? 200 : Clamp(configuration.ChineseSearchMaxResults, 20, 1000, 200),
                logger);

            HarmonyBootstrap.Install(logger, enablePatches, enableChineseSearch);
        }

        /// <summary>
        /// 强类型卸载入口（Dispose 用）。先退订回填触发器，再卸补丁。
        /// </summary>
        /// <param name="logger">插件日志。</param>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void UninstallPatchesNoInlining(ILogger logger)
        {
            try
            {
                Patching.RefreshItemInterceptor.Captured -= Media.MediaInfoRestoreService.OnCaptured;
            }
            catch (Exception ex)
            {
                logger.Error("Link: 退订回填触发器失败: {0}", ex.Message);
            }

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
