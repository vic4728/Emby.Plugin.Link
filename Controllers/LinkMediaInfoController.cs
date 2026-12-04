using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using MediaBrowser.Controller.Api;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Services;

namespace Emby.Plugin.Link.Controllers
{
    /// <summary>
    /// 媒体信息直写请求：VICETK 对挂载目录 ffprobe 后，把轨道信息推给插件直写 Emby 库。
    /// Body (JSON):
    /// {
    ///   "Path":  "/mnt/share1/电影/…/movie.strm",   // Emby 条目路径（strm），必填
    ///   "MediaStreams": [ { "Type": "Video", "Codec": "hevc", "Width": 1920, ... } ],
    ///   "RunTimeTicks": 123456789,                   // 可选
    ///   "TotalBitrate": 12345678                     // 可选
    /// }
    /// MediaStreams 元素字段与 Emby MediaStream DTO 对齐（camelCase 由序列化器适配）。
    /// </summary>
    [Route("/plugin/link/mediaInfo", "POST")]
    [Route("/api/link/mediaInfo", "POST")]
    public class LinkMediaInfoRequest : IReturn<LinkMediaInfoResponse>
    {
        public string Path { get; set; }
        public List<LinkMediaStreamDto> MediaStreams { get; set; }
        public long? RunTimeTicks { get; set; }
        public long? TotalBitrate { get; set; }
    }

    public class LinkMediaInfoResponse
    {
        public string Status { get; set; }
        public string ItemId { get; set; }
        public int StreamCount { get; set; }
        public string Detail { get; set; }
    }

    public class LinkMediaStreamDto
    {
        public string Type { get; set; }            // Video / Audio / Subtitle / EmbeddedImage / Data / Lyric
        public string Codec { get; set; }
        public string Language { get; set; }
        public string Title { get; set; }
        public string DisplayTitle { get; set; }
        public int? Index { get; set; }
        public bool? IsDefault { get; set; }
        public bool? IsForced { get; set; }
        public bool? IsExternal { get; set; }
        public int? Width { get; set; }
        public int? Height { get; set; }
        public string AspectRatio { get; set; }
        public int? BitRate { get; set; }
        public int? Channels { get; set; }
        public int? SampleRate { get; set; }
        public string ColorSpace { get; set; }
        public string ColorTransfer { get; set; }
        public string ColorPrimaries { get; set; }
        public string Path { get; set; }
        public int? Level { get; set; }
        public string Profile { get; set; }
        public int? BitDepth { get; set; }
        public float? AverageFrameRate { get; set; }
        public float? RealFrameRate { get; set; }
        public bool? IsHearingImpaired { get; set; }
        public string Comment { get; set; }
    }

    /// <summary>
    /// 媒体信息直写端点。与 Refresh/PlaybackInfo 不同：不触发 ffprobe，
    /// 直接把 VICETK 探测的轨道写进条目（IItemRepository.SaveMediaStreams，
    /// 与 Emby 内部 FFProbe 管线落库同一路径）。
    /// 写库后经 Item.UpdateToRepository 保存时长/码率等条目级字段并触发变更通知。
    /// </summary>
    public class LinkMediaInfoController : BaseApiService
    {
        private readonly ILibraryManager _libraryManager;
        private readonly ILogger _logger;

        public LinkMediaInfoController(ILibraryManager libraryManager, ILogManager logManager)
        {
            _libraryManager = libraryManager;
            _logger = logManager.GetLogger(GetType().ToString());
        }

        private void CheckToken()
        {
            var expected = Plugin.Instance?.Configuration?.EventToken;
            if (string.IsNullOrEmpty(expected)) return;

            var provided = Request.Headers["X-Link-Token"];
            if (string.IsNullOrEmpty(provided))
            {
                provided = Request.QueryString["token"];
            }

            if (!string.Equals(provided, expected, StringComparison.Ordinal))
            {
                throw new SecurityException("Link: 回调令牌校验失败");
            }
        }

        public object Post(LinkMediaInfoRequest request)
        {
            CheckToken();

            if (request == null || string.IsNullOrEmpty(request.Path))
            {
                throw new ResourceNotFoundException("缺少 Path（条目路径）");
            }

            var item = _libraryManager.FindByPath(request.Path, false);
            if (item == null)
            {
                // 容错：strm 路径可能在容器内大小写不同，退化用 GetItemById 失败时返回明确错误
                throw new ResourceNotFoundException(
                    "未找到条目: " + request.Path);
            }

