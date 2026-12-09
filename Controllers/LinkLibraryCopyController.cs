using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using MediaBrowser.Controller.Api;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Services;
using MediaBrowser.Common.Extensions;

namespace Emby.Plugin.Link.Controllers
{
    [Route("/Library/VirtualFolders/Copy", "POST")]
    [Authenticated(Roles = "Admin")]
    public class LinkCopyVirtualFolderRequest : IReturn<LinkCopyVirtualFolderResponse>
    {
        public string Id { get; set; }
    }

    public class LinkCopyVirtualFolderResponse
    {
        public string Id { get; set; }
        public string Name { get; set; }
    }

    /// <summary>
    /// 复制媒体库定义，不复制媒体文件。新库故意不设置路径且不触发扫描。
    /// </summary>
    public sealed class LinkLibraryCopyController : BaseApiService
    {
        private readonly ILibraryManager _libraryManager;

        public LinkLibraryCopyController(ILibraryManager libraryManager)
        {
            _libraryManager = libraryManager;
        }

        public object Post(LinkCopyVirtualFolderRequest request)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.Id))
            {
                throw new ResourceNotFoundException("缺少媒体库 Id");
            }

            BaseItem source;
            Guid guid;
            long internalId;
            if (Guid.TryParse(request.Id, out guid))
            {
                source = _libraryManager.GetItemById(guid);
            }
            else if (long.TryParse(request.Id, out internalId) && internalId > 0)
            {
                source = _libraryManager.GetItemById(internalId);
            }
            else
            {
                throw new ResourceNotFoundException("媒体库 Id 格式无效: " + request.Id);
            }

            source = source as CollectionFolder;
            if (source == null)
            {
                throw new ResourceNotFoundException("媒体库不存在: " + request.Id);
            }

            var sourceOptions = _libraryManager.GetLibraryOptions(source);
            if (sourceOptions == null)
            {
                throw new ResourceNotFoundException("无法读取媒体库配置: " + request.Id);
            }

            var targetName = GetUniqueName(source.Name);
            var targetOptions = CloneOptions(sourceOptions);
            var target = _libraryManager.AddVirtualFolder(targetName, targetOptions, false);

            return new LinkCopyVirtualFolderResponse
            {
                Id = target == null ? null : target.Id.ToString("N"),
                Name = targetName
            };
        }

        private string GetUniqueName(string sourceName)
        {
            var existing = new HashSet<string>(
                _libraryManager.GetVirtualFolders().Select(x => x.Name ?? string.Empty),
                StringComparer.OrdinalIgnoreCase);
            var baseName = (sourceName ?? "媒体库") + " #复制";
            var candidate = baseName;
            var suffix = 2;
            while (existing.Contains(candidate))
            {
                candidate = baseName + " " + suffix;
                suffix++;
            }

            return candidate;
        }

        // 按属性复制，覆盖 SDK 4.8.5 编译期可见及 4.10 新增的可写选项，
        // 使 VICETK NFO、图片获取器、语言和 TypeOptions 等配置完整保留。
        private static LibraryOptions CloneOptions(LibraryOptions source)
        {
            var target = new LibraryOptions();
            foreach (var property in typeof(LibraryOptions).GetProperties(BindingFlags.Instance | BindingFlags.Public))
            {
                if (!property.CanRead || !property.CanWrite || property.GetIndexParameters().Length != 0)
                {
                    continue;
                }

                var value = property.GetValue(source, null);
                if (value is Array array)
                {
                    value = array.Clone();
                }
                else if (value is ICloneable cloneable)
                {
                    value = cloneable.Clone();
                }

                property.SetValue(target, value, null);
            }

            // AddVirtualFolder 读取 LibraryOptions.PathInfos 作为新库路径；
            // 复制功能必须显式清空它，否则源库路径会被带入目标库。
            var pathInfos = typeof(LibraryOptions).GetProperty("PathInfos", BindingFlags.Instance | BindingFlags.Public);
            if (pathInfos != null && pathInfos.CanWrite)
            {
                var pathType = pathInfos.PropertyType;
                if (pathType.IsArray)
                {
                    pathInfos.SetValue(target, Array.CreateInstance(pathType.GetElementType(), 0), null);
                }
                else
                {
                    pathInfos.SetValue(target, null, null);
                }
            }

            return target;
        }
    }
}
