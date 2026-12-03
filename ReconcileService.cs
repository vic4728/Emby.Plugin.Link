using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Emby.Plugin.Link.Model;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Tasks;

namespace Emby.Plugin.Link
{
    /// <summary>
    /// 全量对账服务：将媒体库完整快照推送到联动服务。
    /// 既作为 Emby 计划任务手动/定时触发，也支持联动服务通过 /api/link/reconcile 即时唤醒。
    /// </summary>
    public class ReconcileService : IScheduledTask
    {
        private readonly ILibraryManager _libraryManager;
        private readonly ILogger _logger;
        private readonly LinkPushService _pushService;

        public ReconcileService(ILibraryManager libraryManager, ILogManager logManager, LinkPushService pushService)
        {
            _libraryManager = libraryManager;
            _logger = logManager.GetLogger(GetType().ToString());
            _pushService = pushService;
            SingletonManager.Reconcile = this;
        }

        public string Key => "EmbyLinkReconcile";
        public string Name => "联动：推送媒体库全量快照";
        public string Description => "将媒体库中的全部电影与剧集条目推送到联动服务进行对账。";
        public string Category => "Link";

        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
        {
            // 默认不自动运行，由联动服务按需触发或用户手动执行
            return new List<TaskTriggerInfo>();
        }

        /// <summary>
        /// 供控制器即时调用（不阻塞 HTTP 响应）。
        /// </summary>
        public void TriggerAsync()
        {
            Task.Run(() => RunInternal(CancellationToken.None, new Progress<double>()));
        }

        public Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
        {
            return RunInternal(cancellationToken, progress);
        }

        private async Task RunInternal(CancellationToken cancellationToken, IProgress<double> progress)
        {
            await Task.Yield();

            progress.Report(0);
            _logger.Info("Link: 全量对账开始");

            SingletonManager.SuppressEvents = true;
            try
            {
                var items = _libraryManager.GetItemList(new InternalItemsQuery
                {
                    IncludeItemTypes = new[] { "Movie", "Series", "Season", "Episode" },
                    Recursive = true
                });

                var totalCount = items.Length;
                _logger.Info("Link: 对账条目数 {0}", totalCount);

                const int batchSize = 200;
                var batch = new List<LinkItemDto>(batchSize);
                for (var i = 0; i < totalCount; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var item = items[i];
                    batch.Add(ToDto(item));
                    if (batch.Count >= batchSize || i == totalCount - 1)
                    {
                        await _pushService.PushEventsAsync(batch.ToList(), "reconcile").ConfigureAwait(false);
                        batch.Clear();
                    }

                    progress.Report((double)(i + 1) / totalCount * 100);
                }

                _logger.Info("Link: 全量对账完成");
            }
            finally
            {
                SingletonManager.SuppressEvents = false;
                progress.Report(100);
            }
        }

        private static LinkItemDto ToDto(BaseItem item)
        {
            return new LinkItemDto
            {
                Id = item.Id.ToString("N"),
                Name = item.Name,
                Type = item.GetType().Name,
                Path = item.Path,
                EventType = LinkEventType.Reconcile.ToString()
            };
        }
    }
}
