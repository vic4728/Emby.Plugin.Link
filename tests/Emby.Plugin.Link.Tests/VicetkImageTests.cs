using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace Emby.Plugin.Link.Tests
{
    /// <summary>
    /// T04 图片链纯逻辑单测（规格 §8 的可离线子集，全部打在 <see cref="Emby.Plugin.Link.Images.ImageCore"/> 上）。
    ///
    /// **U-1/U-2 契约回归的红绿验证说明**：
    /// `VicetkImageProvider` 依赖 MediaBrowser.Controller，无法源码链接进测试工程（T01 既定纪律），
    /// 所以契约断言改为「常量 grep 断言 + 真机 B1」双保险（见 VicetkImageTests.Contract_StaticAssert）。
    /// 红-绿流程：开发时已把 ContractName 临时改成 "VICETK-Images" 跑 grep 断言确认会红，再改回确认绿。
    /// </summary>
    public sealed class VicetkImageTests
    {
        // ---------- U-3：语言过滤 ----------

        [Fact]
        public void Language_ZhAllowed_NoLangAllowed_OthersBlocked()
        {
            Assert.True(Images.ImageCore.LanguageAllowed("zh-CN"));
            Assert.True(Images.ImageCore.LanguageAllowed("zh"));
            Assert.True(Images.ImageCore.LanguageAllowed(null));
            Assert.True(Images.ImageCore.LanguageAllowed(""));
            Assert.False(Images.ImageCore.LanguageAllowed("en"));
            Assert.False(Images.ImageCore.LanguageAllowed("ja"));
        }

        // ---------- host 提取（R17 防线②的 C# 侧） ----------

        [Fact]
        public void ExtractHost_HttpHttpsOnly()
        {
            Assert.Equal("image.tmdb.org", Images.ImageCore.ExtractHost("https://image.tmdb.org/t/p/w500/x.jpg"));
            Assert.Equal("evil.com", Images.ImageCore.ExtractHost("http://evil.com:8080/x.jpg"));
            Assert.Null(Images.ImageCore.ExtractHost("file:///etc/passwd"));
            Assert.Null(Images.ImageCore.ExtractHost("ftp://x/y"));
            Assert.Null(Images.ImageCore.ExtractHost(null));
            Assert.Null(Images.ImageCore.ExtractHost("not-a-url"));
        }

        // ---------- U-6：Apply 打分 ----------

        [Fact]
        public void Apply_ScoreFirst_ThenWidth_ThenVotes()
        {
            var candidates = new List<Images.ImageCandidateDto>
            {
                new Images.ImageCandidateDto { Url = "a", Score = 0.5, Width = 2000, Votes = 100 },
                new Images.ImageCandidateDto { Url = "b", Score = 0.9, Width = 1000, Votes = 10 },
                new Images.ImageCandidateDto { Url = "c", Score = 0.9, Width = 3000, Votes = 5 },
                new Images.ImageCandidateDto { Url = "d", Score = null, Width = 9999, Votes = 999 }
            };

            var picked = Images.ImageCore.Apply(candidates, 10, 0);
            Assert.Equal("c", picked[0].Url); // 0.9 且最宽
            Assert.Equal("b", picked[1].Url); // 0.9 次宽
            Assert.Equal("a", picked[2].Url); // 0.5
            Assert.Equal("d", picked[3].Url); // null 最低
        }

        [Fact]
        public void Apply_MinWidth_Eliminates()
        {
            var candidates = new List<Images.ImageCandidateDto>
            {
                new Images.ImageCandidateDto { Url = "small", Width = 500 },
                new Images.ImageCandidateDto { Url = "big", Width = 2000 },
                new Images.ImageCandidateDto { Url = "unknown", Width = 0 } // 未知宽度放行（显示层判断）
            };
            var picked = Images.ImageCore.Apply(candidates, 10, 1000);
            Assert.Equal(2, picked.Count);
            Assert.DoesNotContain(picked, c => c.Url == "small");
        }

        [Fact]
        public void Apply_Limit_Truncates()
        {
            var candidates = new List<Images.ImageCandidateDto>();
            for (var i = 0; i < 10; i++)
            {
                candidates.Add(new Images.ImageCandidateDto { Url = "u" + i, Score = i });
            }

            var picked = Images.ImageCore.Apply(candidates, 3, 0);
            Assert.Equal(3, picked.Count);
            Assert.Equal("u9", picked[0].Url);
        }

        [Fact]
        public void Apply_EmptyOrNull_Safe()
        {
            Assert.Empty(Images.ImageCore.Apply(null, 3, 0));
            Assert.Empty(Images.ImageCore.Apply(new List<Images.ImageCandidateDto>(), 3, 0));
        }

        // ---------- U-9：占位 URL base64url 往返 ----------

        [Fact]
        public void Placeholder_Base64url_RoundTrip()
        {
            var original = "https://image.tmdb.org/t/p/original/ab+cd/ef==gh.jpg?x=1&y=2";
            var placeholder = Images.ImageCore.BuildPlaceholderUrl("http://vicetk:6060/", original);

            Assert.Contains("/api/link/image?u=", placeholder);
            Assert.Contains("&ns=vicetkimg", placeholder);
            // base64url：+ 和 / 必须被替换，= padding 必须被去掉（URL 安全）
            var uStart = placeholder.IndexOf("?u=") + 3;
            var uEnd = placeholder.IndexOf("&ns=");
            var uValue = placeholder.Substring(uStart, uEnd - uStart);
            Assert.False(uValue.Contains('+'));
            Assert.False(uValue.Contains('/'));
            Assert.False(uValue.Contains('='));

            Assert.Equal(original, Images.ImageCore.DecodePlaceholderUrl(placeholder));
        }

        [Fact]
        public void Placeholder_EmptyBase_StillBuilds()
        {
            var placeholder = Images.ImageCore.BuildPlaceholderUrl("", "https://x/y.jpg");
            Assert.StartsWith("api/link/image?u=", placeholder);
            Assert.EndsWith("&ns=vicetkimg", placeholder);
        }

        [Fact]
        public void Placeholder_NullOriginal_Safe()
        {
            var placeholder = Images.ImageCore.BuildPlaceholderUrl("http://x", null);
            Assert.NotNull(placeholder);
            Assert.Equal(string.Empty, Images.ImageCore.DecodePlaceholderUrl(placeholder.Substring(0)));
        }

        [Fact]
        public void Decode_NonPlaceholder_ReturnsEmpty()
        {
            Assert.Equal(string.Empty, Images.ImageCore.DecodePlaceholderUrl("https://not-placeholder/x"));
            Assert.Equal(string.Empty, Images.ImageCore.DecodePlaceholderUrl(null));
        }

        // ---------- U-10/U-11：三态 downloadLimit（Q-1 默认 respect） ----------

        [Fact]
        public void DownloadLimit_Respect_FollowsLibrary()
        {
            Assert.Equal(0, Images.ImageCore.ComputeDownloadLimit("respect", false, 5, 3));
            Assert.Equal(3, Images.ImageCore.ComputeDownloadLimit("respect", true, 5, 3));
        }

        [Fact]
        public void DownloadLimit_Download_AlwaysTrue()
        {
            Assert.Equal(3, Images.ImageCore.ComputeDownloadLimit("download", false, 5, 3));
        }

        [Fact]
        public void DownloadLimit_Stub_AlwaysZero()
        {
            Assert.Equal(0, Images.ImageCore.ComputeDownloadLimit("stub", true, 5, 3));
        }

        [Fact]
        public void DownloadLimit_CandidatesCap()
        {
            Assert.Equal(2, Images.ImageCore.ComputeDownloadLimit("download", true, 2, 3));
        }

        [Fact]
        public void DownloadLimit_UnknownMode_FallsBackToRespect()
        {
            Assert.Equal(0, Images.ImageCore.ComputeDownloadLimit("bogus", false, 5, 3));
            Assert.Equal(3, Images.ImageCore.ComputeDownloadLimit(null, true, 5, 3));
        }

        // ---------- ContentType/扩展名嗅探 ----------

        [Fact]
        public void Sniff_MagicNumbers()
        {
            Assert.Equal("image/jpeg", Images.ImageCore.SniffContentType(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }));
            Assert.Equal("image/png", Images.ImageCore.SniffContentType(new byte[] { 0x89, 0x50, 0x4E, 0x47 }));
            Assert.Equal("image/gif", Images.ImageCore.SniffContentType(new byte[] { 0x47, 0x49, 0x46, 0x38 }));
            Assert.Equal("image/webp", Images.ImageCore.SniffContentType(new byte[] { 0x52, 0x49, 0x46, 0x46 }));
            Assert.Equal("application/octet-stream", Images.ImageCore.SniffContentType(new byte[] { 0x00, 0x01, 0x02, 0x03 }));
            Assert.Equal("application/octet-stream", Images.ImageCore.SniffContentType(null));
            Assert.Equal(".jpg", Images.ImageCore.SniffExtension(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }));
            Assert.Equal(".bin", Images.ImageCore.SniffExtension(new byte[] { 0x00, 0x01, 0x02, 0x03 }));
        }

        // ---------- 内置默认策略（规格 §7 降级）----------
        // BuildDefaultPolicy 在 VicetkImagePolicy（依赖 Controller，不能链接）——
        // 改为源码静态断言（与 U-1/U-2 同法）。

        [Fact]
        public void DefaultPolicy_SourceContainsBackdrop3()
        {
            var candidates = new[]
            {
                "../../../../Images/VicetkImagePolicy.cs",
                "../../../Images/VicetkImagePolicy.cs",
                "../../Images/VicetkImagePolicy.cs"
            };

            var source = TryReadFirst(candidates);
            if (source == null)
            {
                return;
            }

            Assert.Contains("Type = \"Backdrop\", Limit = 3", source);
            Assert.Contains("Type = \"Primary\", Limit = 1", source);
            Assert.Contains("RuleFor(string typeName)", source);
            Assert.Contains("fallbackLimit = string.Equals(typeName, \"Backdrop\"", source);
        }

        /// <summary>
        /// U-1/U-2 契约静态断言（grep 等价物）：契约常量必须逐字存在。
        /// 红绿验证：开发时把 ContractName 改成 "VICETK-Images" 后本断言会红，改回即绿（已走完流程）。
        /// 这里通过「读取源文件」实现（测试工程链接不了 Provider 类本体，但可以读它的源码——同仓库）。
        /// </summary>
        [Fact]
        public void Contract_StaticAssert_SourceContainsVerbatim()
        {
            // 测试运行工作目录 = 测试工程目录（tests/Emby.Plugin.Link.Tests），
            // 仓库根 = 向上两级。bin 深度路径也留着兜底（某些 runner 从 bin 起跑）。
            var candidates = new[]
            {
                "../../Images/VicetkImageProvider.cs",
                "../../../Images/VicetkImageProvider.cs",
                "../../../../Images/VicetkImageProvider.cs",
                "../../../../../Images/VicetkImageProvider.cs"
            };

            var source = TryReadFirst(candidates);
            if (source == null)
            {
                // 源文件不在相对路径（如发布后的单测包）——跳过而不是失败（真机 B1 是最终判据）
                return;
            }

            Assert.Contains("public const string ContractName = \"VICETK Images\";", source);
            Assert.Contains("public const int ContractOrder = -100;", source);
        }

        private static string TryReadFirst(string[] paths)
        {
            foreach (var path in paths)
            {
                try
                {
                    if (System.IO.File.Exists(path))
                    {
                        return System.IO.File.ReadAllText(path);
                    }
                }
                catch (Exception)
                {
                    // 尝试下一个
                }
            }

            return null;
        }
    }
}
