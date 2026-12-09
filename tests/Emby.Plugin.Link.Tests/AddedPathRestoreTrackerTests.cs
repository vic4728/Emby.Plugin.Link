using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Emby.Plugin.Link.Media;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using Xunit;

namespace Emby.Plugin.Link.Tests
{
    public class AddedPathRestoreTrackerTests
    {
        private static Movie Movie(long id, string path)
        {
            return new Movie { InternalId = id, Path = path };
        }

        [Fact]
        public async Task DelayedIngest_OnlySchedulesLeavesInsideOriginalPath()
        {
            var poll = 0;
            var ids = new List<long>();
            var count = await AddedPathRestoreTracker.RunAsync("/movies/new",
                path => ++poll == 1 ? new BaseItem[0] : new BaseItem[]
                {
                    Movie(1, "/movies/new/a.strm"), Movie(2, "/movies/old/b.strm"),
                    Movie(3, "/movies/new-other/c.strm"),
                    new Folder { InternalId = 4, Path = "/movies/new" }
                }, id => { ids.Add(id); return true; }, 3, TimeSpan.Zero, CancellationToken.None);
            Assert.Equal(1, count);
            Assert.Equal(new long[] { 1 }, ids);
            Assert.Equal(3, poll);
        }

        [Fact]
        public async Task DirectoryIngest_ContinuesWatchingForLaterEpisodesAndDeduplicates()
        {
            var poll = 0;
            var ids = new List<long>();
            var count = await AddedPathRestoreTracker.RunAsync("/tv/new",
                path => ++poll == 1
                    ? new BaseItem[] { new Episode { InternalId = 11, Path = "/tv/new/1.strm" } }
                    : new BaseItem[] { new Episode { InternalId = 11, Path = "/tv/new/1.strm" },
                        new Episode { InternalId = 12, Path = "/tv/new/2.strm" } },
                id => { ids.Add(id); return true; }, 3, TimeSpan.Zero, CancellationToken.None);
            Assert.Equal(2, count);
            Assert.Equal(new long[] { 11, 12 }, ids);
        }

        [Fact]
        public async Task ExactFile_DoesNotIncludeSiblingOrPrefixCollision()
        {
            var ids = new List<long>();
            await AddedPathRestoreTracker.RunAsync("/movies/a.strm", path => new[]
            {
                Movie(1, path), Movie(2, path + "2"), Movie(3, "/movies/b.strm")
            }, id => { ids.Add(id); return true; }, 1, TimeSpan.Zero, CancellationToken.None);
            Assert.Equal(new long[] { 1 }, ids);
        }

        [Fact]
        public async Task Timeout_DoesNotFallBackToLibrary()
        {
            var polls = 0;
            Assert.Equal(0, await AddedPathRestoreTracker.RunAsync("/movies/missing",
                path => { polls++; return null; }, id => throw new Exception("must not schedule"),
                3, TimeSpan.Zero, CancellationToken.None));
            Assert.Equal(3, polls);
        }

        [Fact]
        public async Task RejectedSchedule_IsRetried()
        {
            var calls = 0;
            Assert.Equal(1, await AddedPathRestoreTracker.RunAsync("/movies/new",
                path => new[] { Movie(1, path + "/a.strm") }, id => ++calls > 1,
                3, TimeSpan.Zero, CancellationToken.None));
            Assert.Equal(2, calls);
        }

        [Fact]
        public async Task PluginShutdown_CancelsWaiting()
        {
            using (var cts = new CancellationTokenSource())
            {
                var queries = 0;
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    AddedPathRestoreTracker.RunAsync("/movies/new", path =>
                    { queries++; cts.Cancel(); return new BaseItem[0]; }, id => true,
                    3, TimeSpan.FromSeconds(5), cts.Token));
                Assert.Equal(1, queries);
            }
        }
    }
}
