using System.Text;

namespace Emby.Plugin.Link.ChineseSearch
{
    /// <summary>
    /// 查询/索引两侧共用的文本归一化：小写、去空白与标点、只保留 ASCII 字母数字与 CJK。
    /// 注意：普通归一化**不改动** <c>v</c>（否则英文原名 Avatar 会被破坏），
    /// 只有拼音通道才会把 <c>v</c> 当作 <c>ü</c> 折叠成 <c>u</c>。
    /// </summary>
    public static class TextNormalizer
    {
        /// <summary>
        /// 归一化一个查询串或索引键。
        /// </summary>
        /// <param name="text">原始文本。</param>
        /// <returns>归一化后的串（可能为空）。</returns>
        public static string Normalize(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return string.Empty;
            }

            var sb = new StringBuilder(text.Length);
            for (int i = 0; i < text.Length; i++)
            {
                var c = text[i];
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
                else if (c >= 0x4E00 && c <= 0x9FFF)
                {
                    sb.Append(c);
                }
                else if (c >= 0x3400 && c <= 0x4DBF)
                {
                    // CJK 扩展 A 区，罕见但少量片名里会出现
                    sb.Append(c);
                }
                else if (c == 'ü' || c == 'Ü')
                {
                    // 用户直接输入带分音符的 ü 时折叠为 u，与拼音表口径一致
                    sb.Append('u');
                }
            }

            return sb.ToString();
        }

        /// <summary>
        /// 把归一化后的串折叠成「拼音输入法口径」：<c>v</c> 视为 <c>ü</c>，即 <c>lv</c> → <c>lu</c>。
        /// 只在查拼音键时使用。
        /// </summary>
        /// <param name="normalized">已归一化的串。</param>
        /// <returns>拼音口径的串。</returns>
        public static string ToPinyinForm(string normalized)
        {
            if (string.IsNullOrEmpty(normalized) || normalized.IndexOf('v') < 0)
            {
                return normalized ?? string.Empty;
            }

            var sb = new StringBuilder(normalized.Length);
            foreach (var c in normalized)
            {
                sb.Append(c == 'v' ? 'u' : c);
            }

            return sb.ToString();
        }

        /// <summary>
        /// 归一化查询串，并同时给出「繁体转简体」后的形式；两者不同时都要参与检索。
        /// </summary>
        /// <param name="query">用户原始查询。</param>
        /// <param name="simplified">简体归一化形式。</param>
        /// <returns>原形归一化结果。</returns>
        public static string NormalizeQuery(string query, out string simplified)
        {
            var raw = Normalize(query);
            var simp = Normalize(PinyinTable.ToSimplified(raw));
            simplified = simp;
            return raw;
        }
    }
}
