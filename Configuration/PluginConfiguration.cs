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
            EnableHarmonyPatches = true;
            AllowEmbyOnlineScrape = true;
            SuppressWindowSeconds = 5;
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

        /// <summary>
        /// 是否安装 Harmony 补丁（默认开）。关掉时插件退化为纯标准接口模式：
        /// 不加载 0Harmony、不拦截刷新意图，Emby 照常工作。
        /// </summary>
        public bool EnableHarmonyPatches { get; set; }

        /// <summary>
        /// 是否允许 Emby 内置刮削器联网（默认开）。
        /// 语义是「用户要保留 Emby 自带刮削能力」；本插件**从不改写刷新模式**，
        /// 这个开关只作为显式意图记录与 UI 可见项，供后续回填逻辑（T02+）参考。
        /// </summary>
        public bool AllowEmbyOnlineScrape { get; set; }

        /// <summary>
        /// 「写入抑制」窗口（秒，默认 5）：插件/VICETK 自己写 Emby 后，
        /// 这段时间内同一 item 的 ItemUpdated 不当成外部变更。
        /// 注意与「自触发刷新抑制」的 30s 是两个不同 TTL，不能合并。
        /// </summary>
        public int SuppressWindowSeconds { get; set; }
    }
}
