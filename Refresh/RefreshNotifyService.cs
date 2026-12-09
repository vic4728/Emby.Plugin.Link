using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Emby.Plugin.Link.Controllers;
using Emby.Plugin.Link.Media;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Logging;

namespace Emby.Plugin.Link.Refresh
{
    /// <summary>
    /// 刷新通知编排层：把 VICETK 下发的片目清单，翻译成「刷新 + 媒体信息回填」的进程内动作。
    ///
    /// 复用而不重写：<see cref="IProviderManager.RefreshFullItem"/>（刷新，先例 LinkController.RefreshItem）、
    /// <see cref="MediaInfoRestoreService.Trigger"/>（回填调度）、<see cref="MediaInfoRestoreKindClassifier"/>（分类）。
    ///
    /// 关键语义：
    /// <list type="bullet">
    /// <item>added：叶子（Movie/Episode）刷单条目；其余刷所属 CollectionFolder 整库（等价 embyAddCanRefreshItem）。</item>
    /// <item>deleted：<see cref="RefreshResolver.BuildDeleteOptions"/> 只删条目不碰磁盘。</item>
    /// <item>updated：契约预留（本期 Go 侧不启用），已存在条目照刷。</item>
    /// </list>
    /// </summary>
    public class RefreshNotifyService
    {
        /// <summary>已排入「单条目刷新 + 回填」。</summary>
        public const string StatusScheduled = "scheduled";

        /// <summary>已排入「库级刷新 + 整树回填」。</summary>
        public const string StatusLibraryRefresh = "library-refresh";

        /// <summary>条目已从 Emby 移除。</summary>
        public const string StatusDeleted = "deleted";

        /// <summary>路径/条目找不到。</summary>
        public const string StatusNotFound = "not-found";

        /// <summary>类型不处理。</summary>
        public const string StatusSkipped = "skipped";

        /// <summary>动作：新增。</summary>
        public const string ActionAdded = "added";

        /// <summary>动作：更新（本期仅契约预留）。</summary>
        public const string ActionUpdated = "updated";

        /// <summary>动作：删除。</summary>
        public const string ActionDeleted = "deleted";

        private const int MaxItemsPerRequest = 500;

        private readonly ILibraryManager _libraryManager;
        private readonly ILogger _logger;

        /// <summary>构造编排服务。</summary>
        /// <param name="libraryManager">媒体库管理器。</param>
        /// <param name="logManager">日志管理器。</param>
        public RefreshNotifyService(ILibraryManager libraryManager, ILogManager logManager)
        {
            _libraryManager = libraryManager;
            _logger = logManager == null ? null : logManager.GetLogger(GetType().ToString());
        }

        /// <summary>
        /// 逐条处理片目清单。**快速返回**：刷新是 fire-and-forget（Task.Run），回填是延迟调度（Trigger），
        /// 本方法不 await 刷新完成，只做「解析 → 决策 → 排队」。
        /// </summary>
        /// <param name="items">片目清单。</param>
        /// <returns>逐条结果。</returns>
        public List<LinkRefreshNotifyResult> Process(List<LinkRefreshNotifyItem> items)
        {
            var results = new List<LinkRefreshNotifyResult>();

            if (items == null || items.Count == 0)
            {
                return results;
            }

            var count = items.Count > MaxItemsPerRequest ? MaxItemsPerRequest : items.Count;
            if (items.Count > MaxItemsPerRequest)
            {
                Warn("LinkRefreshNotify: 单批 {0} 条超过上限 {1}，仅处理前 {1} 条", items.Count, MaxItemsPerRequest);
            }

            for (var i = 0; i < count; i++)
            {
                var item = items[i];
                if (item == null)
                {
                    continue;
                }

                results.Add(ProcessItem(item));
            }

            return results;
        }

