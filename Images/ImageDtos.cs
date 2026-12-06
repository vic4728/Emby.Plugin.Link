using System;
using System.Collections.Generic;

namespace Emby.Plugin.Link.Images
{
    /// <summary>图片候选（VICETK <c>/api/emby/images</c> 响应元素，规格 §3.2）。</summary>
    public sealed class ImageCandidateDto
    {
        /// <summary>图片类型（Primary/Backdrop/Logo/Thumb/Art/Disc/Banner）。</summary>
        public string Type { get; set; }

        /// <summary>图源 URL（TMDB 直链；Emby 侧显示走 /api/link/image 代理）。</summary>
        public string Url { get; set; }

        /// <summary>宽。</summary>
        public int Width { get; set; }

        /// <summary>高。</summary>
        public int Height { get; set; }

        /// <summary>语言（ISO 码；可为空）。</summary>
        public string Language { get; set; }

        /// <summary>相关度评分（VICETK 刮削器给的）。</summary>
        public double? Score { get; set; }

        /// <summary>投票数。</summary>
        public int? Votes { get; set; }

        /// <summary>社区评分（兼容 RemoteImageInfo.CommunityRating）。</summary>
        public double? CommunityRating { get; set; }

        /// <summary>来源标识（VICETK）。</summary>
        public string Provider { get; set; }
    }

    /// <summary>候选列表响应。</summary>
    public sealed class ImageCandidatesDto
    {
        /// <summary>构造（candidates 非 null，序列化安全）。</summary>
        public ImageCandidatesDto()
        {
            Candidates = new List<ImageCandidateDto>();
        }

        /// <summary>候选列表。</summary>
        public List<ImageCandidateDto> Candidates { get; set; }
    }

    /// <summary>
    /// 图片库策略（VICETK <c>/api/emby/imagePolicy</c> 响应，规格 §6.1）。
    /// </summary>
    public sealed class ImagePolicyDto
    {
        /// <summary>构造（集合非 null）。</summary>
        public ImagePolicyDto()
        {
            SupportedTypes = new List<string>();
            Rules = new List<ImageRuleDto>();
        }

        /// <summary>支持的图片类型。</summary>
        public List<string> SupportedTypes { get; set; }

        /// <summary>每类型规则（上限/最小宽）。</summary>
        public List<ImageRuleDto> Rules { get; set; }

        /// <summary>语言偏好（如 zh-CN）。</summary>
        public string Language { get; set; }

        /// <summary>
        /// 读取某类型的规则；缺失时回退内置默认（Primary=1 / Backdrop=3 / 其余=1）——
        /// 规格 §7 降级行为「策略不可用 ≠ 图片链路瘫痪」。
        /// </summary>
        /// <param name="typeName">类型名。</param>
        /// <returns>规则。</returns>
        public ImageRuleDto RuleFor(string typeName)
        {
            foreach (var rule in Rules)
            {
                if (rule != null && string.Equals(rule.Type, typeName, StringComparison.OrdinalIgnoreCase))
                {
                    return rule;
                }
            }

            // 内置默认（规格 §7 降级行为）
            var fallbackLimit = string.Equals(typeName, "Backdrop", StringComparison.OrdinalIgnoreCase) ? 3 : 1;
            return new ImageRuleDto { Type = typeName, Limit = fallbackLimit, MinWidth = 0 };
        }
    }

    /// <summary>单类型图片规则。</summary>
    public sealed class ImageRuleDto
    {
        /// <summary>类型名。</summary>
        public string Type { get; set; }

        /// <summary>上限（Backdrop 默认 3）。</summary>
        public int Limit { get; set; }

        /// <summary>最小宽（0 = 不限）。</summary>
        public int MinWidth { get; set; }
    }
}
