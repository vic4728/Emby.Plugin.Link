using System;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Providers;

namespace Emby.Plugin.Link
{
    /// <summary>
    /// Remote 获取器变体：实现 IRemoteMetadataProvider，使 "VICETK NFO" 出现在
    /// 媒体库设置的"获取器"下拉（Emby 把 ILocalMetadataProvider 归入"读取器"、
    /// IRemoteMetadataProvider 归入"获取器"，反编译 Emby.Providers.AddMetadataPlugins 确认）。
    /// 数据源仍是条目本地 NFO：经反射读取 info.Path（4.8.5 编译期无此属性，4.10 运行时存在）。
    /// </summary>
    public abstract class VicetkNfoRemoteProviderBase<TItemType, TLookupInfoType>
        : VicetkNfoProviderBase, IRemoteMetadataProvider<TItemType, TLookupInfoType>, IForcedProvider
        where TItemType : BaseItem, IHasLookupInfo<TLookupInfoType>, new()
        where TLookupInfoType : ItemLookupInfo, new()
    {
        protected VicetkNfoRemoteProviderBase(ILogManager logManager) : base(logManager)
        {
        }

        Task<MetadataResult<TItemType>> IRemoteMetadataProvider<TItemType, TLookupInfoType>
            .GetMetadata(TLookupInfoType info, CancellationToken cancellationToken)
        {
            var result = new MetadataResult<TItemType>
            {
                Item = new TItemType(),
                QueriedById = false
            };

            var itemPath = GetPath(info);
            if (string.IsNullOrEmpty(itemPath))
            {
                return Task.FromResult(result);
            }

            var nfoPath = FindNfoFile(itemPath, result.Item);
            if (nfoPath == null)
            {
                return Task.FromResult(result);
            }

            cancellationToken.ThrowIfCancellationRequested();
            ParseNfo(nfoPath, result.Item, result);
            return Task.FromResult(result);
        }

        async Task<System.Collections.Generic.IEnumerable<RemoteSearchResult>>
            IRemoteSearchProvider<TLookupInfoType>.GetSearchResults(
                TLookupInfoType searchInfo, CancellationToken cancellationToken)
        {
            // 获取器手动搜索场景返回空集（本地 NFO 模式按路径命中，无搜索语义）
            await Task.Yield();
            return new RemoteSearchResult[0];
        }

        public Task<MediaBrowser.Common.Net.HttpResponseInfo> GetImageResponse(
            string url, CancellationToken cancellationToken)
        {
            // 本地 NFO 模式无远程图片下载
            throw new NotImplementedException();
        }

        /// <summary>4.10 运行时 ItemLookupInfo.Path 存在；4.8 编译期经反射读取。</summary>
        private static string GetPath(object info)
        {
            var prop = info.GetType().GetProperty("Path");
            return prop?.GetValue(info, null) as string;
        }
    }

    public class VicetkMovieNfoRemoteProvider
        : VicetkNfoRemoteProviderBase<Movie, MovieInfo>
    {
        public VicetkMovieNfoRemoteProvider(ILogManager logManager) : base(logManager)
        {
        }
    }

    public class VicetkSeriesNfoRemoteProvider
        : VicetkNfoRemoteProviderBase<Series, SeriesInfo>
    {
        public VicetkSeriesNfoRemoteProvider(ILogManager logManager) : base(logManager)
        {
        }
    }

    public class VicetkSeasonNfoRemoteProvider
        : VicetkNfoRemoteProviderBase<Season, SeasonInfo>
    {
        public VicetkSeasonNfoRemoteProvider(ILogManager logManager) : base(logManager)
        {
        }
    }

    public class VicetkEpisodeNfoRemoteProvider
        : VicetkNfoRemoteProviderBase<Episode, EpisodeInfo>
    {
        public VicetkEpisodeNfoRemoteProvider(ILogManager logManager) : base(logManager)
        {
        }
    }

    /// <summary>
    /// 本地读取器变体：实现 ILocalMetadataProvider 使 "VICETK NFO" 同时出现在
    /// 媒体库设置的"元数据读取器"下拉（Order=-100 优先于官方 Nfo 读取器）。
    /// </summary>
    public abstract class VicetkNfoLocalProviderBase<TItemType>
        : VicetkNfoProviderBase, ILocalMetadataProvider<TItemType>, IHasOrder, IForcedProvider
        where TItemType : BaseItem, new()
    {
        protected VicetkNfoLocalProviderBase(ILogManager logManager) : base(logManager)
        {
        }

        public Task<MetadataResult<TItemType>> GetMetadata(ItemInfo info,
            LibraryOptions libraryOptions, IDirectoryService directoryService,
            CancellationToken cancellationToken)
        {
            var result = new MetadataResult<TItemType>
            {
                Item = new TItemType(),
                QueriedById = true
            };

            var itemPath = info.Path;
            if (string.IsNullOrEmpty(itemPath))
            {
                return Task.FromResult(result);
            }

            var nfoPath = FindNfoFile(itemPath, result.Item);
            if (nfoPath == null)
            {
                return Task.FromResult(result);
            }

            cancellationToken.ThrowIfCancellationRequested();
            ParseNfo(nfoPath, result.Item, result);
            return Task.FromResult(result);
        }
    }

    public class VicetkMovieNfoLocalProvider : VicetkNfoLocalProviderBase<Movie>
    {
        public VicetkMovieNfoLocalProvider(ILogManager logManager) : base(logManager)
        {
        }
    }

    public class VicetkSeriesNfoLocalProvider : VicetkNfoLocalProviderBase<Series>
    {
        public VicetkSeriesNfoLocalProvider(ILogManager logManager) : base(logManager)
        {
        }
    }

    public class VicetkSeasonNfoLocalProvider : VicetkNfoLocalProviderBase<Season>
    {
        public VicetkSeasonNfoLocalProvider(ILogManager logManager) : base(logManager)
        {
        }
    }

    public class VicetkEpisodeNfoLocalProvider : VicetkNfoLocalProviderBase<Episode>
    {
        public VicetkEpisodeNfoLocalProvider(ILogManager logManager) : base(logManager)
        {
        }
    }
}
