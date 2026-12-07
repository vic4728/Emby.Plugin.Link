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

            // QA-01：受理成功后必须调度回填。本指令的 RefreshFullItem(ReplaceAllMetadata=true)
            // 对 strm 条目会清空媒体流；Harmony 拦截器（RefreshItemInterceptor）只拦 HTTP 的
            // ItemRefreshService.Post，进程内直调不经过它 → 回填服务收不到任何信号，
            // 清完的流 >10 分钟不会恢复（QA 真机 6016 实证）。这里对齐 refresh-notify 路径
            // （RefreshNotifyService.ScheduleRestore）补 Trigger。
            ScheduleRestoreAfterRefresh(item);

            return new LinkStatusDto { Status = "refreshing", ItemId = itemId };
        }

        /// <summary>
        /// 刷新受理后调度回填（QA-01）。门控矩阵抽在 <see cref="RefreshRestoreDecision.Decide"/>
        /// （纯函数，离线钉死）：Movie/Episode → tree=false（3s 单条目）；Series/Season/Folder/… →
        /// tree=true（12s 整树）；其余类型不调度。
        ///
        /// **时序说明（为什么 Trigger 放在 Task.Run 外、立刻调）**：
        /// 回填服务是 late-wins 排队（<see cref="Media.MediaInfoRestoreService"/>：同 item
        /// 新请求取消旧请求），且延迟 3s/12s 是「刷新已清流、轨道空窗口」的设计值。
        /// Trigger 立刻调用只负责**占位排队**：睡眠从 3s/12s 起算，而上面的刷新是异步的
        /// （几百 ms 内开始跑）。若刷新恰好拖过延迟窗口，回填会在旧（空）轨道上跑一次、
        /// 拿到 unchanged/first-write 结果——之后任何一次再触发都会重排（late-wins 不怕重复）。
        /// 刷新先完成、延迟后到点是常态路径；反向竞态的概率极低且自愈（下轮刷新/回填重排）。
        /// 换句话说：**宁早勿漏**——漏了就是 QA-01 的「永久清空」，早了最多多跑一次幂等回填。
        /// </summary>
        /// <param name="item">待刷新条目（已解析，非 null）。</param>
        private void ScheduleRestoreAfterRefresh(MediaBrowser.Controller.Entities.BaseItem item)
        {
            var restore = SingletonManager.Restore;
            if (restore == null)
            {
                return; // 回填服务未启动（VICETK 未配置等）：静默跳过，与 refresh-notify 同语义
            }

            var decision = RefreshRestoreDecision.Decide(item);
            if (!decision.Item1)
            {
                _logger.Info("Link: refresh 指令条目类型不回填 {0} itemId={1}", item.GetType().Name, item.InternalId);
                return;
            }

            var tree = decision.Item2;
            try
            {
                if (restore.Trigger(item.InternalId, tree))
                {
                    _logger.Info(
                        "Link: refresh 指令已调度回填 itemId={0} tree={1}（刷新清流后 {2}s 内补回）",
                        item.InternalId,
                        tree,
                        tree ? Media.MediaInfoRestoreService.DefaultRootDelaySeconds : Media.MediaInfoRestoreService.DefaultEpisodeDelaySeconds);
                }
            }
            catch (Exception ex)
            {
                _logger.Error("Link: refresh 指令回填调度失败 itemId={0}: {1}", item.InternalId, ex.Message);
            }
        }
    }
}
