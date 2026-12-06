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
            VicetkUrl = string.Empty;
            VicetkToken = string.Empty;
            RestoreDelayEpisodeSeconds = 3;
            RestoreDelayRootSeconds = 12;
            RestoreConcurrency = 4;
            AllowStreamDowngrade = false;
            EnableChineseSearch = true;
            ChineseSearchMaxResults = 200;
            EnableEventRelay = true;
            EnableEventRelayAdvanced = false;
            PlaybackRateLimitPerItem = 1;
            EventQueueMax = 2000;
            ManualEditUaIgnore = "python-requests,python-urllib,ETK,VICETK,Go-http-client";
            EventRetryInitialMs = 2000;
            EnableImageProvider = true;
            ImageDownloadMode = "respect";
            ImageProxyAllowedHosts = "image.tmdb.org,assets.fanart.tv,doubanio.com";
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

        /// <summary>
        /// VICETK 媒体信息接口基地址（T02 回填通道专用），例如 http://192.168.1.10:5257。
        /// **留空 = 整个自动回填功能静默禁用**（单库、未部署 VICETK 的用户零感知，不会打任何 Warning）。
        /// 刻意与 <see cref="ServerUrl"/>（事件推送通道）分开：两条链路的令牌与地址可能不同，
        /// 而且回填必须能被单独关掉而不影响事件推送。
        /// </summary>
        public string VicetkUrl { get; set; }

        /// <summary>
        /// VICETK 媒体信息接口令牌（随 X-Link-Token 头发送）。留空则不发送该头。
        /// </summary>
        public string VicetkToken { get; set; }

        /// <summary>
        /// 电影/分集回填延迟（秒，默认 3）。**这是唯一有现场验证的数字，不要随手改小。**
        /// 语义：Emby 刷分集时会「清流 → ffprobe（strm 直链即使超时，3s 内也会落一个空结果）→ 落库」，
        /// 3s 是「轨道已写（哪怕是空的）但还没被下一次刷新覆盖」的窗口。早了被覆盖，晚了用户已看到「无媒体信息」。
        /// </summary>
        public int RestoreDelayEpisodeSeconds { get; set; }

        /// <summary>
        /// 剧集根（Series）/季（Season）/合集（BoxSet）回填延迟（秒，默认 12）。
        /// 根级刷新是递归的，会向下带一串子项、各走一遍 ffprobe，12s 是串行探完一季的典型耗时。
        /// </summary>
        public int RestoreDelayRootSeconds { get; set; }

        /// <summary>
        /// 回填并发槽数（默认 4）。CD2/rclone 挂载的并发甜点是 4 路，再高互相抢带宽反而更慢。
        /// 改这个值只在服务启动时生效（需要重启 Emby）。
        /// </summary>
        public int RestoreConcurrency { get; set; }

        /// <summary>
        /// 是否允许「用更少的流覆盖更多的流」（默认 **false**，H15 覆盖保护）。
        ///
        /// 背景：<c>SaveMediaStreams</c> 是覆盖语义，我们推 2 条会把 Emby 自己探到的 4 条
        /// （含两条 PGSSUB 字幕）静默吃掉，用户在客户端直接选不到字幕且无任何报错。
        /// 所以默认**不写**（等价于「维持 Emby 自己的探测结果」，不比合并差）。
        ///
        /// 注意：这个开关**只在「流数下降」那一行被读取**；其余四种情况无论开不开动作完全一致，
        /// 勾上不代表「用探测结果覆盖一切」。
        /// </summary>
        public bool AllowStreamDowngrade { get; set; }

        /// <summary>
        /// 启用中文搜索增强（默认开）。
        ///
        /// 支持拼音全拼/首字母（liulangdiqiu / lldq）、繁体搜简体（權力 → 权力的游戏）、
        /// 演员名搜索，并按相关性排序（IdsOrder，分页全局正确）。
        /// 关闭后使用 Emby 原生搜索（FTS5 前缀匹配，中文中缀/拼音/繁体都搜不到）。
        ///
        /// **与 <see cref="EnableHarmonyPatches"/> 是两个独立开关**，互不牵连：
        /// 本开关只控制中文搜索 11 点补丁；刷新意图补丁由 EnableHarmonyPatches 控制。
        /// </summary>
        public bool EnableChineseSearch { get; set; }

        /// <summary>
        /// 搜索结果上限（每次搜索注入给 Emby 的 Id 数上限，默认 200）。
        /// 真实库 171 条可索引文档远低于此值；这是防御「未来库变大后注入过长 ItemIds」的硬上限，
        /// 一般无需调整。
        /// </summary>
        public int ChineseSearchMaxResults { get; set; }

        /// <summary>
        /// 上报播放与评分事件（T03 规格 §3，默认开）。
        /// 播放开始/暂停/看完/评分 → VICETK 记录观看历史。
        /// 关闭后 VICETK 的「继续观看/最近播放」不再更新。
        /// </summary>
        public bool EnableEventRelay { get; set; }

        /// <summary>
        /// 上报元数据/图片/权限/合集变更（T03 规格 §3，默认 **关**，裁决 E-1）。
        /// 默认关闭：VICETK 尚未消费这四类事件，开启只会产生无意义的网络请求。
        /// 等 VICETK 支持后再开。**不降级转发**——不会转成台账事件塞给旧通道。
        /// </summary>
        public bool EnableEventRelayAdvanced { get; set; }

        /// <summary>
        /// 同一影片播放进度上报频率上限（次/秒，默认 1，R18 限流）。
        /// 只对 PlaybackProgress 类（含 halfway）生效；快进拖动不会把 VICETK 打爆。
        /// </summary>
        public int PlaybackRateLimitPerItem { get; set; }

        /// <summary>
        /// 事件重试队列上限（条，默认 2000）。超限丢最老并打 Warn——
        /// VICETK 长时间离线时的内存护栏（每条约 100B，2000 条 ≈ 200KB）。
        /// </summary>
        public int EventQueueMax { get; set; }

        /// <summary>
        /// 手动编辑 UA 排除表（逗号分隔，默认 5 项是安全底线，**不许减项**）：
        /// 含这些字样的请求不算「用户手动编辑」。
        /// **改错的后果**：把 VICETK 的自动写入误判为人工操作 → 对应影片被标记「用户已干预」→ 自动刮削永久停摆。
        /// </summary>
        public string ManualEditUaIgnore { get; set; }

        /// <summary>
        /// 事件上报失败重试基础间隔（毫秒，默认 2000）。
        /// 指数退避：2s → 4s → 8s → … 封顶 60s；VICETK 恢复后自动续传、退避归零。
        /// </summary>
        public int EventRetryInitialMs { get; set; }

        /// <summary>
        /// 启用 VICETK 图片获取器（T04，默认开）。
        /// 关闭后 Emby「图像获取器」下拉不再出现 VICETK Images，已写的图保留。
        /// 同时是 P5（库默认配置）的前置：关闭时 P5 的 ImageFetchers 校验会 FAIL（provider-not-registered）。
        /// </summary>
        public bool EnableImageProvider { get; set; }

        /// <summary>
        /// 图片下载三态（T04，Q-1 裁决 rev5：默认 **respect** 而非 download）。
        /// <list type="bullet">
        /// <item>respect（推荐）= 按 Emby 库的「预先下载图像」设置决定——这是设计 §6.3 的原意
        /// （ETK 原逻辑就是读库设置），download 默认会违背 DownloadImagesInAdvance=false 的用户意图；</item>
        /// <item>stub = 全部远程占位不落盘（省磁盘）；</item>
        /// <item>download = 全部落盘（离线可用）。</item>
        /// </list>
        /// </summary>
        public string ImageDownloadMode { get; set; }

        /// <summary>
        /// 图片代理允许的图床域名（逗号分隔，R17 防线①）。
        /// 代理只从这些域名取图。改错会导致部分图裂；缺域名时 VICETK 日志会记录被拒的 host，照着加即可。
        /// **默认必须含 image.tmdb.org**（Q-2 裁决：保证「Emby 手动选的 TMDB 图」在默认配置下不裂）。
        /// </summary>
        public string ImageProxyAllowedHosts { get; set; }
    }
}
