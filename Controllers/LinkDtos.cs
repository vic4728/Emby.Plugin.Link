using System;
using System.Runtime.Serialization;

namespace Emby.Plugin.Link.Controllers
{
    [DataContract]
    public class LinkPingDto
    {
        [DataMember(Name = "status")]
        public string Status { get; set; }

        [DataMember(Name = "plugin")]
        public string Plugin { get; set; }

        [DataMember(Name = "version")]
        public string Version { get; set; }
    }

    [DataContract]
    public class LinkStatusDto
    {
        [DataMember(Name = "status")]
        public string Status { get; set; }

        [DataMember(Name = "itemId")]
        public string ItemId { get; set; }
    }
}
