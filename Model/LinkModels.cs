using System.Collections.Generic;
using System.Runtime.Serialization;

namespace Emby.Plugin.Link.Model
{
    public enum LinkEventType
    {
        Added = 0,
        Updated = 1,
        Removed = 2,
        Reconcile = 3
    }

    [DataContract]
    public class LinkItemDto
    {
        [DataMember(Name = "id")]
        public string Id { get; set; }

        [DataMember(Name = "name")]
        public string Name { get; set; }

        [DataMember(Name = "type")]
        public string Type { get; set; }

        [DataMember(Name = "path")]
        public string Path { get; set; }

        [DataMember(Name = "eventType")]
        public string EventType { get; set; }
    }

    /// <summary>
    /// 出站事件批次：插件 -> 联动服务 POST /api/link/events
    /// </summary>
    [DataContract]
    public class LinkEventBatchDto
    {
        [DataMember(Name = "serverName")]
        public string ServerName { get; set; }

        [DataMember(Name = "batchType")]
        public string BatchType { get; set; }

        [DataMember(Name = "timestamp")]
        public string Timestamp { get; set; }

        [DataMember(Name = "events")]
        public List<LinkItemDto> Events { get; set; }
    }

    [DataContract]
    public class LinkLibraryDto
    {
        [DataMember(Name = "name")]
        public string Name { get; set; }

        [DataMember(Name = "collectionType")]
        public string CollectionType { get; set; }

        [DataMember(Name = "itemId")]
        public string ItemId { get; set; }

        [DataMember(Name = "locations")]
        public List<string> Locations { get; set; }
    }

    /// <summary>
    /// 入站响应：联动服务 -> 插件 /api/link/{command}
    /// </summary>
    [DataContract]
    public class LinkLibraryListDto
    {
        [DataMember(Name = "libraries")]
        public List<LinkLibraryDto> Libraries { get; set; }
    }
}
