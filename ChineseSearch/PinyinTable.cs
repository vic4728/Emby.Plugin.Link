using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;

namespace Emby.Plugin.Link.ChineseSearch
{
    /// <summary>
    /// 内嵌拼音表 / 多音字异读表 / 繁简对照表的加载与查询。
    /// 全部数据都在程序集资源里，运行时不需要任何外部 dll 或数据文件，
    /// 因此可以在「插件只交付单个 dll」的约束下工作。
    /// </summary>
    public static class PinyinTable
    {
        // 注意：这里**不写死**完整清单名。因为合并进主插件后根命名空间会从
        // ChineseSearch 变成 Emby.Plugin.Link，清单名会跟着变成
        // Emby.Plugin.Link.ChineseSearch.Resources.py.txt。
        // 所以只按「后缀」匹配，兼容两种布局。
        private static readonly string[] PySuffixes = { ".Resources.py.txt", ".py.txt" };
        private static readonly string[] PolySuffixes = { ".Resources.poly.txt", ".poly.txt" };
        private static readonly string[] T2SSuffixes = { ".Resources.t2s.txt", ".t2s.txt" };

        private static readonly object LoadLock = new object();
        private static volatile bool _loaded;

        private static Dictionary<char, string> _py;
        private static Dictionary<char, string[]> _poly;
        private static Dictionary<char, char> _t2s;

        private static long _loadMilliseconds = -1;
        private static int _pyCount;
        private static int _polyCount;
        private static int _t2sCount;

        /// <summary>获取是否已完成加载。</summary>
        public static bool IsLoaded
        {
            get { return _loaded; }
        }

        /// <summary>获取上一次加载耗时（毫秒），未加载时为 -1。</summary>
        public static long LoadMilliseconds
        {
            get { return _loadMilliseconds; }
        }

        /// <summary>获取拼音表条目数。</summary>
        public static int PinyinCount
        {
            get { EnsureLoaded(); return _pyCount; }
        }

        /// <summary>获取多音字条目数。</summary>
        public static int PolyphoneCount
        {
            get { EnsureLoaded(); return _polyCount; }
        }

        /// <summary>获取繁简对照条目数。</summary>
        public static int T2SCount
        {
            get { EnsureLoaded(); return _t2sCount; }
        }

        /// <summary>
        /// 显式加载全部内嵌表。多次调用只真正执行一次；线程安全。
        /// </summary>
        public static void EnsureLoaded()
        {
            if (_loaded)
            {
                return;
            }

            lock (LoadLock)
            {
                if (_loaded)
                {
                    return;
                }

                var sw = System.Diagnostics.Stopwatch.StartNew();
                var asm = typeof(PinyinTable).GetTypeInfo().Assembly;

                var py = new Dictionary<char, string>(8192);
                var pyText = ReadResource(asm, PySuffixes);
                foreach (var entry in pyText.Split(','))
                {
                    if (entry.Length < 3)
                    {
                        continue;
                    }

                    int colon = entry.IndexOf(':');
                    if (colon != 1)
                    {
                        continue;
                    }

                    py[entry[0]] = entry.Substring(2);
                }

                var poly = new Dictionary<char, string[]>(2048);
                var polyText = ReadResource(asm, PolySuffixes);
                if (polyText.Length > 0)
                {
                    foreach (var entry in polyText.Split(','))
                    {
                        if (entry.Length < 3)
                        {
                            continue;
                        }

                        int colon = entry.IndexOf(':');
                        if (colon != 1)
                        {
                            continue;
                        }

                        poly[entry[0]] = entry.Substring(2).Split(' ');
                    }
                }

                var t2s = new Dictionary<char, char>(4096);
                var t2sText = ReadResource(asm, T2SSuffixes);
                if (t2sText.Length > 0)
                {
                    foreach (var entry in t2sText.Split(','))
                    {
                        if (entry.Length != 3 || entry[1] != ':')
                        {
                            continue;
                        }

                        t2s[entry[0]] = entry[2];
                    }
                }

                _py = py;
                _poly = poly;
                _t2s = t2s;
                _pyCount = py.Count;
                _polyCount = poly.Count;
                _t2sCount = t2s.Count;
                sw.Stop();
                _loadMilliseconds = sw.ElapsedMilliseconds;
                _loaded = true;
            }
        }

