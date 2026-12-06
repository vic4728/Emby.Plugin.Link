using System.Collections.Generic;
using Emby.Plugin.Link.Media;
using MediaBrowser.Model.Entities;
using Xunit;

namespace Emby.Plugin.Link.Tests
{
    /// <summary>
    /// D-2 轨道类型规范化（<see cref="MediaStreamMapper.NormalizeStreamTypes"/>）用例集。
    ///
    /// 背景（真机 6016 实证）：插件 probe 模式构造 MediaInfoRequest 时未设 MediaType，
    /// 默认 DlnaProfileType.Audio(0) 使 Emby MediaProbeManager 判 isAudio=true，
    /// ProbeResultNormalizer 对音频文件的所有 video 流一律标 EmbeddedImage(4)——
    /// 主视频轨 hevc 落库成 EmbeddedImage。
    ///
    /// 用例矩阵（主理人指定的最小集合 + 边界）：
    ///   EmbeddedImage(hevc) → Video；
    ///   EmbeddedImage(mjpeg) → **保持不变**（封面口径与 Emby 原生一致，不做猜测）；
    ///   Video/Audio/Subtitle 正常流 → 原样通过；
    ///   空 codec / 未知 codec → 不动。
    /// </summary>
    public sealed class StreamTypeNormalizeTests
    {
        /// <summary>构造一条流。</summary>
        /// <param name="type">Emby 类型。</param>
        /// <param name="codec">codec 名。</param>
        /// <param name="index">轨道序号。</param>
        /// <returns>MediaStream。</returns>
        private static MediaStream Make(MediaStreamType type, string codec, int index)
        {
            return new MediaStream
            {
                Type = type,
                Codec = codec,
                Index = index
            };
        }

        /// <summary>
        /// 核心回归用例（真机 6016 五条流形态）：
        /// EmbeddedImage(hevc)/Audio/Subtitle/Subtitle/EmbeddedImage(mjpeg)
        /// → hevc 必须被纠成 Video，mjpeg 封面保持 EmbeddedImage，其余原样。
        /// </summary>
        [Fact]
        public void EmbeddedImageHevc_RemeappedToVideo_MjpegCoverKept()
        {
            var streams = new List<MediaStream>
            {
                Make(MediaStreamType.EmbeddedImage, "hevc", 0),
                Make(MediaStreamType.Audio, "dts", 1),
                Make(MediaStreamType.Subtitle, "PGSSUB", 2),
                Make(MediaStreamType.Subtitle, "PGSSUB", 3),
                Make(MediaStreamType.EmbeddedImage, "mjpeg", 4)
            };

            MediaStreamMapper.NormalizeStreamTypes(streams);

            Assert.Equal(MediaStreamType.Video, streams[0].Type); // 主视频轨被纠正
            Assert.Equal(MediaStreamType.Audio, streams[1].Type);
            Assert.Equal(MediaStreamType.Subtitle, streams[2].Type);
            Assert.Equal(MediaStreamType.Subtitle, streams[3].Type);
            Assert.Equal(MediaStreamType.EmbeddedImage, streams[4].Type); // 封面口径保持
        }

        /// <summary>已经是 Video 的视频流不受影响（幂等）。</summary>
        [Fact]
        public void VideoStreams_PassThrough_Unchanged()
        {
            var streams = new List<MediaStream>
            {
                Make(MediaStreamType.Video, "hevc", 0),
                Make(MediaStreamType.Video, "h264", 1),
                Make(MediaStreamType.Video, "av1", 2),
                Make(MediaStreamType.Video, "mjpeg", 3) // mjpeg 主轨：不猜测，保持
            };

            MediaStreamMapper.NormalizeStreamTypes(streams);

            Assert.Equal(MediaStreamType.Video, streams[0].Type);
            Assert.Equal(MediaStreamType.Video, streams[1].Type);
            Assert.Equal(MediaStreamType.Video, streams[2].Type);
            Assert.Equal(MediaStreamType.Video, streams[3].Type);
        }

        /// <summary>明确视频编码但 Type 错标成 Audio/Subtitle/Data → 一律纠成 Video。</summary>
        [Fact]
        public void DefiniteVideoCodec_WithWrongType_AlwaysRemappedToVideo()
        {
            var streams = new List<MediaStream>
            {
                Make(MediaStreamType.Audio, "hevc", 0),
                Make(MediaStreamType.Subtitle, "h264", 1),
                Make(MediaStreamType.Data, "av1", 2),
                Make(MediaStreamType.Unknown, "vp9", 3)
            };

            MediaStreamMapper.NormalizeStreamTypes(streams);

            Assert.Equal(MediaStreamType.Video, streams[0].Type);
            Assert.Equal(MediaStreamType.Video, streams[1].Type);
            Assert.Equal(MediaStreamType.Video, streams[2].Type);
            Assert.Equal(MediaStreamType.Video, streams[3].Type);
        }

