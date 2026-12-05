using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace Emby.Plugin.Link.ChineseSearch
{
    /// <summary>
    /// 中文搜索索引：为每条文档生成「原名 / 简体形 / 原名拼音 / 首字母 / 英文原名 / 排序名 /
    /// 演员名及其拼音首字母」等多路检索键，用「按标签分组的定长有序字符串数组 +
    /// 倒排 posting 数组」存储，支持前缀二分查找与中缀线性扫描。
    /// </summary>
    /// <remarks>
    /// 键的编码方式是「1 个字母的组标签 + 归一化后的内容」，例如：
    /// <c>n流浪地球</c>、<c>pliulangdiqiu</c>、<c>illdq</c>、<c>a吴京</c>。
    /// 因为整个数组按 Ordinal 排序，同一标签的所有键天然连续，前缀查询就是一次二分查找。
    /// </remarks>
    public sealed class ChineseSearchIndex
    {
        // ---- 组标签 ----
        private const char TagName = 'n';
        private const char TagNameSimp = 's';
        private const char TagOriginal = 'o';
        private const char TagSort = 'r';
        private const char TagPinyin = 'p';
        private const char TagInitials = 'i';
        private const char TagActorName = 'a';
        private const char TagActorPinyin = 'b';
        private const char TagActorInitials = 'c';

        // ---- 打分（题面要求的主干分值原样保留，附加类别插在中间） ----
        private const int ScoreNameExact = 1000;
        private const int ScoreNamePrefix = 800;
        private const int ScoreNameContains = 600;
        private const int ScoreNameSimpExact = 990;
        private const int ScoreNameSimpPrefix = 790;
        private const int ScoreNameSimpContains = 590;
        private const int ScoreOriginalExact = 720;
        private const int ScoreOriginalPrefix = 700;
        private const int ScoreOriginalContains = 650;
        private const int ScoreSortPrefix = 660;
        private const int ScoreSortContains = 640;
        private const int ScorePinyinPrefix = 500;
        private const int ScorePinyinExact = 510;
        private const int ScoreInitialsPrefix = 400;
        private const int ScoreActor = 300;

        /// <summary>多条键命中同一文档时取最高分。</summary>
        private const int ResultDefaultLimit = 50;

        private const int CacheCapacity = 500;
        private const long CacheTtlTicks = 2 * TimeSpan.TicksPerSecond;
        private const int MaxNameVariants = 4;
        private const int MaxPeopleVariants = 2;
        private const int OverlayCompactThreshold = 3000;

        private readonly ReaderWriterLockSlim _lock = new ReaderWriterLockSlim(LockRecursionPolicy.NoRecursion);

        // ---- 文档槽位（Rebuild 后紧凑；Upsert 追加在尾部） ----
        private List<SearchDoc> _docs = new List<SearchDoc>(0);
        private List<int> _nameLen = new List<int>(0);
        private List<double> _rating = new List<double>(0);
        private readonly Dictionary<long, int> _idToSlot = new Dictionary<long, int>();
        private readonly HashSet<int> _deadSlots = new HashSet<int>();
        private int _baseCount;

        // ---- 基础倒排结构（不可变，重建时整体替换） ----
        private string[] _keys = new string[0];
        private int[] _postStart = new int[0];
        private int[] _postCount = new int[0];
        private int[] _postArena = new int[0];

        // ---- 增量覆盖层 ----
        private readonly Dictionary<string, List<int>> _overlayKeys = new Dictionary<string, List<int>>(StringComparer.Ordinal);

        // ---- 结果缓存 ----
        private readonly Dictionary<string, CacheEntry> _cache = new Dictionary<string, CacheEntry>(StringComparer.Ordinal);

        private struct CacheEntry
        {
            public long ExpiresTicks;
            public SearchHit[] Hits;
        }

        /// <summary>获取当前索引中的文档数（不含已删除）。</summary>
        public int Count
        {
            get
            {
                _lock.EnterReadLock();
                try
                {
                    return _idToSlot.Count;
                }
                finally
                {
                    _lock.ExitReadLock();
                }
            }
        }

        /// <summary>获取基础结构中的唯一键数量。</summary>
        public int KeyCount
        {
            get
            {
                _lock.EnterReadLock();
                try
                {
                    return _keys.Length + _overlayKeys.Count;
                }
                finally
                {
                    _lock.ExitReadLock();
                }
            }
        }

        /// <summary>获取基础结构中的 posting 总数。</summary>
        public int PostingCount
        {
            get
            {
                _lock.EnterReadLock();
                try
                {
                    return _postArena.Length;
                }
                finally
                {
                    _lock.ExitReadLock();
                }
            }
        }

        /// <summary>上一次 Rebuild 的耗时分解，用于性能报告。</summary>
        public sealed class RebuildStats
        {
            /// <summary>生成全部检索键的耗时（毫秒）。</summary>
            public long KeyGenMs { get; set; }

            /// <summary>排序全部检索键的耗时（毫秒）。</summary>
            public long SortMs { get; set; }

            /// <summary>压缩成唯一键 + posting 段的耗时（毫秒）。</summary>
            public long CompressMs { get; set; }

            /// <summary>排序前的键/宿主总数。</summary>
            public int TotalKeys { get; set; }

            /// <summary>去重后的唯一键数。</summary>
            public int UniqueKeys { get; set; }
        }

        /// <summary>获取上一次 Rebuild 的耗时分解。</summary>
        public RebuildStats LastRebuild { get; private set; }

        /// <summary>
        /// 全量重建索引。会先把内嵌词表加载好。
        /// </summary>
        /// <remarks>
        /// 重活（生成键、排序、压缩）全部在锁外完成，最后只在写锁内做一次原子替换，
        /// 因此重建期间搜索不会被长时间阻塞，只是会看到旧快照。
        /// </remarks>
        /// <param name="docs">文档集合，可为任意可枚举对象。</param>
        public void Rebuild(IEnumerable<SearchDoc> docs)
        {
            if (docs == null)
            {
                throw new ArgumentNullException(nameof(docs));
            }

            PinyinTable.EnsureLoaded();
            var list = new List<SearchDoc>();
            foreach (var d in docs)
            {
                if (d != null)
                {
                    list.Add(d);
                }
            }

            var snapshot = BuildSnapshot(list);

            _lock.EnterWriteLock();
            try
            {
                ApplySnapshot(snapshot);
            }
            finally
            {
                _lock.ExitWriteLock();
            }
        }

        /// <summary>
        /// 增量新增或覆盖一条文档。
        /// </summary>
        /// <param name="doc">文档，Id 必须唯一标识一条条目。</param>
        public void Upsert(SearchDoc doc)
        {
            if (doc == null)
            {
                throw new ArgumentNullException(nameof(doc));
            }

            PinyinTable.EnsureLoaded();

            _lock.EnterWriteLock();
            try
            {
                int oldSlot;
                if (_idToSlot.TryGetValue(doc.Id, out oldSlot))
                {
                    _docs[oldSlot] = null;
                    _nameLen[oldSlot] = -1;
                    _deadSlots.Add(oldSlot);
                }

                int slot = _docs.Count;
                _docs.Add(doc);
                _nameLen.Add(doc.Name == null ? 0 : doc.Name.Length);
                _rating.Add(doc.CommunityRating ?? 0d);
                _idToSlot[doc.Id] = slot;

                if (slot < _baseCount)
                {
                    // 理论上不会发生（基础结构只覆盖 [0,_baseCount) 且那部分不会再被追加），
                    // 但保险起见把槽位标记成"仅走覆盖层"。
                    _deadSlots.Add(slot);
                }

                var keys = BuildKeys(doc);
                for (int i = 0; i < keys.Count; i++)
                {
                    List<int> posting;
                    if (!_overlayKeys.TryGetValue(keys[i], out posting))
                    {
                        posting = new List<int>(1);
                        _overlayKeys[keys[i]] = posting;
                    }

                    posting.Add(slot);
                }

                if (_overlayKeys.Count > OverlayCompactThreshold || _docs.Count > (_baseCount * 2) + 1024)
                {
                    RebuildInternal(CollectLiveDocs());
                }
                else
                {
                    _cache.Clear();
                }
            }
            finally
            {
                _lock.ExitWriteLock();
            }
        }

        /// <summary>
        /// 增量删除一条文档。
        /// </summary>
        /// <param name="id">文档 Id。</param>
        /// <returns>是否真的删掉了。</returns>
        public bool Remove(long id)
        {
            _lock.EnterWriteLock();
            try
            {
                int slot;
                if (!_idToSlot.TryGetValue(id, out slot))
                {
                    return false;
                }

                _idToSlot.Remove(id);
                _docs[slot] = null;
                _nameLen[slot] = -1;
                _deadSlots.Add(slot);
                _cache.Clear();
                return true;
            }
            finally
            {
                _lock.ExitWriteLock();
            }
        }

        /// <summary>
        /// 清空索引。
        /// </summary>
        public void Clear()
        {
            _lock.EnterWriteLock();
            try
            {
                RebuildInternal(new List<SearchDoc>());
                _docs.Clear();
                _nameLen.Clear();
                _rating.Clear();
                _idToSlot.Clear();
                _deadSlots.Clear();
                _baseCount = 0;
            }
            finally
            {
                _lock.ExitWriteLock();
            }
        }

        /// <summary>
        /// 检索。
        /// </summary>
        /// <param name="query">用户输入的查询串。</param>
        /// <param name="limit">最多返回条数，&lt;=0 时按 50 处理。</param>
        /// <returns>按得分降序的结果列表。</returns>
        public List<SearchHit> Search(string query, int limit)
        {
            if (limit <= 0)
            {
                limit = ResultDefaultLimit;
            }

            PinyinTable.EnsureLoaded();

            var raw = TextNormalizer.Normalize(query);
            if (raw.Length == 0)
            {
                return new List<SearchHit>(0);
            }

            string simp;
            var main = TextNormalizer.NormalizeQuery(query, out simp);
            if (main.Length == 0)
            {
                main = simp;
            }

            var cacheKey = main + "#" + simp + "#" + limit.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var now = DateTime.UtcNow.Ticks;

            _lock.EnterReadLock();
            try
            {
                CacheEntry entry;
                if (_cache.TryGetValue(cacheKey, out entry) && entry.ExpiresTicks > now)
                {
                    return new List<SearchHit>(entry.Hits);
                }
            }
            finally
            {
                _lock.ExitReadLock();
            }

            List<SearchHit> hits;
            _lock.EnterReadLock();
            try
            {
                hits = SearchCore(main, simp, limit);
            }
            finally
            {
                _lock.ExitReadLock();
            }

            _lock.EnterWriteLock();
            try
            {
                if (_cache.Count >= CacheCapacity)
                {
                    TrimCache(now);
                }

                _cache[cacheKey] = new CacheEntry
                {
                    ExpiresTicks = DateTime.UtcNow.Ticks + CacheTtlTicks,
                    Hits = hits.ToArray(),
                };
            }
            finally
            {
                _lock.ExitWriteLock();
            }

            return hits;
        }

        /// <summary>清空结果缓存（Rebuild / Upsert / Remove 会自动清）。</summary>
        public void ClearCache()
        {
            _lock.EnterWriteLock();
            try
            {
                _cache.Clear();
            }
            finally
            {
                _lock.ExitWriteLock();
            }
        }

        // ------------------------------------------------------------------
        // 内部实现
        // ------------------------------------------------------------------

        private void TrimCache(long now)
        {
            var dead = new List<string>();
            foreach (var kv in _cache)
            {
                if (kv.Value.ExpiresTicks <= now)
                {
                    dead.Add(kv.Key);
                }
            }

            foreach (var k in dead)
            {
                _cache.Remove(k);
            }

            if (_cache.Count >= CacheCapacity)
            {
                // 超上限且全部未过期：直接清空，避免维护 LRU 链表
                _cache.Clear();
            }
        }

        private List<SearchDoc> CollectLiveDocs()
        {
            var list = new List<SearchDoc>(_idToSlot.Count);
            for (int i = 0; i < _docs.Count; i++)
            {
                var d = _docs[i];
                if (d != null)
                {
                    list.Add(d);
                }
            }

            return list;
        }

        /// <summary>索引的一次完整快照，用于锁外构建 + 锁内原子替换。</summary>
        private sealed class Snapshot
        {
            public string[] Keys;
            public int[] PostStart;
            public int[] PostCount;
            public int[] PostArena;
            public List<SearchDoc> Docs;
            public List<int> NameLen;
            public List<double> Rating;
            public Dictionary<long, int> IdToSlot;
            public RebuildStats Stats;
        }

        /// <summary>
        /// 重建：把文档列表重新编号并生成全部倒排键。**不需要持有锁**。
        /// </summary>
        private Snapshot BuildSnapshot(List<SearchDoc> docs)
        {
            var stats = new RebuildStats();
            var clock = Stopwatch.StartNew();

            var newDocs = new List<SearchDoc>(docs.Count);
            var newNameLen = new List<int>(docs.Count);
            var newRating = new List<double>(docs.Count);
            for (int i = 0; i < docs.Count; i++)
            {
                var doc = docs[i];
                newDocs.Add(doc);
                newNameLen.Add(doc.Name == null ? 0 : doc.Name.Length);
                newRating.Add(doc.CommunityRating ?? 0d);
            }

            // 并行生成检索键：按块切分，每块各自收集，最后合并（避免锁竞争）
            int workers = Math.Max(1, Math.Min(Environment.ProcessorCount, 8));
            int chunk = Math.Max(512, docs.Count / Math.Max(1, workers * 4));
            int chunkCount = Math.Max(1, (docs.Count + chunk - 1) / chunk);

            var chunkKeys = new List<string>[chunkCount];
            var chunkOwners = new List<int>[chunkCount];

            if (chunkCount == 1)
            {
                var ks = new List<string>(docs.Count * 8);
                var os = new List<int>(docs.Count * 8);
                for (int i = 0; i < docs.Count; i++)
                {
                    EmitKeys(docs[i], i, ks, os);
                }

                chunkKeys[0] = ks;
                chunkOwners[0] = os;
            }
            else
            {
                System.Threading.Tasks.Parallel.For(0, chunkCount, c =>
                {
                    int from = c * chunk;
                    int to = Math.Min(docs.Count, from + chunk);
                    var ks = new List<string>(Math.Max(16, (to - from) * 8));
                    var os = new List<int>(Math.Max(16, (to - from) * 8));
                    for (int i = from; i < to; i++)
                    {
                        EmitKeys(docs[i], i, ks, os);
                    }

                    chunkKeys[c] = ks;
                    chunkOwners[c] = os;
                });
            }

            int total = 0;
            for (int c = 0; c < chunkCount; c++)
            {
                total += chunkKeys[c].Count;
            }

            var keyArray = new string[total];
            var ownerArray = new int[total];
            int at = 0;
            for (int c = 0; c < chunkCount; c++)
            {
                var ks = chunkKeys[c];
                var os = chunkOwners[c];
                ks.CopyTo(keyArray, at);
                os.CopyTo(ownerArray, at);
                at += ks.Count;
                chunkKeys[c] = null;
                chunkOwners[c] = null;
            }

            stats.KeyGenMs = clock.ElapsedMilliseconds;
            clock.Restart();

            stats.TotalKeys = keyArray.Length;
            Array.Sort(keyArray, ownerArray, StringComparer.Ordinal);

            stats.SortMs = clock.ElapsedMilliseconds;
            clock.Restart();

            // 压缩成唯一键 + posting 段
            var uniqueKeys = new List<string>(keyArray.Length);
            var start = new List<int>(keyArray.Length);
            var count = new List<int>(keyArray.Length);
            var arena = new List<int>(ownerArray.Length);

            int idx = 0;
            while (idx < keyArray.Length)
            {
                var k = keyArray[idx];
                int j = idx;
                while (j < keyArray.Length && string.Equals(keyArray[j], k, StringComparison.Ordinal))
                {
                    arena.Add(ownerArray[j]);
                    j++;
                }

                uniqueKeys.Add(k);
                start.Add(arena.Count - (j - idx));
                count.Add(j - idx);
                idx = j;
            }

            stats.CompressMs = clock.ElapsedMilliseconds;
            stats.UniqueKeys = uniqueKeys.Count;

            var idToSlot = new Dictionary<long, int>(newDocs.Count);
            for (int i = 0; i < newDocs.Count; i++)
            {
                idToSlot[newDocs[i].Id] = i;
            }

            return new Snapshot
            {
                Keys = uniqueKeys.ToArray(),
                PostStart = start.ToArray(),
                PostCount = count.ToArray(),
                PostArena = arena.ToArray(),
                Docs = newDocs,
                NameLen = newNameLen,
                Rating = newRating,
                IdToSlot = idToSlot,
                Stats = stats,
            };
        }

        private static void EmitKeys(SearchDoc doc, int slot, List<string> keys, List<int> owners)
        {
            var docKeys = BuildKeys(doc);
            for (int k = 0; k < docKeys.Count; k++)
            {
                keys.Add(docKeys[k]);
                owners.Add(slot);
            }
        }

        /// <summary>把快照原子替换进来。调用方需持有写锁。</summary>
        private void ApplySnapshot(Snapshot snapshot)
        {
            _keys = snapshot.Keys;
            _postStart = snapshot.PostStart;
            _postCount = snapshot.PostCount;
            _postArena = snapshot.PostArena;
            _docs = snapshot.Docs;
            _nameLen = snapshot.NameLen;
            _rating = snapshot.Rating;
            _baseCount = snapshot.Docs.Count;
            LastRebuild = snapshot.Stats;

            _idToSlot.Clear();
            foreach (var kv in snapshot.IdToSlot)
            {
                _idToSlot[kv.Key] = kv.Value;
            }

            _deadSlots.Clear();
            _overlayKeys.Clear();
            _cache.Clear();
        }

        /// <summary>原地重建（调用方已持写锁，用于增量阈值触发的压缩）。</summary>
        private void RebuildInternal(List<SearchDoc> docs)
        {
            ApplySnapshot(BuildSnapshot(docs));
        }

        /// <summary>为一条文档生成全部检索键。</summary>
        private static List<string> BuildKeys(SearchDoc doc)
        {
            var keys = new List<string>(12);

            var name = TextNormalizer.Normalize(doc.Name);
            var nameSimp = PinyinTable.ToSimplified(doc.Name);
            nameSimp = TextNormalizer.Normalize(nameSimp);

            AddKey(keys, TagName, name);
            if (nameSimp.Length > 0 && !string.Equals(nameSimp, name, StringComparison.Ordinal))
            {
                AddKey(keys, TagNameSimp, nameSimp);
            }

            var original = TextNormalizer.Normalize(doc.OriginalTitle);
            if (original.Length > 0 && !string.Equals(original, name, StringComparison.Ordinal))
            {
                AddKey(keys, TagOriginal, original);
            }

            var sort = TextNormalizer.Normalize(doc.SortName);
            if (sort.Length > 0 && !string.Equals(sort, name, StringComparison.Ordinal)
                && !string.Equals(sort, original, StringComparison.Ordinal))
            {
                AddKey(keys, TagSort, sort);
            }

            // 拼音键：原名（简繁两种写法都要，繁体片名也要能用拼音搜到）
            AddPinyinKeys(keys, doc.Name);
            if (!string.Equals(nameSimp, name, StringComparison.Ordinal) && nameSimp.Length > 0)
            {
                AddPinyinKeys(keys, nameSimp);
            }

            if (doc.PeopleNames != null)
            {
                for (int i = 0; i < doc.PeopleNames.Length; i++)
                {
                    var p = doc.PeopleNames[i];
                    var pn = TextNormalizer.Normalize(p);
                    AddKey(keys, TagActorName, pn);
                    if (pn.Length > 0)
                    {
                        var ps = TextNormalizer.Normalize(PinyinTable.ToSimplified(p));
                        if (!string.Equals(ps, pn, StringComparison.Ordinal))
                        {
                            AddKey(keys, TagActorName, ps);
                        }
                    }

                    var pv = PinyinTable.ToPinyinVariants(p, MaxPeopleVariants);
                    for (int v = 0; v < pv.Count; v++)
                    {
                        AddKey(keys, TagActorPinyin, TextNormalizer.Normalize(pv[v]));
                    }

                    var iv = PinyinTable.ToInitialsVariants(p, MaxPeopleVariants);
                    for (int v = 0; v < iv.Count; v++)
                    {
                        AddKey(keys, TagActorInitials, TextNormalizer.Normalize(iv[v]));
                    }
                }
            }

            return keys;
        }

        private static void AddPinyinKeys(List<string> keys, string text)
        {
            var pv = PinyinTable.ToPinyinVariants(text, MaxNameVariants);
            for (int i = 0; i < pv.Count; i++)
            {
                AddKey(keys, TagPinyin, TextNormalizer.Normalize(pv[i]));
            }

            var iv = PinyinTable.ToInitialsVariants(text, MaxNameVariants);
            for (int i = 0; i < iv.Count; i++)
            {
                AddKey(keys, TagInitials, TextNormalizer.Normalize(iv[i]));
            }
        }

        private static void AddKey(List<string> keys, char tag, string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length > 96)
            {
                return;
            }

            keys.Add(tag + value);
        }

        private List<SearchHit> SearchCore(string main, string simp, int limit)
        {
            var best = new Dictionary<int, int>(256);
            bool sameForm = string.Equals(main, simp, StringComparison.Ordinal);

            // 名称类分组：原名 / 简体形 / 英文原名 / 排序名
            CollectGroup(best, TagName, main, ScoreNameExact, ScoreNamePrefix, ScoreNameContains);
            if (!sameForm)
            {
                CollectGroup(best, TagName, simp, ScoreNameExact, ScoreNamePrefix, ScoreNameContains);
                CollectGroup(best, TagNameSimp, simp, ScoreNameSimpExact, ScoreNameSimpPrefix, ScoreNameSimpContains);
                CollectGroup(best, TagNameSimp, main, ScoreNameSimpExact, ScoreNameSimpPrefix, ScoreNameSimpContains);
            }
            else
            {
                CollectGroup(best, TagNameSimp, main, ScoreNameSimpExact, ScoreNameSimpPrefix, ScoreNameSimpContains);
            }

            CollectGroup(best, TagOriginal, main, ScoreOriginalExact, ScoreOriginalPrefix, ScoreOriginalContains);
            if (!sameForm)
            {
                CollectGroup(best, TagOriginal, simp, ScoreOriginalExact, ScoreOriginalPrefix, ScoreOriginalContains);
            }

            CollectGroup(best, TagSort, main, ScoreSortPrefix, ScoreSortPrefix, ScoreSortContains);

            // 拼音类分组
            var mainPy = TextNormalizer.ToPinyinForm(main);
            var simpPy = TextNormalizer.ToPinyinForm(simp);
            CollectGroup(best, TagPinyin, mainPy, ScorePinyinExact, ScorePinyinPrefix, -1);
            CollectGroup(best, TagInitials, mainPy, ScoreInitialsPrefix, ScoreInitialsPrefix, -1);
            if (!string.Equals(mainPy, simpPy, StringComparison.Ordinal))
            {
                CollectGroup(best, TagPinyin, simpPy, ScorePinyinExact, ScorePinyinPrefix, -1);
                CollectGroup(best, TagInitials, simpPy, ScoreInitialsPrefix, ScoreInitialsPrefix, -1);
            }

            // 演员分组
            CollectGroup(best, TagActorName, main, ScoreActor, ScoreActor, ScoreActor);
            if (!sameForm)
            {
                CollectGroup(best, TagActorName, simp, ScoreActor, ScoreActor, ScoreActor);
            }

            CollectGroup(best, TagActorPinyin, mainPy, ScoreActor, ScoreActor, -1);
            CollectGroup(best, TagActorInitials, mainPy, ScoreActor, ScoreActor, -1);

            // 覆盖层（增量写入、尚未并入基础结构的键）
            CollectOverlay(best, main, simp, mainPy, simpPy, sameForm);

            return BuildResult(best, limit);
        }

        private List<SearchHit> BuildResult(Dictionary<int, int> best, int limit)
        {
            var list = new List<KeyValuePair<int, int>>(best.Count);
            foreach (var kv in best)
            {
                if (kv.Key < 0 || kv.Key >= _docs.Count || _docs[kv.Key] == null || _deadSlots.Contains(kv.Key))
                {
                    continue;
                }

                list.Add(kv);
            }

            list.Sort(CompareCandidates);

            int take = Math.Min(limit, list.Count);
            var result = new List<SearchHit>(take);
            for (int i = 0; i < take; i++)
            {
                var slot = list[i].Key;
                result.Add(new SearchHit(_docs[slot].Id, list[i].Value));
            }

            return result;
        }

        private int CompareCandidates(KeyValuePair<int, int> a, KeyValuePair<int, int> b)
        {
            if (a.Value != b.Value)
            {
                return b.Value.CompareTo(a.Value);
            }

            int la = _nameLen[a.Key];
            int lb = _nameLen[b.Key];
            if (la != lb)
            {
                return la.CompareTo(lb);
            }

            int rc = _rating[b.Key].CompareTo(_rating[a.Key]);
            if (rc != 0)
            {
                return rc;
            }

            return _docs[a.Key].Id.CompareTo(_docs[b.Key].Id);
        }

        private void CollectOverlay(
            Dictionary<int, int> best, string main, string simp, string mainPy, string simpPy, bool sameForm)
        {
            if (_overlayKeys.Count == 0)
            {
                return;
            }

            foreach (var kv in _overlayKeys)
            {
                var key = kv.Key;
                if (key.Length < 2)
                {
                    continue;
                }

                int score = ScoreFor(key, main, simp, mainPy, simpPy, sameForm);
                if (score <= 0)
                {
                    continue;
                }

                var posting = kv.Value;
                for (int i = 0; i < posting.Count; i++)
                {
                    int slot = posting[i];
                    int existing;
                    if (!best.TryGetValue(slot, out existing) || score > existing)
                    {
                        best[slot] = score;
                    }
                }
            }
        }

        /// <summary>覆盖层的单键打分，规则必须与 <see cref="CollectGroup"/> 完全一致。</summary>
        private static int ScoreFor(
            string key, string main, string simp, string mainPy, string simpPy, bool sameForm)
        {
            char tag = key[0];
            var body = key.Substring(1);
            switch (tag)
            {
                case TagName:
                    return ScoreNameLike(body, main, ScoreNameExact, ScoreNamePrefix, ScoreNameContains);
                case TagNameSimp:
                    return ScoreNameLike(body, main, ScoreNameSimpExact, ScoreNameSimpPrefix, ScoreNameSimpContains);
                case TagOriginal:
                    return ScoreGeneric(body, main, ScoreOriginalExact, ScoreOriginalPrefix, ScoreOriginalContains);
                case TagSort:
                    return ScoreGeneric(body, main, ScoreSortPrefix, ScoreSortPrefix, ScoreSortContains);
                case TagPinyin:
                    return Pick(body, mainPy, simpPy, sameForm, ScorePinyinExact, ScorePinyinPrefix, -1);
                case TagInitials:
                    return Pick(body, mainPy, simpPy, sameForm, ScoreInitialsPrefix, ScoreInitialsPrefix, -1);
                case TagActorName:
                    if (string.Equals(body, main, StringComparison.Ordinal) && body.Length > 0)
                    {
                        return ScoreActor;
                    }

                    if (!sameForm && string.Equals(body, simp, StringComparison.Ordinal) && body.Length > 0)
                    {
                        return ScoreActor;
                    }

                    if (Prefix(body, main) || (!sameForm && Prefix(body, simp)))
                    {
                        return ScoreActor;
                    }

                    if (body.Length > main.Length && body.IndexOf(main, StringComparison.Ordinal) >= 0)
                    {
                        return ScoreActor;
                    }

                    return 0;
                case TagActorPinyin:
                case TagActorInitials:
                    return Prefix(body, mainPy) ? ScoreActor : 0;
                default:
                    return 0;
            }
        }

        private static int Pick(
            string body, string mainPy, string simpPy, bool sameForm, int exact, int prefix, int contains)
        {
            int a = ScoreGeneric(body, mainPy, exact, prefix, contains);
            if (sameForm)
            {
                return a;
            }

            return Math.Max(a, ScoreGeneric(body, simpPy, exact, prefix, contains));
        }

        private static int ScoreName(string body, string q)
        {
            return ScoreNameLike(body, q, ScoreNameExact, ScoreNamePrefix, ScoreNameContains);
        }

        private static int ScoreGeneric(string body, string q, int exact, int prefix, int contains)
        {
            if (body.Length == 0 || q.Length == 0)
            {
                return 0;
            }

            if (string.Equals(body, q, StringComparison.Ordinal))
            {
                return exact;
            }

            if (Prefix(body, q))
            {
                return prefix;
            }

            if (contains > 0 && body.IndexOf(q, StringComparison.Ordinal) >= 0)
            {
                return contains;
            }

            return 0;
        }

        private static int ScoreNameLike(string body, string q, int exact, int prefix, int contains)
        {
            return ScoreGeneric(body, q, exact, prefix, contains);
        }

        private static bool Prefix(string body, string q)
        {
            return body.Length >= q.Length && q.Length > 0
                && string.CompareOrdinal(body, 0, q, 0, q.Length) == 0;
        }

        /// <summary>在某个标签分组里做「完全相等 / 前缀 / 中缀」查询并累计得分。</summary>
        /// <param name="best">候选集，key=槽位，value=当前最高分。</param>
        /// <param name="tag">组标签。</param>
        /// <param name="q">归一化后的查询串。</param>
        /// <param name="exactScore">完全相等得分。</param>
        /// <param name="prefixScore">前缀得分。</param>
        /// <param name="containsScore">中缀得分，&lt;=0 表示不查中缀。</param>
        private void CollectGroup(
            Dictionary<int, int> best, char tag, string q, int exactScore, int prefixScore, int containsScore)
        {
            if (string.IsNullOrEmpty(q))
            {
                return;
            }

            var tagLower = tag.ToString();
            int lo = LowerBound(tagLower);
            int hi = LowerBound(((char)(tag + 1)).ToString());
            if (lo >= hi)
            {
                return;
            }

            // 前缀：二分定位后线性推进（同前缀的键在有序数组里连续）
            var prefixKey = tagLower + q;
            int p = LowerBound(prefixKey);
            while (p < hi)
            {
                var k = _keys[p];
                if (!Prefix(k, prefixKey))
                {
                    break;
                }

                AddPostings(best, p, k.Length == prefixKey.Length ? exactScore : prefixScore);
                p++;
            }

            // 中缀：扫描标签组。单字也要支持（「爱」「球」这类单字查询在中文里很常见）
            if (containsScore > 0)
            {
                for (int i = lo; i < hi; i++)
                {
                    var k = _keys[i];
                    if (k.Length <= q.Length)
                    {
                        continue;
                    }

                    if (k.IndexOf(q, 1, StringComparison.Ordinal) >= 0)
                    {
                        AddPostings(best, i, containsScore);
                    }
                }
            }
        }

        private void AddPostings(Dictionary<int, int> best, int keyIndex, int score)
        {
            int start = _postStart[keyIndex];
            int count = _postCount[keyIndex];
            for (int i = 0; i < count; i++)
            {
                int slot = _postArena[start + i];
                int existing;
                if (!best.TryGetValue(slot, out existing) || score > existing)
                {
                    best[slot] = score;
                }
            }
        }

        private int LowerBound(string key)
        {
            int lo = 0;
            int hi = _keys.Length;
            while (lo < hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                if (string.CompareOrdinal(_keys[mid], key) < 0)
                {
                    lo = mid + 1;
                }
                else
                {
                    hi = mid;
                }
            }

            return lo;
        }
    }
}
