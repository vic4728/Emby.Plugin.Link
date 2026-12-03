using System;
using System.Threading;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Serialization;

namespace Emby.Plugin.Link
{
    /// <summary>
    /// 服务器入口：订阅媒体库事件、初始化推送服务与对账服务。
    /// Emby 自动类型发现机制会在启动时实例化 IServerEntryPoint 实现并按 Run/Dispose 调度。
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
        }

        public void Dispose()
        {
            _eventsHelper?.Dispose();
            SingletonManager.Reconcile = null;
        }
    }
}
