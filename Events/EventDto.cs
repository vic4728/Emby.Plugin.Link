using System;
using System.Collections.Generic;

namespace Emby.Plugin.Link.Events
{
    /// <summary>
    /// 事件来源判定结果（与 <c>MediaInfoRefreshGuard</c> 的判定输出对齐的字符串形态）。
    /// 契约（T03 规格 §4）：只有 <see cref="OriginUser"/> 与 <see cref="OriginSystem"/> 两种值会出站；
    /// <see cref="OriginSelf"/> / <see cref="OriginVicetk"/> 的事件在 relay 内被拦下进 pending。
    /// </summary>
    public static class EventOrigins
    {
        /// <summary>插件自己写的（抑制窗口内）。</summary>
        public const string OriginSelf = "Self";

        /// <summary>VICETK 写的（UA 命中排除表或显式批量窗口）。</summary>
        public const string OriginVicetk = "Vicetk";

        /// <summary>用户在 Emby 界面操作。</summary>
        public const string OriginUser = "User";

        /// <summary>Emby 自身（扫描/任务/ffprobe）。</summary>
        public const string OriginSystem = "System";

        /// <summary>无法判定。</summary>
        public const string OriginUnknown = "Unknown";
    }

    /// <summary>
    /// 出站事件 DTO：`POST {VicetkUrl}/api/emby/events` 的请求体。
    ///
    /// **字段名与 T03 规格 §4 逐字一致**（Go 侧 <c>link_events.go</c> 按此反序列化），
    /// 任何改名都是契约破坏 —— 改名前先跟 p0 对齐两侧。
    /// 时间一律 ISO 8601 UTC（Emby 自带 <c>IJsonSerializer</c> 对 DateTime 输出 ISO 8601）。
    /// </summary>
    public sealed class EventDto
    {
        /// <summary>构造空事件（序列化安全：集合字段非 null）。</summary>
        public EventDto()
        {
            Item = new EventItem();
            User = new EventUser();
            Session = new EventSession();
            Data = new EventData();
        }

        /// <summary>事件名（§2 全景表的 9 类名，如 playback.start / item.rate / metadata.update）。</summary>
        public string Event { get; set; }

        /// <summary>事件发生时刻（UTC）。</summary>
        public DateTime OccurredAt { get; set; }

        /// <summary>条目信息。</summary>
        public EventItem Item { get; set; }

        /// <summary>用户信息（可能为空对象）。</summary>
        public EventUser User { get; set; }

        /// <summary>会话信息（播放类才有值）。</summary>
        public EventSession Session { get; set; }

        /// <summary>事件附加数据。</summary>
        public EventData Data { get; set; }
    }

    /// <summary>契约的 item 子对象。</summary>
    public sealed class EventItem
    {
        /// <summary>Emby 对外 id（Guid N 格式 32 位十六进制小写）。</summary>
        public string Id { get; set; }

        /// <summary>插件内部 long id（Go 侧台账键）。</summary>
        public long InternalId { get; set; }

        /// <summary>条目类型名（Movie / Episode / Series / Season）。</summary>
        public string Type { get; set; }

        /// <summary>条目名。</summary>
        public string Name { get; set; }

        /// <summary>条目路径（Emby 视角）。</summary>
        public string Path { get; set; }

        /// <summary>所属剧集的对外 id（非剧集为空）。</summary>
        public string SeriesId { get; set; }

        /// <summary>季号（非剧集为 null）。</summary>
        public int? SeasonNumber { get; set; }

        /// <summary>集号（非剧集为 null）。</summary>
        public int? EpisodeNumber { get; set; }

        /// <summary>时长 ticks。</summary>
        public long? RunTimeTicks { get; set; }
    }

    /// <summary>契约的 user 子对象。</summary>
    public sealed class EventUser
    {
        /// <summary>用户对外 id。</summary>
        public string Id { get; set; }

        /// <summary>用户名。</summary>
        public string Name { get; set; }
    }

    /// <summary>契约的 session 子对象（播放类事件）。</summary>
    public sealed class EventSession
    {
        /// <summary>设备名（如 Living Room TV）。</summary>
        public string DeviceName { get; set; }

        /// <summary>客户端名（如 Emby Theater）。</summary>
        public string ClientName { get; set; }

        /// <summary>播放方式（DirectPlay / DirectStream / Transcode；小写输出）。</summary>
        public string PlayMethod { get; set; }
    }

    /// <summary>契约的 data 子对象（各事件按需填充，其余字段留默认值）。</summary>
    public sealed class EventData
    {
        /// <summary>构造空数据（集合非 null）。</summary>
        public EventData()
        {
            ImageTypes = new List<string>();
            RemovedItemIds = new List<string>();
        }

        /// <summary>播放进度 ticks（playback.* 类）。</summary>
        public long? PositionTicks { get; set; }

        /// <summary>是否完整看完（playback.stop）。</summary>
        public bool? PlayedToCompletion { get; set; }

        /// <summary>评分（item.rate；注意 Emby 评分是 0-10 制）。</summary>
        public double? Rating { get; set; }

        /// <summary>条目更新原因（metadata.update / image.update：MetadataEdit / MetadataDownload / ImageUpdate）。</summary>
        public string UpdateReason { get; set; }

        /// <summary>变更的图片类型列表（image.update）。</summary>
        public List<string> ImageTypes { get; set; }

        /// <summary>判源结果（WriteOrigin 字符串；出站只有 User / System 两种）。</summary>
        public string Origin { get; set; }

        /// <summary>从合集移除的条目 id 列表（collection.items.removed）。</summary>
        public List<string> RemovedItemIds { get; set; }
    }
}
