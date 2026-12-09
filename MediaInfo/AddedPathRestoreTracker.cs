using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Emby.Plugin.Link.Refresh;
using MediaBrowser.Controller.Entities;

namespace Emby.Plugin.Link.Media
{
    /// <summary>新增路径等待入库：只调度路径内的叶子，不使用解析器的祖先回退。</summary>
    public static class AddedPathRestoreTracker
    {
        public static async Task<int> RunAsync(string path,
            Func<string, IEnumerable<BaseItem>> query, Func<long, bool> schedule,
            int attempts, TimeSpan interval, CancellationToken token)
        {
            var scheduled = new HashSet<long>();
            for (var attempt = 0; attempt < attempts; attempt++)
            {
                token.ThrowIfCancellationRequested();
                var items = query(path);
                if (items != null)
                {
                    foreach (var item in items)
                    {
                        token.ThrowIfCancellationRequested();
                        if (item == null || item.InternalId <= 0 ||
                            MediaInfoRestoreKindClassifier.Classify(item) != MediaInfoRestoreKind.Leaf ||
                            !RefreshResolver.IsPathUnder(item.Path, path) || scheduled.Contains(item.InternalId))
                        {
                            continue;
                        }

                        if (schedule(item.InternalId))
                        {
                            scheduled.Add(item.InternalId);
                        }
                    }
                }

                // 目录内的多个新分集可能分批入库；发现第一条后仍继续观察到窗口结束。
                if (attempt + 1 < attempts)
                {
                    await Task.Delay(interval, token).ConfigureAwait(false);
                }
            }

            return scheduled.Count;
        }
    }
}
