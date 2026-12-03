using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Emby.Plugin.Link.Model;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Logging;

namespace Emby.Plugin.Link
{
    /// <summary>
    /// 媒体库事件助手：订阅 ILibraryManager 事件 -> 去抖队列 -> 批量推送到联动服务。
    /// 参考 danmu 插件 LibraryManagerEventsHelper 的队列模式。
    /// </summary>
    public class LibraryManagerEventsHelper : IDisposable
    {
        private readonly object _lock = new object();
        private readonly List<LinkItemDto> _queuedEvents = new List<LinkItemDto>();
        private readonly HashSet<string> _queuedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private readonly ILibraryManager _libraryManager;
        private readonly ILogger _logger;
        private readonly LinkPushService _pushService;

        private Timer _queueTimer;

        public LibraryManagerEventsHelper(ILibraryManager libraryManager, ILogManager logManager, LinkPushService pushService)
        {
            _libraryManager = libraryManager;
            _logger = logManager.GetLogger(GetType().ToString());
            _pushService = pushService;

            _libraryManager.ItemAdded += OnItemAdded;
            _libraryManager.ItemUpdated += OnItemUpdated;
            _libraryManager.ItemRemoved += OnItemRemoved;
        }

        private void OnItemAdded(object sender, ItemChangeEventArgs e)
        {
            Enqueue(e.Item, LinkEventType.Added);
        }

        private void OnItemUpdated(object sender, ItemChangeEventArgs e)
        {
            // 元数据刷新等造成的更新；与 Added 合并去抖，联动服务按 id 幂等处理
            Enqueue(e.Item, LinkEventType.Updated);
        }

        private void OnItemRemoved(object sender, ItemChangeEventArgs e)
        {
            Enqueue(e.Item, LinkEventType.Removed);
        }

        private void Enqueue(BaseItem item, LinkEventType eventType)
        {
            if (item == null) return;
            if (SingletonManager.SuppressEvents) return; // 联动服务下发刷新时抑制回环

            var config = Plugin.Instance?.Configuration;
            if (config == null) return;

            var typeName = item.GetType().Name;
            var isMovie = string.Equals(typeName, "Movie", StringComparison.OrdinalIgnoreCase);
            var isTv = typeName == "Series" || typeName == "Season" || typeName == "Episode";
            if (isMovie && !config.SyncMovies) return;
            if (isTv && !config.SyncEpisodes) return;
            // 仅同步真实媒体条目，忽略 Folder/UserView 等容器
            if (!isMovie && !isTv) return;

            var dto = new LinkItemDto
            {
                Id = item.Id.ToString("N"),
                Name = item.Name,
                Type = typeName,
                Path = item.Path,
                EventType = eventType.ToString()
            };

            var key = dto.Id + "|" + dto.EventType;
            lock (_lock)
            {
                if (!_queuedKeys.Add(key)) return; // 同条目同事件已在队列中

                _queuedEvents.Add(dto);
                if (_queueTimer == null)
                {
                    _queueTimer = new Timer(OnQueueTimerCallback, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                }

                var delay = TimeSpan.FromSeconds(Math.Max(1, config.DebounceSeconds));
                _queueTimer.Change(delay, Timeout.InfiniteTimeSpan);
            }
        }

        private async void OnQueueTimerCallback(object state)
        {
            List<LinkItemDto> batch;
            lock (_lock)
            {
                if (_queuedEvents.Count == 0) return;
                batch = _queuedEvents.ToList();
                _queuedEvents.Clear();
                _queuedKeys.Clear();
            }

            try
            {
                await _pushService.PushEventsAsync(batch, "event").ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.Error("Link: 推送事件批次失败: {0}", ex.Message);
            }
        }

        public void Dispose()
        {
            _libraryManager.ItemAdded -= OnItemAdded;
            _libraryManager.ItemUpdated -= OnItemUpdated;
            _libraryManager.ItemRemoved -= OnItemRemoved;
            _queueTimer?.Dispose();
        }
    }
}
