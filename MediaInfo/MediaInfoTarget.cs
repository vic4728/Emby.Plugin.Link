using System;
using System.Collections.Generic;

namespace Emby.Plugin.Link.Media
{
    /// <summary>
    /// 媒体信息回填目标：<c>GET {VicetkUrl}/api/emby/mediaInfo?path=&lt;Emby 路径&gt;</c> 的响应。
    ///
    /// 三种模式（设计 §10.2，逐级降级不并试）：
    /// <list type="bullet">
    /// <item><c>probe</c>：只给挂载内真实文件路径，探测在 Emby 侧做（P1 主力）；</item>
    /// <item><c>cached</c>：轨道已在 VICETK 侧探好（P2，strm-only 库常用）；</item>
    /// <item><c>none</c>：都没有 → 交给 Emby 自己的 PlaybackInfo（P3）。<b>此时绝不许自己起 ffprobe</b>，
    /// 否则等于双倍占用 115 额度，而且两边结果可能不一致。</item>
    /// </list>
    ///
    /// JSON 契约（Go 侧 camelCase，与设计文档 §10.2 一字不差）：
    /// <code>
    /// { "mode": "probe",  "probePath": "/mnt/cloudnas/.../x.mkv", "libSyncMode": "dual" }
    /// { "mode": "cached", "mediaStreams": [ { "Type": "Video", "Codec": "hevc", ... } ],
    ///   "runTimeTicks": 1234567890, "totalBitrate": 20000000, "chapters": [] }
    /// { "mode": "none" }
    /// </code>
    /// </summary>
    public sealed class MediaInfoTarget
    {
        /// <summary>模式常量：挂载直探（Emby 侧 ffprobe）。</summary>
        public const string ModeProbe = "probe";

        /// <summary>模式常量：VICETK 已探测缓存。</summary>
        public const string ModeCached = "cached";

        /// <summary>模式常量：无可用数据，交给 Emby 自身。</summary>
        public const string ModeNone = "none";

        /// <summary>构造目标，默认 <see cref="ModeNone"/>（宁可不动，也不要误写）。</summary>
        public MediaInfoTarget()
        {
            Mode = ModeNone;
        }

        /// <summary>模式：probe / cached / none。空值按 none 处理。</summary>
        public string Mode { get; set; }

        /// <summary>
        /// 挂载内真实媒体文件的绝对路径（口径③）。
        /// <b>已经是 Emby 容器内可访问的路径，插件原样交给 IMediaProbeManager，不许再做任何换算</b>。
        /// </summary>
        public string ProbePath { get; set; }

        /// <summary>该条目归属库的同步模式（dual / strm302），仅用于日志与诊断。</summary>
        public string LibSyncMode { get; set; }

        /// <summary>cached 模式下的轨道列表。</summary>
        public List<LinkMediaStreamDto> MediaStreams { get; set; }

        /// <summary>条目时长（ticks，1 秒 = 10,000,000）。</summary>
        public long? RunTimeTicks { get; set; }

        /// <summary>条目总码率。</summary>
        public long? TotalBitrate { get; set; }

        /// <summary>章节（VICETK 明确给出时才写，否则不动 Emby 自己的章节）。</summary>
        public List<MediaChapterDto> Chapters { get; set; }

        /// <summary>诊断信息（VICETK 侧的说明，可为空）。</summary>
        public string Detail { get; set; }

        /// <summary>是否 probe 模式（大小写不敏感）。</summary>
        public bool IsProbe
        {
            get { return IsMode(ModeProbe); }
        }

        /// <summary>是否 cached 模式（大小写不敏感）。</summary>
        public bool IsCached
        {
            get { return IsMode(ModeCached); }
        }

        /// <summary>是否 none 模式（含 Mode 为空、以及其他未知取值）。</summary>
        public bool IsNone
        {
            get { return !IsProbe && !IsCached; }
        }