        /// <summary>
        /// 图片 codec（mjpeg/png/gif/bmp/webp）无论 Type 是什么都不纠：
        /// 它们既可能是封面（EmbeddedImage 合法），也可能是 MotionJPEG/动画主轨，规范化不做猜测。
        /// </summary>
        [Fact]
        public void AmbiguousImageCodecs_NeverTouched()
        {
            var streams = new List<MediaStream>
            {
                Make(MediaStreamType.EmbeddedImage, "mjpeg", 0),
                Make(MediaStreamType.EmbeddedImage, "png", 1),
                Make(MediaStreamType.Video, "gif", 2),
                Make(MediaStreamType.Unknown, "bmp", 3),
                Make(MediaStreamType.EmbeddedImage, "webp", 4)
            };

            MediaStreamMapper.NormalizeStreamTypes(streams);

            Assert.Equal(MediaStreamType.EmbeddedImage, streams[0].Type);
            Assert.Equal(MediaStreamType.EmbeddedImage, streams[1].Type);
            Assert.Equal(MediaStreamType.Video, streams[2].Type);
            Assert.Equal(MediaStreamType.Unknown, streams[3].Type);
            Assert.Equal(MediaStreamType.EmbeddedImage, streams[4].Type);
        }

        /// <summary>音频/字幕/附件流即使 codec 为空也不受影响。</summary>
        [Fact]
        public void NonVideoStreams_WithEmptyCodec_Unchanged()
        {
            var streams = new List<MediaStream>
            {
                Make(MediaStreamType.Audio, null, 0),
                Make(MediaStreamType.Subtitle, string.Empty, 1),
                Make(MediaStreamType.Attachment, "  ", 2)
            };

            MediaStreamMapper.NormalizeStreamTypes(streams);

            Assert.Equal(MediaStreamType.Audio, streams[0].Type);
            Assert.Equal(MediaStreamType.Subtitle, streams[1].Type);
            Assert.Equal(MediaStreamType.Attachment, streams[2].Type);
        }

        /// <summary>null 列表 / 空列表 / 含 null 元素的列表都安全（null 元素跳过）。</summary>
        [Fact]
        public void NullAndEmptyInputs_AreSafe()
        {
            MediaStreamMapper.NormalizeStreamTypes(null);

            var empty = new List<MediaStream>();
            MediaStreamMapper.NormalizeStreamTypes(empty);
            Assert.Empty(empty);

            var withNull = new List<MediaStream>
            {
                null,
                Make(MediaStreamType.EmbeddedImage, "hevc", 1)
            };
            MediaStreamMapper.NormalizeStreamTypes(withNull);
            Assert.Null(withNull[0]);
            Assert.Equal(MediaStreamType.Video, withNull[1].Type);
        }

        /// <summary>codec 名大小写与首尾空白不敏感（ffprobe 输出习惯是小写，防御性允许脏输入）。</summary>
        [Fact]
        public void CodecComparison_IsCaseInsensitive_AndTrimmed()
        {
            Assert.True(MediaStreamMapper.IsDefiniteVideoCodec("HEVC"));
            Assert.True(MediaStreamMapper.IsDefiniteVideoCodec(" H264 "));
            Assert.True(MediaStreamMapper.IsDefiniteVideoCodec("Vp9"));
            Assert.False(MediaStreamMapper.IsDefiniteVideoCodec("mjpeg"));
            Assert.False(MediaStreamMapper.IsDefiniteVideoCodec("AAC"));
            Assert.False(MediaStreamMapper.IsDefiniteVideoCodec(null));
            Assert.False(MediaStreamMapper.IsDefiniteVideoCodec(string.Empty));
        }

        /// <summary> DescribeTypes 的类型前缀：同 codec 不同 Type 必须能从日志区分（D-2 排障诉求）。</summary>
        [Fact]
        public void DescribeTypes_ShowsTypePrefix_SoSameCodecsDifferByType()
        {
            var streams = new List<MediaStream>
            {
                Make(MediaStreamType.EmbeddedImage, "hevc", 0),
                Make(MediaStreamType.Audio, "dts", 1),
                Make(MediaStreamType.Subtitle, "PGSSUB", 2),
                Make(MediaStreamType.EmbeddedImage, "mjpeg", 3)
            };

            var text = MediaStreamMapper.DescribeTypes(streams);

            Assert.Equal("[i:hevc,a:dts,s:PGSSUB,i:mjpeg]", text);
        }

        /// <summary>规范化后的 DescribeTypes 与写入值一致（v:hevc 形态，防回归肉眼验证）。</summary>
        [Fact]
        public void DescribeTypes_AfterNormalize_ShowsVideoPrefix()
        {
            var streams = new List<MediaStream>
            {
                Make(MediaStreamType.EmbeddedImage, "hevc", 0)
            };
            MediaStreamMapper.NormalizeStreamTypes(streams);

            Assert.Equal("[v:hevc]", MediaStreamMapper.DescribeTypes(streams));
        }
    }
}
