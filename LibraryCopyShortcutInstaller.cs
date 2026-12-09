using System;
using System.IO;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Model.Logging;

namespace Emby.Plugin.Link
{
    /// <summary>
    /// 将媒体库复制命令注册到 Emby Dashboard 的快捷菜单模块。
    /// Dashboard 更新后会自动重新追加，重复启动不会重复注入。
    /// </summary>
    internal static class LibraryCopyShortcutInstaller
    {
        private const string Marker = "/* Emby.Plugin.Link library copy";
        private const string CssMarker = "/* Emby.Plugin.Link metadata saver spacing */";

        private const string Script = @"
/* Emby.Plugin.Link library copy v4 */
(function () {
    var source = {
        getCommands: function (options) {
            if (!options || !options.items || options.items.length !== 1) return [];
            var item = options.items[0];
            if (!item || !item.LibraryOptions || (item.Type && item.Type !== 'VirtualFolder')) return [];
            return [{ name: '复制', id: 'link-library-copy', icon: 'content_copy' }];
        },
        executeCommand: function (command, items, options) {
            if (!items || items.length !== 1 || command !== 'link-library-copy') return;
            var list = options && (options.itemsContainer ||
                (options.positionTo && options.positionTo.closest('.itemsContainer')));
            return Emby.importModule('./modules/emby-apiclient/connectionmanager.js').then(function (module) {
                var connectionManager = module.default || module;
                var apiClient = connectionManager.getApiClient
                    ? connectionManager.getApiClient(items[0])
                    : connectionManager.currentApiClient();
                return apiClient.ajax({
                    type: 'POST',
                    url: apiClient.getUrl('Library/VirtualFolders/Copy'),
                    data: JSON.stringify({ Id: items[0].Id || items[0].ItemId }),
                    contentType: 'application/json',
                    dataType: 'json'
                });
            }).then(function (result) {
                if (!list) {
                    list = Array.prototype.find.call(document.querySelectorAll('.itemsContainer'), function (element) {
                        return element.getClientRects().length && element.items && element.items.some(function (item) {
                            return item.LibraryOptions && String(item.Id) === String(items[0].Id);
                        });
                    });
                }
                return Promise.resolve(list && list.refreshItems ? list.refreshItems() : undefined).then(function () {
                    return Emby.importModule('./modules/common/dialogs/alert.js').then(function (alert) {
                        return (alert.default || alert)('已复制媒体库：' + result.Name);
                    });
                });
            });
        }
    };
    window.Emby && Emby.importModule('./modules/common/itemmanager/itemmanager.js').then(function (itemmanager) {
        itemmanager = itemmanager.default || itemmanager;
        if (itemmanager && itemmanager.registerCommandSource) itemmanager.registerCommandSource(source);
    });
})();
";

        public static void Install(ILogger logger)
        {
            try
            {
                var manager = HostingHost.Resolve<IServerConfigurationManager>();
                if (manager == null)
                {
                    logger.Warn("Link: 无法解析 IServerConfigurationManager，媒体库复制菜单未注入");
                    return;
                }

                var sourcePath = manager.Configuration.DashboardSourcePath;
                if (string.IsNullOrWhiteSpace(sourcePath))
                {
                    sourcePath = Path.Combine(manager.ApplicationPaths.ApplicationResourcesPath, "dashboard-ui");
                }

                var itemManagerPath = Path.Combine(sourcePath, "modules", "common", "itemmanager", "itemmanager.js");
                var shortcutsPath = Path.Combine(sourcePath, "modules", "shortcuts.js");
                var toggleCssPath = Path.Combine(sourcePath, "modules", "emby-elements", "emby-toggle", "emby-toggle.css");
                if (!File.Exists(itemManagerPath))
                {
                    logger.Warn("Link: Dashboard itemmanager.js 不存在，媒体库复制菜单未注入: {0}", itemManagerPath);
                    return;
                }

                // 清除旧版注入，避免旧脚本在快捷键模块中延迟注册或重复注册。
                RemoveInjectedBlock(shortcutsPath);
                InstallMetadataSaverSpacing(toggleCssPath, logger);
                InstallMetadataSaverRenderer(Path.Combine(sourcePath, "components", "libraryoptionseditor", "libraryoptionseditor.js"), logger);

                var content = File.ReadAllText(itemManagerPath);
                var markerIndex = content.IndexOf(Marker, StringComparison.Ordinal);
                if (markerIndex >= 0)
                {
                    content = content.Substring(0, markerIndex).TrimEnd() + Environment.NewLine + Script;
                    File.WriteAllText(itemManagerPath, content);
                    logger.Info("Link: 已更新媒体库复制菜单注入");
                    return;
                }

                File.AppendAllText(itemManagerPath, Environment.NewLine + Script);
                logger.Info("Link: 已注入媒体库复制菜单");
            }
            catch (Exception ex)
            {
                logger.Warn("Link: 注入媒体库复制菜单失败（复制 API 仍可用）: {0}", ex.Message);
            }
        }

        private static void RemoveInjectedBlock(string path)
        {
            if (!File.Exists(path)) return;
            var content = File.ReadAllText(path);
            var markerIndex = content.IndexOf(Marker, StringComparison.Ordinal);
            if (markerIndex < 0) return;
            File.WriteAllText(path, content.Substring(0, markerIndex).TrimEnd() + Environment.NewLine);
        }

        private static void InstallMetadataSaverRenderer(string path, ILogger logger)
        {
            if (!File.Exists(path)) return;
            var content = File.ReadAllText(path);
            const string original = "class=\"toggleContainer toggleContainer-listItem fieldset-field\"><input type=\"checkbox\" is=\"emby-toggle\" class=\"chkMetadataSaver\"";
            const string replacement = "class=\"toggleContainer toggleContainer-listItem fieldset-field\" style=\"display:flex;margin-bottom:24px!important\"><input type=\"checkbox\" is=\"emby-toggle\" class=\"chkMetadataSaver\"";
            if (content.Contains(replacement)) return;
            if (!content.Contains(original))
            {
                logger.Warn("Link: 保存器渲染模板不匹配，未修改间距");
                return;
            }
            File.WriteAllText(path, content.Replace(original, replacement));
            logger.Info("Link: 已设置元数据保存器选项间距为 24px");
        }

        private static void InstallMetadataSaverSpacing(string path, ILogger logger)
        {
            if (!File.Exists(path))
            {
                logger.Warn("Link: Dashboard emby-toggle.css 不存在，保存器间距未调整: {0}", path);
                return;
            }

            var content = File.ReadAllText(path);
            var markerIndex = content.IndexOf(CssMarker, StringComparison.Ordinal);
            if (markerIndex >= 0)
            {
                content = content.Substring(0, markerIndex).TrimEnd();
            }

            content += Environment.NewLine + CssMarker + Environment.NewLine
                + ".metadataSaversList .toggleContainer-listItem,.metadataSaversList .toggleContainerListItem{margin-bottom:1.2em!important}" + Environment.NewLine;
            File.WriteAllText(path, content);
            logger.Info("Link: 已调整元数据保存器列表间距");
        }
    }
}