            var streams = MapStreams(request.MediaStreams);
            if (streams.Count == 0)
            {
                throw new ResourceNotFoundException("MediaStreams 为空或无法解析");
            }

            var itemRepo = HostingHost.Resolve<IItemRepository>();
            if (itemRepo == null)
            {
                throw new ResourceNotFoundException("无法解析 IItemRepository");
            }

            // 1) 轨道落库（与 Emby ffprobe 管线同一路径）
            itemRepo.SaveMediaStreams(item.InternalId, streams, CancellationToken.None);

            // 2) 条目级字段（时长/码率）与视频宽高，随条目保存
            if (request.RunTimeTicks.HasValue)
            {
                item.RunTimeTicks = request.RunTimeTicks.Value;
            }
            if (request.TotalBitrate.HasValue)
            {
                item.TotalBitrate = (int)Math.Min(request.TotalBitrate.Value, int.MaxValue);
            }
            var video = streams.FirstOrDefault(s => s.Type == MediaStreamType.Video);
            if (video != null)
            {
                if (video.Width.HasValue) item.Width = video.Width.Value;
                if (video.Height.HasValue) item.Height = video.Height.Value;
            }
            item.UpdateToRepository(MediaBrowser.Controller.Library.ItemUpdateType.MetadataImport);

            _logger.Info("LinkMediaInfo: 已写入 {0} 条轨道到 {1} ({2})",
                streams.Count, item.Name, request.Path);

            return new LinkMediaInfoResponse
            {
                Status = "ok",
                ItemId = item.Id.ToString("N"),
                StreamCount = streams.Count,
                Detail = item.Name
            };
        }

        /// <summary>DTO → MediaStream（字符串枚举解析，忽略未知字段）。</summary>
        private static List<MediaStream> MapStreams(List<LinkMediaStreamDto> dtos)
        {
            var list = new List<MediaStream>();
            if (dtos == null) return list;

            foreach (var dto in dtos)
            {
                if (dto == null || string.IsNullOrEmpty(dto.Type)) continue;

                MediaStreamType type;
                if (!Enum.TryParse(dto.Type, true, out type)) continue;

                var s = new MediaStream
                {
                    Type = type,
                    Codec = NullIfEmpty(dto.Codec),
                    Language = NullIfEmpty(dto.Language),
                    Title = NullIfEmpty(dto.Title),
                    DisplayTitle = NullIfEmpty(dto.DisplayTitle),
                    Index = dto.Index ?? list.Count,
                    Profile = NullIfEmpty(dto.Profile)
                };

                if (dto.IsDefault.HasValue) s.IsDefault = dto.IsDefault.Value;
                if (dto.IsForced.HasValue) s.IsForced = dto.IsForced.Value;
                if (dto.IsExternal.HasValue) s.IsExternal = dto.IsExternal.Value;
                if (dto.IsHearingImpaired.HasValue) s.IsHearingImpaired = dto.IsHearingImpaired.Value;
                if (dto.Width.HasValue) s.Width = dto.Width.Value;
                if (dto.Height.HasValue) s.Height = dto.Height.Value;
                s.AspectRatio = NullIfEmpty(dto.AspectRatio);
                if (dto.BitRate.HasValue) s.BitRate = dto.BitRate.Value;
                if (dto.Channels.HasValue) s.Channels = dto.Channels.Value;
                if (dto.SampleRate.HasValue) s.SampleRate = dto.SampleRate.Value;
                if (dto.BitDepth.HasValue) s.BitDepth = dto.BitDepth.Value;
                if (dto.AverageFrameRate.HasValue) s.AverageFrameRate = dto.AverageFrameRate.Value;
                if (dto.RealFrameRate.HasValue) s.RealFrameRate = dto.RealFrameRate.Value;
                if (dto.Path != null) s.Path = dto.Path;

                s.ColorSpace = NullIfEmpty(dto.ColorSpace);
                s.ColorTransfer = NullIfEmpty(dto.ColorTransfer);
                s.ColorPrimaries = NullIfEmpty(dto.ColorPrimaries);
                s.Comment = NullIfEmpty(dto.Comment);

                list.Add(s);
            }
            return list;
        }

        private static string NullIfEmpty(string value)
        {
            return string.IsNullOrEmpty(value) ? null : value;
        }
    }
}
