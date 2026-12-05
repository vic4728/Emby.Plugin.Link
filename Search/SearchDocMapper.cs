using System;
using System.Collections.Generic;
using System.Threading;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Emby.Plugin.Link.ChineseSearch;

namespace Emby.Plugin.Link.Search
{
    /// <summary>
    /// <c>BaseItem</c> → <see cref="SearchDoc"/> 的映射器。纯静态、无状态。
    /// </summary>
    /// <remarks>
    /// Person **不进索引**：真机库 2451 条里 Person 占 2044（83%）全是噪声；
    /// 演员搜索走 <see cref="SearchDoc.PeopleNames"/>（每条文档最多带 4 个名字）。
    /// </remarks>
    public static class SearchDocMapper
    {
        /// <summary>每条文档带的最大人员名数量。演员通道只有 300 分档，4 个足够覆盖主演。</summary>
        private const int MaxPeople = 4;

        /// <summary>
        /// 把条目映射为检索文档。条目为 null 或无有效名称时返回 null（调用方跳过）。
        /// </summary>
        /// <param name="item">Emby 条目。</param>
        /// <param name="libraryManager">媒体库管理器（取演员名单用；null = 跳过演员通道）。</param>
        /// <returns>检索文档；不可检索时为 null。</returns>
        public static SearchDoc Map(BaseItem item, ILibraryManager libraryManager)
        {
            if (item == null)
            {
                return null;
            }

            var name = item.Name;
            if (string.IsNullOrWhiteSpace(name))
            {
                return null;
            }

            return new SearchDoc
            {
                Id = item.InternalId,
                Name = name,
                OriginalTitle = item.OriginalTitle,
                SortName = item.SortName,
                Type = item.GetType().Name,
                CommunityRating = item.CommunityRating,
                PeopleNames = ExtractPeople(item, libraryManager)
            };
        }

        /// <summary>全量重建期间人员查询的累计耗时（毫秒）。线程安全（Interlocked）。诊断「要不要批量查询」用。</summary>
        private static long _peopleQueryMilliseconds;

        /// <summary>全量重建期间人员查询的累计次数。</summary>
        private static long _peopleQueryCount;

        /// <summary>
        /// 读取并清零人员查询的耗时/次数统计（rebuild 结束时调用一次）。
        /// </summary>
        /// <returns>(总耗时毫秒, 查询次数)。</returns>
        public static (long Milliseconds, long Count) DrainPeopleQueryStats()
        {
            var ms = Interlocked.Exchange(ref _peopleQueryMilliseconds, 0);
            var count = Interlocked.Exchange(ref _peopleQueryCount, 0);
            return (ms, count);
        }

        /// <summary>
        /// 取条目的前 N 个人员名。
        /// <para>
        /// <b>BaseItem 没有 People 属性</b>——人员存在 <c>itemPeople2</c> 表里，读取入口是
        /// <c>ILibraryManager.GetItemPeople(BaseItem)</c>（内部判 SupportsPeople，
        /// 不支持就返回空列表，Movie/Series/Episode 支持）。查询一次是一次 SQLite 读，
        /// 每次耗时计入 <see cref="DrainPeopleQueryStats"/>：171 条全量 ≈ 171 次单主键点查，
        /// 累计耗时若仍 <5ms 就不值得批量化；超过 50ms 才考虑改 itemPeople2 一次批量。
        /// </para>
        /// </summary>
        /// <param name="item">Emby 条目。</param>
        /// <param name="libraryManager">媒体库管理器；null = 返回空数组。</param>
        /// <returns>非空名字数组（可能为空数组，绝不返回 null）。</returns>
        private static string[] ExtractPeople(BaseItem item, ILibraryManager libraryManager)
        {
            if (libraryManager == null)
            {
                return Array.Empty<string>();
            }

            System.Collections.Generic.List<PersonInfo> people;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                people = libraryManager.GetItemPeople(item);
            }
            catch
            {
                sw.Stop();
                Interlocked.Add(ref _peopleQueryMilliseconds, sw.ElapsedMilliseconds);
                Interlocked.Increment(ref _peopleQueryCount);
                return Array.Empty<string>();
            }

            sw.Stop();
            Interlocked.Add(ref _peopleQueryMilliseconds, sw.ElapsedMilliseconds);
            Interlocked.Increment(ref _peopleQueryCount);

            if (people == null || people.Count == 0)
            {
                return Array.Empty<string>();
            }

            var names = new List<string>(MaxPeople);
            for (var i = 0; i < people.Count && names.Count < MaxPeople; i++)
            {
                var personName = people[i] == null ? null : people[i].Name;
                if (!string.IsNullOrWhiteSpace(personName))
                {
                    names.Add(personName);
                }
            }

            return names.ToArray();
        }
    }
}