        /// <summary>
        /// 读取单个嵌入的拼音（无声调）。
        /// </summary>
        /// <param name="c">汉字。</param>
        /// <param name="pinyin">输出的无声调全拼；非汉字返回 false。</param>
        /// <returns>是否取到拼音。</returns>
        public static bool TryGetPinyin(char c, out string pinyin)
        {
            EnsureLoaded();
            return _py.TryGetValue(c, out pinyin);
        }

        /// <summary>
        /// 取某字的其它「音节级」异读（已去声调、已排除与首选读音相同者）。
        /// </summary>
        /// <param name="c">汉字。</param>
        /// <returns>异读数组，没有则返回空数组。</returns>
        public static string[] GetAlternateReadings(char c)
        {
            EnsureLoaded();
            string[] v;
            return _poly.TryGetValue(c, out v) ? v : EmptyStrings;
        }

        private static readonly string[] EmptyStrings = new string[0];

        /// <summary>
        /// 把整个字符串转成无声调全拼（非汉字字符保留为小写字母/数字，丢弃其它）。
        /// ü 统一写成 u，索引侧和查询侧规则一致。
        /// </summary>
        /// <param name="text">输入文本。</param>
        /// <returns>拼接后的全拼。</returns>
        public static string ToPinyin(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return string.Empty;
            }

            EnsureLoaded();
            var sb = new StringBuilder(text.Length * 4);
            foreach (var c in text)
            {
                string py;
                if (_py.TryGetValue(c, out py))
                {
                    sb.Append(py);
                    continue;
                }

                AppendAsciiAlnum(sb, c);
            }

            return sb.ToString();
        }

        /// <summary>
        /// 把整个字符串转成拼音首字母（汉字取首字母，英文数字原样保留）。
        /// </summary>
        /// <param name="text">输入文本。</param>
        /// <returns>首字母串。</returns>
        public static string ToInitials(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return string.Empty;
            }

            EnsureLoaded();
            var sb = new StringBuilder(text.Length * 2);
            foreach (var c in text)
            {
                string py;
                if (_py.TryGetValue(c, out py))
                {
                    if (py.Length > 0)
                    {
                        sb.Append(py[0]);
                    }

                    continue;
                }

                AppendAsciiAlnum(sb, c);
            }