        private LinkRefreshNotifyResult ProcessItem(LinkRefreshNotifyItem item)
        {
            var action = NormalizeAction(item.Action);
            var result = new LinkRefreshNotifyResult
            {
                Path = item.Path,
                ItemId = item.ItemId,
                Action = string.IsNullOrEmpty(action) ? item.Action : action
            };

            if (string.IsNullOrWhiteSpace(item.Path) && string.IsNullOrWhiteSpace(item.ItemId))
            {
                result.Status = StatusNotFound;
                result.Reason = "missing-path";
                return result;
            }

            if (action == ActionDeleted)
            {
                var deleted = DeleteEntry(item.Path);
                result.Status = deleted > 0 ? StatusDeleted : StatusNotFound;
                result.Reason = deleted > 0 ? "entry-removed" : "not-found";
                return result;
            }

            if (action != ActionAdded && action != ActionUpdated)
            {
                result.Status = StatusSkipped;
                result.Reason = "unknown-action";
                return result;
            }

            var resolved = ResolveItem(item);
            var kind = MediaInfoRestoreKindClassifier.Classify(resolved);

            if (action == ActionUpdated)
            {
                // 契约预留：已存在条目照刷（树级按 Root 走整树）。
                if (resolved == null)
                {
                    result.Status = StatusNotFound;
                    result.Reason = "not-found";
                    return result;
                }

                var isRoot = kind == MediaInfoRestoreKind.Root;
                RefreshEntry(resolved, item.ReScrape);
                if (item.RestoreMedia)
                {
                    ScheduleRestore(resolved.InternalId, isRoot);
                }

                result.Status = isRoot ? StatusLibraryRefresh : StatusScheduled;
                result.ItemId = resolved.Id.ToString("N");
                result.Reason = isRoot ? "root-refresh" : "leaf-refresh";
                return result;
            }

            // added —— 等价 embyAddCanRefreshItem：叶子刷单条目，其余刷库。
            if (RefreshResolver.ShouldRefreshLeaf(kind))
            {
                RefreshEntry(resolved, item.ReScrape);
                if (item.RestoreMedia)
                {
                    ScheduleRestore(resolved.InternalId, false);
                }

                result.Status = StatusScheduled;
                result.ItemId = resolved.Id.ToString("N");
                result.Reason = "leaf-refresh";
                return result;
            }

            // Series/Season/Folder/null → 刷所属 CollectionFolder 整库。
            var library = RefreshResolver.ResolveCollectionFolder(_libraryManager, item.Path, resolved);
            if (library == null)
            {
                result.Status = StatusNotFound;
                result.Reason = "library-not-found";
                return result;
            }

            // 新增发现只报告原始路径，禁止升级为媒体库递归刷新。
            var monitor = HostingHost.Resolve<ILibraryMonitor>();
            if (monitor == null)
            {
                result.Status = StatusNotFound;
                result.Reason = "path-monitor-unavailable";
                return result;
            }
            monitor.ReportFileSystemChanged(item.Path);
            if (item.RestoreMedia)
            {
                // 库级扫描只负责发现内容；不能把一次新增升级成整库媒体信息探测。
                var restore = SingletonManager.Restore;
                if (restore != null)
                {
                    restore.TrackAddedPath(item.Path);
                }
            }

            result.Status = StatusScheduled;
            result.ItemId = library.Id.ToString("N");
            result.Reason = "path-change";
            return result;
        }

