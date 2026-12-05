using System;
using System.Collections.Generic;
using System.Text;
using MediaBrowser.Model.Entities;

namespace Emby.Plugin.Link.Media
{
    /// <summary>
    /// DTO ↔ <see cref="MediaStream"/> 的唯一映射处。
    ///
    /// **为什么必须只有一份**：控制器（外部推送 DTO）与回填服务（VICETK cached 响应）走的是同一个结构，
    /// 一旦复制第二份，漂移的表现是「ffprobe 直探的片有字幕、VICETK 缓存回填的片没字幕」——
    /// 两边代码看起来都正确，极难查。
    /// </summary>
    public static class MediaStreamMapper
    {
        /// <summary>
        /// DTO 列表 → <see cref="MediaStream"/> 列表。字符串枚举按名字解析（忽略大小写），
        /// 解析不出类型的条目**整条丢弃**（宁可少一条，也不写一条 Type=0 的垃圾）。
        /// </summary>
        /// <param name="dtos">来源列表，可为 null。</param>
        /// <returns>非 null 的列表（可能为空）。</returns>
        public static List<MediaStream> MapStreams(List<LinkMediaStreamDto> dtos)
        {
            var list = new List<MediaStream>();
            if (dtos == null)
            {
                return list;
            }

            foreach (var dto in dtos)
            {
                if (dto == null || string.IsNullOrEmpty(dto.Type))
                {
                    continue;
                }

                MediaStreamType type;
                if (!Enum.TryParse(dto.Type, true, out type))
                {
                    continue;
                }

                var stream = new MediaStream
                {
                    Type = type,
                    Codec = NullIfEmpty(dto.Codec),
                    Language = NullIfEmpty(dto.Language),
                    Title = NullIfEmpty(dto.Title),
                    DisplayTitle = NullIfEmpty(dto.DisplayTitle),
                    Index = dto.Index ?? list.Count,
                    Profile = NullIfEmpty(dto.Profile)
                };

                if (dto.IsDefault.HasValue) stream.IsDefault = dto.IsDefault.Value;
                if (dto.IsForced.HasValue) stream.IsForced = dto.IsForced.Value;
                if (dto.IsExternal.HasValue) stream.IsExternal = dto.IsExternal.Value;
                if (dto.IsHearingImpaired.HasValue) stream.IsHearingImpaired = dto.IsHearingImpaired.Value;
                if (dto.Width.HasValue) stream.Width = dto.Width.Value;
                if (dto.Height.HasValue) stream.Height = dto.Height.Value;
                if (dto.BitRate.HasValue) stream.BitRate = dto.BitRate.Value;
                if (dto.Channels.HasValue) stream.Channels = dto.Channels.Value;
                if (dto.SampleRate.HasValue) stream.SampleRate = dto.SampleRate.Value;
                if (dto.BitDepth.HasValue) stream.BitDepth = dto.BitDepth.Value;
                if (dto.AverageFrameRate.HasValue) stream.AverageFrameRate = dto.AverageFrameRate.Value;
                if (dto.RealFrameRate.HasValue) stream.RealFrameRate = dto.RealFrameRate.Value;

                stream.AspectRatio = NullIfEmpty(dto.AspectRatio);
                stream.ColorSpace = NullIfEmpty(dto.ColorSpace);
                stream.ColorTransfer = NullIfEmpty(dto.ColorTransfer);
                stream.ColorPrimaries = NullIfEmpty(dto.ColorPrimaries);
                stream.Comment = NullIfEmpty(dto.Comment);
                stream.Path = NullIfEmpty(dto.Path);

                list.Add(stream);
            }

            return list;
        }

        /// <summary>
        /// 归一化 <see cref="MediaStream.Index"/>：**唯一、且从 0 连续**。
        ///
        /// 为什么必须做：<c>MediaStreams2</c> 表的主键是 <c>(ItemId, StreamIndex)</c>，
        /// 重复 Index 会让 `SaveMediaStreams` 的批量插入**整批失败**（一条都写不进去），
        /// 而失败信息只是一句 SQLite 约束错误，没有任何线索指向「上游 DTO 给了重复 index」。
        ///
        /// 什么时候重编号：仅当出现「负数」或「重复」时，按**数组序**整体重编号为 <c>0..n-1</c>。
        /// 已经唯一且连续的列表原样保留（绝大多数情况）。
        ///
        /// **注意**：这里改的是**本次要写入的这一个列表**，不是设计里明确否决的「新旧流合并 + 重排 Index」。
        /// 合并重排的坑（外挂字幕抢占、与 `DropConflictingExternalStreams` 交互）比收益大，
        /// 我们不做 —— 少流的情况由 H15 直接「不写」，等价于「维持 Emby 自己的探测结果」。
        /// </summary>
        /// <param name="streams">待写入的轨道列表，可为 null（null 直接返回）。</param>
        public static void NormalizeIndexes(List<MediaStream> streams)
        {
            if (streams == null || streams.Count == 0)
            {
                return;
            }

            var seen = new HashSet<int>();
            var broken = false;
            foreach (var stream in streams)
            {
                if (stream == null)
                {
                    broken = true;
                    break;
                }

                if (stream.Index < 0 || !seen.Add(stream.Index))
                {
                    broken = true;
                    break;
                }
            }

            if (!broken)
            {
                // 再看一眼连续性：0,1,2 这种才算连续；0,2 属于「唯一但不连续」，也重排（成本为零且更好读）。
                var expected = 0;
                foreach (var stream in streams)
                {
                    if (stream != null && stream.Index != expected)
                    {
                        broken = true;
                        break;
                    }

                    expected++;
                }
            }

            if (!broken)
            {
                return;
            }

            for (var i = 0; i < streams.Count; i++)
            {
                var stream = streams[i];
                if (stream != null)
                {
                    stream.Index = i;
                }
            }
        }

        /// <summary>
        /// 轨道 → 日志用的简短类型/编码分布，形如 <c>[hevc,dts,PGSSUB,PGSSUB]</c>。
        ///
        /// H15 的告警必须打出两边分布：只有 <c>old=4 new=2</c> 这种纯数字，无法判断丢的是不是字幕轨，
        /// 事后根本查不出来（这正是 R33 描述的那个「用户只会说字幕丢了」的场景）。
        /// </summary>
        /// <param name="streams">轨道列表，可为 null。</param>
        /// <returns>形如 <c>[hevc,dts]</c> 的字符串；空列表返回 <c>[]</c>。</returns>
        public static string DescribeTypes(IEnumerable<MediaStream> streams)
        {
            var builder = new StringBuilder();
            builder.Append('[');
            if (streams != null)
            {
                var first = true;
                foreach (var stream in streams)
                {
                    if (!first)
                    {
                        builder.Append(',');
                    }

                    first = false;
                    if (stream == null)
                    {
                        builder.Append('?');
                        continue;
                    }

                    builder.Append(string.IsNullOrEmpty(stream.Codec)
                        ? stream.Type.ToString()
                        : stream.Codec);
                }
            }

            builder.Append(']');
            return builder.ToString();
        }

        /// <summary>空串 → null（Emby 库里空串与 null 语义不同，空串会污染「语言未知」判断）。</summary>
        /// <param name="value">原始值。</param>
        /// <returns>去空白后的值或 null。</returns>
        private static string NullIfEmpty(string value)
        {
            return string.IsNullOrEmpty(value) ? null : value;
        }
    }
}
