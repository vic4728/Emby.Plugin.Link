using MediaBrowser.Model.Plugins;

namespace Emby.Plugin.Link.Configuration
{
    /// <summary>
    /// 插件配置。持久化为 XML（BasePluginConfiguration 契约）。
    /// </summary>
    public class PluginConfiguration : BasePluginConfiguration
    {
        public PluginConfiguration()
        {
            ServerUrl = string.Empty;
            ApiKey = string.Empty;
            EventToken = string.Empty;
            DebounceSeconds = 15;
            SyncMovies = true;
            SyncEpisodes = true;
        }

        /// <summary>
        /// 联动服务基地址，例如 http://192.168.1.10:5257
        /// </summary>
        public string ServerUrl { get; set; }

        /// <summary>
        /// 出站推送鉴权令牌，随请求头 X-Link-Token 发送给联动服务。
        /// </summary>
        public string ApiKey { get; set; }

        /// <summary>
        /// 入站回调鉴权令牌：联动服务调用本插件 /api/link/* 时必须携带。
        /// </summary>
        public string EventToken { get; set; }

        /// <summary>
        /// 事件去抖窗口（秒）。批量扫描产生的事件风暴会在此窗口内合并为一次推送。
        /// </summary>
        public int DebounceSeconds { get; set; }

        /// <summary>
        /// 是否同步电影类事件。
        /// </summary>
        public bool SyncMovies { get; set; }

        /// <summary>
        /// 是否同步剧集（Series/Season/Episode）事件。
        /// </summary>
        public bool SyncEpisodes { get; set; }
    }
}