        private bool IsMode(string expected)
        {
            return string.Equals(Mode, expected, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>日志友好描述。</summary>
        /// <returns>形如 <c>probe(/mnt/cloudnas/…/x.mkv)</c> 或 <c>cached(3 条轨道)</c>。</returns>
        public override string ToString()
        {
            if (IsProbe)
            {
                return "probe(" + (ProbePath ?? "<空>") + ")";
            }

            if (IsCached)
            {
                var count = MediaStreams == null ? 0 : MediaStreams.Count;
                return "cached(" + count.ToString() + " 条轨道)";
            }

            return "none";
        }
    }

    /// <summary>章节 DTO（cached 模式可选返回）。</summary>
    public sealed class MediaChapterDto
    {
        /// <summary>章节起始位置（ticks）。</summary>
        public long StartPositionTicks { get; set; }

        /// <summary>章节名。</summary>
        public string Name { get; set; }

        /// <summary>章节序号（缺省按数组序）。</summary>
        public int? ChapterIndex { get; set; }
    }

    /// <summary>
    /// 轨道 DTO。**唯一定义处**：<c>LinkMediaInfoController</c> 的请求体与 VICETK 的 cached 响应共用同一份，
    /// 不许再复制第二份（漂移的表现是「ffprobe 直探的片有字幕、VICETK 缓存回填的片没字幕」，极难查）。
    ///
    /// <c>Type</c> 用字符串而非枚举，是为了让 VICETK 侧不受 Emby 枚举数值漂移影响；
    /// 解析在 <see cref="MediaStreamMapper"/> 里按名字进行，未知类型整条丢弃。
    /// </summary>
    public sealed class LinkMediaStreamDto
    {
        /// <summary>Video / Audio / Subtitle / EmbeddedImage / Data / Lyric。</summary>
        public string Type { get; set; }

        /// <summary>编解码器名（hevc / h264 / aac / dts / subrip / pgssub …）。</summary>
        public string Codec { get; set; }

        /// <summary>语言（ISO 639-1/2，如 zh / eng / chi）。</summary>
        public string Language { get; set; }

        /// <summary>轨道标题。</summary>
        public string Title { get; set; }

        /// <summary>展示标题（Emby 自己拼的那个，可空）。</summary>
        public string DisplayTitle { get; set; }

        /// <summary>轨道序号；缺省按数组序。</summary>
        public int? Index { get; set; }

        /// <summary>是否默认轨。</summary>
        public bool? IsDefault { get; set; }

        /// <summary>是否强制轨。</summary>
        public bool? IsForced { get; set; }

        /// <summary>是否外挂轨（外挂字幕文件）。</summary>
        public bool? IsExternal { get; set; }

        /// <summary>视频宽。</summary>
        public int? Width { get; set; }

        /// <summary>视频高。</summary>
        public int? Height { get; set; }

        /// <summary>宽高比（如 16:9）。</summary>
        public string AspectRatio { get; set; }

        /// <summary>码率。</summary>
        public int? BitRate { get; set; }

        /// <summary>声道数。</summary>
        public int? Channels { get; set; }

        /// <summary>采样率。</summary>
        public int? SampleRate { get; set; }

        /// <summary>色彩空间。</summary>
        public string ColorSpace { get; set; }

        /// <summary>传输特性。</summary>
        public string ColorTransfer { get; set; }

        /// <summary>色彩原色。</summary>
        public string ColorPrimaries { get; set; }

        /// <summary>外挂轨文件路径。</summary>
        public string Path { get; set; }

        /// <summary>编码等级。</summary>
        public int? Level { get; set; }

        /// <summary>编码 profile。</summary>
        public string Profile { get; set; }

        /// <summary>位深。</summary>
        public int? BitDepth { get; set; }

        /// <summary>平均帧率。</summary>
        public float? AverageFrameRate { get; set; }

        /// <summary>实时帧率。</summary>
        public float? RealFrameRate { get; set; }

        /// <summary>是否听障辅助轨。</summary>
        public bool? IsHearingImpaired { get; set; }

        /// <summary>备注。</summary>
        public string Comment { get; set; }
    }
}
