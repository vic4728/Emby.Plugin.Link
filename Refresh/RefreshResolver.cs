using System;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Emby.Plugin.Link.Media;

namespace Emby.Plugin.Link.Refresh
{
    /// <summary>
    /// 刷新通知的纯解析助手：路径→条目解析、库定位、前缀判定、门控与删除决策。
    ///
    /// 除 <see cref="ResolveByPath"/> / <see cref="ResolveCollectionFolder"/> 需要 <see cref="ILibraryManager"/>
    /// 外，其余方法都是无 IO 的纯函数（便于离线单测钉死「剧集/季刷了没用」门槛与「删除只删条目不碰磁盘」）。
    /// </summary>
    public static class RefreshResolver
    {
        /// <summary>
        /// 按路径解析条目（口径① Emby 视角路径）。
        ///
        /// 顺序：精确匹配条目（strm/媒体文件）→ 精确匹配目录条目（Series/Season/Folder）→
        /// 祖先链上溯（新目录还没进 Emby，但父级库/剧集可能已存在）。
        /// </summary>
        /// <param name="libraryManager">媒体库管理器。</param>
        /// <param name="path">Emby 视角路径。</param>
        /// <returns>定位到的条目；找不到返回 null。</returns>
        public static BaseItem ResolveByPath(ILibraryManager libraryManager, string path)
        {
            if (libraryManager == null || string.IsNullOrWhiteSpace(path))
            {
                return null;
            }

            var current = path.Trim();

            // 1) 文件型条目（strm / 媒体文件）。
            var item = FindByPath(libraryManager, current, false);
            if (item != null)
            {
                return item;
            }

            // 2) 目录型条目（Series/Season/Folder 本身就是目录）。
            item = FindByPath(libraryManager, current, true);
            if (item != null)
            {
                return item;
            }

            // 3) 祖先链上溯。
            var parent = GetParentPath(current);
            while (!string.IsNullOrEmpty(parent))
            {
                item = FindByPath(libraryManager, parent, true);
                if (item != null)
                {
                    return item;
                }

                parent = GetParentPath(parent);
            }

            return null;
        }

        /// <summary>
        /// 定位条目所属的媒体库文件夹（CollectionFolder）。
        ///
        /// 双路：条目已存在 → <c>GetCollectionFolders(item)</c>；条目为 null（新目录还没进 Emby）→
        /// 按 <c>GetVirtualFolders()</c> 的 Locations 前缀匹配（镜像 VICETK embyMediaFolders）。
        /// </summary>
        /// <param name="libraryManager">媒体库管理器。</param>
        /// <param name="path">Emby 视角路径（条目为 null 时用于前缀匹配）。</param>
        /// <param name="item">已定位条目，可为 null。</param>
        /// <returns>CollectionFolder；找不到返回 null。</returns>
        public static BaseItem ResolveCollectionFolder(ILibraryManager libraryManager, string path, BaseItem item)
        {
            if (libraryManager == null)
            {
                return null;
            }

            if (item != null)
            {
                try
                {
                    var folders = libraryManager.GetCollectionFolders(item);
                    if (folders != null && folders.Length > 0)
                    {
                        return folders[0];
                    }
                }
                catch (Exception)
                {
                    // 降级到 VirtualFolders 前缀匹配。
                }
            }

            if (string.IsNullOrWhiteSpace(path))
            {
                return null;
            }

            try
            {
                var virtualFolders = libraryManager.GetVirtualFolders();
                if (virtualFolders != null)
                {
                    foreach (var virtualFolder in virtualFolders)
                    {
                        if (virtualFolder == null || virtualFolder.Locations == null)
                        {
                            continue;
                        }

                        foreach (var location in virtualFolder.Locations)
                        {
                            if (IsPathUnder(path, location))
                            {
                                var folder = GetItemByVirtualFolderId(libraryManager, virtualFolder.ItemId);
                                if (folder != null)
                                {
                                    return folder;
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception)
            {
                // 解析失败返回 null，调用方按 not-found 处理。
            }

            return null;
        }

        /// <summary>
        /// 判定 <paramref name="path"/> 是否位于 <paramref name="location"/> 之下（含相等）。
        /// 边界对齐：只用 <c>location + "/"</c> 前缀，避免「/a/bc」误匹配「/a/b」。
        /// </summary>
        /// <param name="path">待判定路径。</param>
        /// <param name="location">库根/目录路径。</param>
        /// <returns>位于其下或相等返回 true。</returns>
        public static bool IsPathUnder(string path, string location)
        {
            if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(location))
            {
                return false;
            }

            var p = NormalizeSeparatorsAndTrim(path);
            var loc = NormalizeSeparatorsAndTrim(location);

            if (p.Length == 0 || loc.Length == 0)
            {
                return false;
            }

            if (string.Equals(p, loc, StringComparison.Ordinal))
            {
                return true;
            }

            // 库根为 "/" 时，任何绝对路径都在其下。
            if (loc == "/")
            {
                return p.StartsWith("/", StringComparison.Ordinal);
            }

            return p.StartsWith(loc + "/", StringComparison.Ordinal);
        }

        /// <summary>
        /// 「剧集/季刷了没用」门槛的插件等价物（对齐 VICETK <c>embyAddCanRefreshItem</c>）：
        /// 分类结果 == Leaf（Movie/Episode）才刷单条目，其余（Series/Season/Folder/null）刷所属 CollectionFolder 整库。
        /// </summary>
        /// <param name="kind">回填条目分类。</param>
        /// <returns>叶子返回 true（刷单条目）。</returns>
        public static bool ShouldRefreshLeaf(MediaInfoRestoreKind kind)
        {
            return kind == MediaInfoRestoreKind.Leaf;
        }

        /// <summary>
        /// 构造删除选项：**只删条目、绝不连磁盘文件/目录一起删**（规避 VICETK 直连 DELETE 连目录一起删的历史坑）。
        /// </summary>
        /// <returns>删除选项。</returns>
        public static DeleteOptions BuildDeleteOptions()
        {
            return new DeleteOptions
            {
                DeleteFileLocation = false,
                DeleteFromExternalProvider = false
            };
        }

        private static BaseItem FindByPath(ILibraryManager libraryManager, string path, bool findDirectories)
        {
            try
            {
                return libraryManager.FindByPath(path, findDirectories);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static BaseItem GetItemByVirtualFolderId(ILibraryManager libraryManager, string itemId)
        {
            if (libraryManager == null || string.IsNullOrWhiteSpace(itemId))
            {
                return null;
            }

            // VirtualFolderInfo.ItemId 是字符串 GUID。只按 GUID 解析；
            // 数字回退是兜底（long.TryParse 十进制，非「Convert.ToInt64(hex,16)」，不会误读 GUID）。
            Guid guid;
            if (Guid.TryParse(itemId, out guid))
            {
                return libraryManager.GetItemById(guid);
            }

            long internalId;
            if (long.TryParse(itemId, out internalId) && internalId > 0)
            {
                return libraryManager.GetItemById(internalId);
            }

            return null;
        }

        private static string GetParentPath(string path)
        {
            var v = NormalizeSeparatorsAndTrim(path);
            if (v.Length == 0 || v == "/")
            {
                return null;
            }

            var idx = v.LastIndexOf('/');
            if (idx <= 0)
            {
                return null;
            }

            return v.Substring(0, idx);
        }

        private static string NormalizeSeparatorsAndTrim(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return string.Empty;
            }

            var v = value.Trim().Replace('\\', '/');
            while (v.Length > 1 && v[v.Length - 1] == '/')
            {
                v = v.Substring(0, v.Length - 1);
            }

            return v;
        }
    }
}
