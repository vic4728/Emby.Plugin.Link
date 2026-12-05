using System;
using MediaBrowser.Common;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Emby.Plugin.Link
{
    /// <summary>
    /// 插件主类。BasePlugin&lt;T&gt; 契约 + Web 配置页。
    /// </summary>
    public class Plugin : BasePlugin<Configuration.PluginConfiguration>, IHasWebPages
    {
        public static Plugin Instance { get; private set; }

        /// <summary>
        /// 程序集版本（如 1.3.0.0），用于日志与出站 User-Agent。
        /// 实例上的 <see cref="MediaBrowser.Common.Plugins.BasePlugin.Version"/> 是 SemanticVersion，
        /// 这里给出稳定的字符串形态，避免各处自己拼。
        /// </summary>
        public static string VersionString
        {
            get
            {
                var version = typeof(Plugin).Assembly.GetName().Version;
                return version == null ? "0.0.0.0" : version.ToString();
            }
        }

        private readonly Guid _id = new Guid("7e2f3b91-4c6a-4e8d-9a52-3f1d0b6c8e47");

        public Plugin(IApplicationPaths applicationPaths, IApplicationHost applicationHost, IXmlSerializer xmlSerializer)
            : base(applicationPaths, xmlSerializer)
        {
            Instance = this;
            HostingHost.Set(applicationHost);

            // 抑制表 TTL 交由 ServerEntry 按配置覆盖；这里只保证单例已就位，
            // Harmony 补丁（RefreshItemInterceptor）随时能拿到它。
            // Harmony 的装载与补丁安装**不在这里做**——入口是 ServerEntry.Run。
        }

        public override Guid Id => _id;
        public override string Name => "Link";
        public override string Description => "Emby 媒体库联动插件：事件推送与联动服务回调控制";

        public System.Collections.Generic.IEnumerable<PluginPageInfo> GetPages()
        {
            // 页面 Name 采用 Emby 第三方插件惯例 "插件名/configPage"（整体字符串，含斜杠）。
            // 服务端 /web/ConfigurationPage 按 Name 全字符串匹配（OrdinalIgnoreCase），
            // 前端"已安装插件"列表与多站点客户端都会用此格式拼 URL。
            return new[]
            {
                new PluginPageInfo
                {
                    Name = "Link/configPage",
                    DisplayName = "联动配置",
                    MenuIcon = "link",
                    MenuSection = "server",
                    EnableInMainMenu = true,
                    EmbeddedResourcePath = GetType().Namespace + ".Configuration.configPage.html"
                },
                new PluginPageInfo
                {
                    Name = "Link/configPageJs",
                    EmbeddedResourcePath = GetType().Namespace + ".Configuration.config.js"
                }
            };
        }
    }
}
