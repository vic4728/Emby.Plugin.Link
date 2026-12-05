using System;

namespace Emby.Plugin.Link.ChineseSearch
{
    /// <summary>
    /// 一条可被检索的媒体条目。字段刻意保持扁平、无外部依赖，方便插件侧从 Emby 的
    /// <c>BaseItem</c> 直接映射过来。
    /// </summary>
    public sealed class SearchDoc
    {
        /// <summary>Emby 内部条目 Id。</summary>
        public long Id { get; set; }

        /// <summary>展示名（中文名优先，可能为英文）。</summary>
        public string Name { get; set; }

        /// <summary>原始标题（通常是英文原名）。</summary>
        public string OriginalTitle { get; set; }

        /// <summary>排序名，例如「流浪地球, The」。</summary>
        public string SortName { get; set; }

        /// <summary>条目类型，如 Movie / Series / Episode。</summary>
        public string Type { get; set; }

        /// <summary>社区评分，用于同分排序。</summary>
        public double? CommunityRating { get; set; }

        /// <summary>演员/相关人员姓名集合，可为空。</summary>
        public string[] PeopleNames { get; set; }

        /// <summary>
        /// 返回一个只带 Id 与 Name 的最小副本，仅用于测试与日志。
        /// </summary>
        /// <returns>字符串表示。</returns>
        public override string ToString()
        {
            return Id.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + (Name ?? string.Empty);
        }
    }

    /// <summary>
    /// 单条检索命中结果。
    /// </summary>
    public struct SearchHit : IEquatable<SearchHit>
    {
        /// <summary>命中的条目 Id。</summary>
        public long Id;

        /// <summary>得分，越大越相关。</summary>
        public int Score;

        /// <summary>初始化命中结果。</summary>
        /// <param name="id">条目 Id。</param>
        /// <param name="score">得分。</param>
        public SearchHit(long id, int score)
        {
            Id = id;
            Score = score;
        }

        /// <inheritdoc />
        public bool Equals(SearchHit other)
        {
            return Id == other.Id && Score == other.Score;
        }

        /// <inheritdoc />
        public override bool Equals(object obj)
        {
            return obj is SearchHit other && Equals(other);
        }

        /// <inheritdoc />
        public override int GetHashCode()
        {
            return (Id.GetHashCode() * 397) ^ Score;
        }

        /// <inheritdoc />
        public override string ToString()
        {
            return Id.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/" + Score;
        }
    }
}