        private BaseItem ResolveItem(LinkRefreshNotifyItem item)
        {
            // itemId 快路径：只按 GUID 解析（§11.4 ID 口径陷阱，禁 Convert.ToInt64(hex,16)）。
            if (!string.IsNullOrEmpty(item.ItemId))
            {
                Guid guid;
                if (Guid.TryParse(item.ItemId, out guid))
                {
                    var byId = GetItemById(guid);
                    if (byId != null)
                    {
                        return byId;
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(item.Path))
            {
                return null;
            }

            return RefreshResolver.ResolveByPath(_libraryManager, item.Path);
        }

        /// <summary>叶子刷新（Movie/Episode）：单条目 <c>RefreshFullItem</c>，无需递归。</summary>
        private void RefreshEntry(BaseItem item, bool reScrape)
        {
            RefreshItem(item, reScrape, recursive: false);
        }

        /// <summary>
        /// 库级刷新（CollectionFolder）：走 <c>QueueRefresh</c> + <c>Recursive=true</c>。
        ///
        /// D-1 真机核实结论（2026-12-07）：进程内 <c>RefreshFullItem(CollectionFolder)</c> 不递归——
        /// 新增 strm 无法被扫进库；而 HTTP <c>POST /Items/{libId}/Refresh?Recursive=true</c>（内部即
        /// <c>QueueRefresh</c> + Recursive）能发现新文件。故库级刷新改走 QueueRefresh 对齐 HTTP 语义。
        /// </summary>
        private void RefreshLibrary(BaseItem collectionFolder, bool reScrape)
        {
            RefreshItem(collectionFolder, reScrape, recursive: true);
        }

        /// <summary>统一刷新入口：解析 provider + 构造选项 + 排入后台执行。</summary>
        private void RefreshItem(BaseItem item, bool reScrape, bool recursive)
        {
            if (item == null)
            {
                return;
            }

            var providerManager = HostingHost.Resolve<IProviderManager>();
            if (providerManager == null)
            {
                Error("LinkRefreshNotify: 无法解析 IProviderManager，跳过刷新 itemId={0}", item.InternalId);
                return;
            }

            // 真机 4.10 实测：SimpleInjector 不注册 IDirectoryService，HostingHost.Resolve<IDirectoryService>()
            // 会抛 ActivationException。Emby 核心 ItemRefreshService.QueueRefresh 是「new DirectoryService(IFileSystem)」
            // 直构（ilprobe 已核实），这里对齐核心做法，不用 DI 解析 DirectoryService。
            MetadataRefreshOptions refreshOptions;
            try
            {
                refreshOptions = BuildRefreshOptions(reScrape, recursive);
            }
            catch (Exception ex)
            {
                Error("LinkRefreshNotify: 构造刷新选项失败 itemId={0}: {1}", item.InternalId, ex.Message);
                return;
            }

            var itemId = item.InternalId;
            SingletonManager.SuppressEvents = true;

            if (recursive)
            {
                // QueueRefresh(long, MetadataRefreshOptions, RefreshPriority) 同步返回，无需 await。
                Task.Run(() =>
                {
                    try
                    {
                        providerManager.QueueRefresh(itemId, refreshOptions, RefreshPriority.High);
                    }
                    catch (Exception ex)
                    {
                        Error("LinkRefreshNotify: 库级刷新失败 {0}: {1}", itemId, ex.Message);
                    }
                    finally
                    {
                        SingletonManager.SuppressEvents = false;
                    }
                });
                return;
            }

            Task.Run(async () =>
            {
                try
                {
                    await providerManager.RefreshFullItem(item, refreshOptions, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Error("LinkRefreshNotify: 刷新条目失败 {0}: {1}", itemId, ex.Message);
                }
                finally
                {
                    SingletonManager.SuppressEvents = false;
                }
            });
        }

        /// <summary>
        /// 构造刷新选项。4.10 无 IDirectoryService 注册，改走 IFileSystem → new DirectoryService(IFileSystem)
        /// （对齐 Emby 核心 <c>ItemRefreshService.QueueRefresh</c> 的直构方式）。
        /// </summary>
        /// <param name="reScrape">true=FullRefresh+ReplaceAllMetadata 重刮；false=Default 重扫读 NFO。</param>
        /// <param name="recursive">库级刷新是否递归扫库（对齐 HTTP ?Recursive=true）。</param>
        /// <returns>刷新选项。</returns>
        private static MetadataRefreshOptions BuildRefreshOptions(bool reScrape, bool recursive)
        {
            var fileSystem = HostingHost.Resolve<IFileSystem>();
            var directoryService = new DirectoryService(fileSystem);
            var refreshOptions = new MetadataRefreshOptions(directoryService)
            {
                EnableRemoteContentProbe = false
            };

            // Recursive 是 4.10 才加入 MetadataRefreshOptions 的属性（4.8.5 编译期 SDK 没有），
            // 用反射在运行期设置：4.10 上生效（库级刷新递归扫库，等价 HTTP ?Recursive=true），
            // 4.8.5 上属性不存在则静默跳过。
            if (recursive)
            {
                TrySetRecursive(refreshOptions);
            }

            if (reScrape)
            {
                refreshOptions.MetadataRefreshMode = MetadataRefreshMode.FullRefresh;
                refreshOptions.ReplaceAllMetadata = true;
                refreshOptions.ForceSave = true;
            }
            else
            {
                refreshOptions.MetadataRefreshMode = MetadataRefreshMode.Default;
                refreshOptions.ReplaceAllMetadata = false;
                refreshOptions.ForceSave = false;
            }

            return refreshOptions;
        }

        /// <summary>运行期设置 <c>MetadataRefreshOptions.Recursive</c>（4.10 才有，反射兜底）。</summary>
        private static void TrySetRecursive(MetadataRefreshOptions options)
        {
            try
            {
                var prop = options.GetType().GetProperty("Recursive");
                if (prop != null && prop.CanWrite && prop.PropertyType == typeof(bool))
                {
                    prop.SetValue(options, true);
                }
            }
            catch (Exception)
            {
                // 属性不存在（4.8.5）或设置失败：不阻断刷新主链路
            }
        }

        /// <summary>回填调度：复用 <see cref="MediaInfoRestoreService.Trigger"/>，不重写回填管线。</summary>
        private void ScheduleRestore(long itemId, bool tree)
        {
            var restore = SingletonManager.Restore;
            if (restore == null)
            {
                return;
            }

            try
            {
                restore.Trigger(itemId, tree);
            }
            catch (Exception ex)
            {
                Error("LinkRefreshNotify: 回填调度失败 itemId={0}: {1}", itemId, ex.Message);
            }
        }

        /// <summary>
        /// 删除场景：找到该路径及其下所有条目（目录删除时），逐个只删条目、不碰磁盘。
        /// </summary>
        /// <param name="path">Emby 视角路径。</param>
        /// <returns>实际删除的条目数。</returns>
        private int DeleteEntry(string path)
        {
            if (_libraryManager == null || string.IsNullOrWhiteSpace(path))
            {
                return 0;
            }

            var targets = new List<BaseItem>();

            // 精确命中（strm/媒体文件/目录条目本身）。
            AddRange(targets, QueryItems(new InternalItemsQuery { Path = path }));

            // 目录型删除：追加 PathStartsWith 覆盖子项（文件路径无子项，天然为空）。
            AddRange(targets, QueryItems(new InternalItemsQuery { PathStartsWith = path.TrimEnd('/') + "/" }));

            var deleted = 0;
            foreach (var it in targets)
            {
                if (it == null)
                {
                    continue;
                }

                try
                {
                    _libraryManager.DeleteItem(it, RefreshResolver.BuildDeleteOptions());
                    deleted++;
                    Info("LinkRefreshNotify: 已删除条目 {0} ({1})", it.InternalId, it.Path);
                }
                catch (Exception ex)
                {
                    Error("LinkRefreshNotify: 删除条目失败 {0} ({1}): {2}", it.InternalId, it.Path, ex.Message);
                }
            }

            return deleted;
        }

        private BaseItem[] QueryItems(InternalItemsQuery query)
        {
            try
            {
                return _libraryManager.GetItemList(query);
            }
            catch (Exception ex)
            {
                Error("LinkRefreshNotify: 查询条目失败: {0}", ex.Message);
                return null;
            }
        }

        private void AddRange(List<BaseItem> target, BaseItem[] items)
        {
            if (items == null)
            {
                return;
            }

            foreach (var it in items)
            {
                if (it != null && !target.Contains(it))
                {
                    target.Add(it);
                }
            }
        }

        private BaseItem GetItemById(Guid guid)
        {
            try
            {
                return _libraryManager == null ? null : _libraryManager.GetItemById(guid);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string NormalizeAction(string action)
        {
            return string.IsNullOrWhiteSpace(action) ? null : action.Trim().ToLowerInvariant();
        }

        private void Info(string format, params object[] args)
        {
            try
            {
                if (_logger != null)
                {
                    _logger.Info(format, args);
                }
            }
            catch (Exception)
            {
            }
        }

        private void Warn(string format, params object[] args)
        {
            try
            {
                if (_logger != null)
                {
                    _logger.Warn(format, args);
                }
            }
            catch (Exception)
            {
            }
        }

        private void Error(string format, params object[] args)
        {
            try
            {
                if (_logger != null)
                {
                    _logger.Error(format, args);
                }
            }
            catch (Exception)
            {
            }
        }
    }
}