            return sb.ToString();
        }

        /// <summary>
        /// 繁体转简体（逐字，查不到则原样保留）。
        /// </summary>
        /// <param name="text">输入文本。</param>
        /// <returns>简体形。</returns>
        public static string ToSimplified(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return string.Empty;
            }

            EnsureLoaded();
            var sb = new StringBuilder(text.Length);
            foreach (var c in text)
            {
                char s;
                sb.Append(_t2s.TryGetValue(c, out s) ? s : c);
            }

            return sb.ToString();
        }

        /// <summary>
        /// 生成「全拼」的变体列表：第一个是首选读音拼出的结果，后续是「只替换一个多音字」
        /// 得到的变体（不做跨字的笛卡尔积，避免键数量爆炸）。
        /// </summary>
        /// <param name="text">输入文本。</param>
        /// <param name="maxVariants">最多返回多少个变体（含主变体）。</param>
        /// <returns>去重后的全拼列表。</returns>
        public static List<string> ToPinyinVariants(string text, int maxVariants)
        {
            return BuildVariants(text, maxVariants, false);
        }

        /// <summary>
        /// 生成「首字母」的变体列表，规则同 <see cref="ToPinyinVariants"/>。
        /// </summary>
        /// <param name="text">输入文本。</param>
        /// <param name="maxVariants">最多返回多少个变体（含主变体）。</param>
        /// <returns>去重后的首字母列表。</returns>
        public static List<string> ToInitialsVariants(string text, int maxVariants)
        {
            return BuildVariants(text, maxVariants, true);
        }

        /// <summary>
        /// 变体生成的统一实现。先把每个字的音节缓存进数组，避免反复 ToPinyin(Substring) 造成的
        /// O(n²) 复杂度（这在 10 万条规模下曾是主要瓶颈）。
        /// </summary>
        /// <param name="text">输入文本。</param>
        /// <param name="maxVariants">最多变体数。</param>
        /// <param name="initialsOnly">true 表示生成首字母变体。</param>
        /// <returns>变体列表。</returns>
        private static List<string> BuildVariants(string text, int maxVariants, bool initialsOnly)
        {
            EnsureLoaded();
            var result = new List<string>(4);
            if (string.IsNullOrEmpty(text))
            {
                result.Add(string.Empty);
                return result;
            }

            int n = text.Length;
            var syll = new string[n];
            var alt = new string[n][];
            for (int i = 0; i < n; i++)
            {
                var c = text[i];
                string py;
                if (_py.TryGetValue(c, out py))
                {
                    syll[i] = initialsOnly ? (py.Length > 0 ? py.Substring(0, 1) : string.Empty) : py;
                    alt[i] = _poly.TryGetValue(c, out var alts) ? alts : null;
                }
                else
                {
                    var sb = new StringBuilder(1);
                    AppendAsciiAlnum(sb, c);
                    syll[i] = sb.ToString();
                    alt[i] = null;
                }
            }

            result.Add(Concat(syll, -1, null, initialsOnly));

            if (maxVariants <= 1)
            {
                return result;
            }

            for (int i = 0; i < n; i++)
            {
                var alts = alt[i];
                if (alts == null || alts.Length == 0)
                {
                    continue;
                }

                for (int a = 0; a < alts.Length; a++)
                {
                    if (result.Count >= maxVariants)
                    {
                        return result;
                    }

                    var v = Concat(syll, i, alts[a], initialsOnly);
                    if (!result.Contains(v))
                    {
                        result.Add(v);
                    }
                }
            }

            return result;
        }

        private static string Concat(string[] syll, int replaceAt, string replacement, bool initialsOnly)
        {
            var sb = new StringBuilder(syll.Length * 4);
            for (int i = 0; i < syll.Length; i++)
            {
                if (i == replaceAt)
                {
                    sb.Append(initialsOnly
                        ? (replacement.Length > 0 ? replacement.Substring(0, 1) : string.Empty)
                        : replacement);
                }
                else
                {
                    sb.Append(syll[i]);
                }
            }

            return sb.ToString();
        }

        private static void AppendAsciiAlnum(StringBuilder sb, char c)
        {
            if (c >= 'a' && c <= 'z')
            {
                sb.Append(c);
            }
            else if (c >= 'A' && c <= 'Z')
            {
                sb.Append((char)(c + 32));
            }
            else if (c >= '0' && c <= '9')
            {
                sb.Append(c);
            }
        }

        private static string ReadResource(Assembly asm, string[] suffixes)
        {
            var name = ResolveResourceName(asm, suffixes);
            using (var stream = asm.GetManifestResourceStream(name))
            {
                if (stream == null)
                {
                    throw new InvalidOperationException("缺少嵌入资源 " + suffixes[0]);
                }

                using (var reader = new StreamReader(stream, Encoding.UTF8))
                {
                    return reader.ReadToEnd().Trim();
                }
            }
        }

        /// <summary>
        /// 按后缀在当前程序集里找嵌入资源清单名。这样同一份源码无论根命名空间是
        /// <c>ChineseSearch</c> 还是 <c>Emby.Plugin.Link</c> 都能读到资源，
        /// 不需要 T06 去改代码里写死的清单名。
        /// </summary>
        /// <param name="asm">要搜索的程序集。</param>
        /// <param name="suffixes">候选后缀，按优先级排列。</param>
        /// <returns>清单名。</returns>
        public static string ResolveResourceName(Assembly asm, string[] suffixes)
        {
            var names = asm.GetManifestResourceNames();
            foreach (var suffix in suffixes)
            {
                foreach (var n in names)
                {
                    if (n.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                    {
                        return n;
                    }
                }
            }

            throw new InvalidOperationException(
                "在程序集 " + asm.GetName().Name + " 里找不到后缀为 " + string.Join(" / ", suffixes)
                + " 的嵌入资源。现有资源：" + string.Join(", ", names));
        }

        /// <summary>列出当前程序集里与本库相关的嵌入资源清单名，便于排查。</summary>
        /// <returns>清单名数组。</returns>
        public static string[] DescribeResources()
        {
            var asm = typeof(PinyinTable).GetTypeInfo().Assembly;
            var all = asm.GetManifestResourceNames();
            var mine = new List<string>();
            foreach (var n in all)
            {
                if (n.EndsWith(".py.txt", StringComparison.OrdinalIgnoreCase)
                    || n.EndsWith(".poly.txt", StringComparison.OrdinalIgnoreCase)
                    || n.EndsWith(".t2s.txt", StringComparison.OrdinalIgnoreCase))
                {
                    mine.Add(n);
                }
            }

            return mine.ToArray();
        }
    }
}
