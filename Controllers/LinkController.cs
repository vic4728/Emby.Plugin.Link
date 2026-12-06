using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Emby.Plugin.Link.Model;
using MediaBrowser.Controller.Api;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Services;

namespace Emby.Plugin.Link.Controllers
{
    /// <summary>
    /// 入站指令路由。支持:
    ///   /emby/plugin/link/{command}  （登录态鉴权）
    ///   /api/link/{command}          （免登录，需 X-Link-Token 头或 token 参数）
    /// 指令: ping | libraries | refresh?ItemId=xx | reconcile
    /// </summary>
    [Route("/plugin/link/{Command}", "GET,POST")]
    [Route("/api/link/{Command}", "GET,POST")]
    public class LinkCommandRequest : IReturn<object>
    {
        public string Command { get; set; }

        public string ItemId { get; set; }
    }

    /// <summary>
    /// 回调控制器：联动服务 -&gt; 插件。可编程读取媒体库配置、触发刷新与对账。
    /// </summary>
    public class LinkController : BaseApiService
    {
        private readonly ILibraryManager _libraryManager;
        private readonly ILogger _logger;

        public LinkController(ILibraryManager libraryManager, ILogManager logManager)
        {
            _libraryManager = libraryManager;
            _logger = logManager.GetLogger(GetType().ToString());
        }

        private void CheckToken()
        {
            var expected = Plugin.Instance?.Configuration?.EventToken;
            if (string.IsNullOrEmpty(expected)) return; // 未配置令牌则不启用入站鉴权

            var provided = Request.Headers["X-Link-Token"];
            if (string.IsNullOrEmpty(provided))
            {
                provided = Request.QueryString["token"];
            }

            if (!string.Equals(provided, expected, StringComparison.Ordinal))
            {
                throw new SecurityException("Link: 回调令牌校验失败");
            }
        }

        public object Any(LinkCommandRequest request)
        {
            CheckToken();
            var command = (request.Command ?? string.Empty).ToLowerInvariant();

            switch (command)
            {
                case "ping":
                    return new LinkPingDto
                    {
                        Status = "ok",
                        Plugin = Plugin.Instance?.Name,
                        Version = Plugin.Instance?.Version?.ToString()
                    };

                case "libraries":
                    return GetLibraries();

                case "refresh":
                    return RefreshItem(request.ItemId);

                case "reconcile":
                    SingletonManager.Reconcile?.TriggerAsync();
                    return new LinkStatusDto { Status = "scheduled" };

                default:
                    throw new ResourceNotFoundException("未知指令: " + command);
            }
        }

        /// <summary>
        /// 读取媒体库配置（虚拟库列表、类型、路径）——联动配置能力的读取面。
        /// VirtualFolderInfo 已核实位于 MediaBrowser.Model.Entities。
        /// </summary>
        private object GetLibraries()
        {
            var folders = _libraryManager.GetVirtualFolders();
            var list = folders.Select(f => new LinkLibraryDto
            {
                Name = f.Name,
                CollectionType = f.CollectionType,
                ItemId = f.ItemId,
                Locations = f.Locations != null ? f.Locations.ToList() : new List<string>()
            }).ToList();

            return new LinkLibraryListDto { Libraries = list };
        }

        /// <summary>
        /// 定向刷新单个条目（已核实 SDK 签名 IProviderManager.RefreshFullItem(BaseItem, MetadataRefreshOptions, CancellationToken)）。
        /// SuppressEvents 抑制刷新事件回环。
        /// </summary>
        private object RefreshItem(string itemId)
        {
            if (string.IsNullOrEmpty(itemId))
            {
                throw new ResourceNotFoundException("缺少 ItemId");
            }

            if (!Guid.TryParse(itemId, out var guid))
            {
                throw new ResourceNotFoundException("ItemId 格式无效: " + itemId);
            }

            var item = _libraryManager.GetItemById(guid);
            if (item == null)
            {
                throw new ResourceNotFoundException("条目不存在: " + itemId);
            }

            var providerManager = HostingHost.Resolve<MediaBrowser.Controller.Providers.IProviderManager>();
            if (providerManager == null)
            {
                throw new ResourceNotFoundException("无法解析 IProviderManager");
            }

            // 已核实构造重载：MetadataRefreshOptions(IDirectoryService)。
            // 4.10 SimpleInjector 不注册 IDirectoryService（真机实测抛 ActivationException，
            // 同 RefreshNotifyService 1e3ceb7 的修法）：解析 IFileSystem → new DirectoryService(fileSystem) 直构，
            // 对齐 Emby 核心 ItemRefreshService.QueueRefresh 的做法。
            var fileSystem = HostingHost.Resolve<MediaBrowser.Model.IO.IFileSystem>();
            if (fileSystem == null)
            {
                throw new ResourceNotFoundException("无法解析 IFileSystem");
            }

            var directoryService = new MediaBrowser.Controller.Providers.DirectoryService(fileSystem);
            var refreshOptions = new MediaBrowser.Controller.Providers.MetadataRefreshOptions(directoryService)
            {
                ForceSave = true,
                ReplaceAllMetadata = true,
                EnableRemoteContentProbe = false
            };

            SingletonManager.SuppressEvents = true;
            Task.Run(async () =>
            {
                try
                {
                    await providerManager.RefreshFullItem(item, refreshOptions, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.Error("Link: 刷新条目失败 {0}: {1}", itemId, ex.Message);
                }
                finally
                {
                    SingletonManager.SuppressEvents = false;
                }
            });

            return new LinkStatusDto { Status = "refreshing", ItemId = itemId };
        }
    }
}
