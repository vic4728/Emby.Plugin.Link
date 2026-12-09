using System;
using MediaBrowser.Controller.Api;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Services;

namespace Emby.Plugin.Link.Controllers
{
    [Route("/plugin/link/library-copy.js", "GET")]
    [Unauthenticated]
    public class LinkLibraryCopyScriptRequest : IReturn<string>
    {
    }

    /// <summary>
    /// 提供 Dashboard 快捷菜单脚本资源。菜单注册由 Dashboard 的 itemmanager 执行。
    /// </summary>
    public sealed class LinkLibraryCopyScriptController : BaseApiService
    {
        public object Get(LinkLibraryCopyScriptRequest request)
        {
            var resourceName = typeof(LinkLibraryCopyScriptController).Namespace == null
                ? "Emby.Plugin.Link.Configuration.libraryCopy.js"
                : "Emby.Plugin.Link.Configuration.libraryCopy.js";
            var assembly = typeof(LinkLibraryCopyScriptController).Assembly;
            using (var stream = assembly.GetManifestResourceStream(resourceName))
            {
                if (stream == null)
                {
                    throw new InvalidOperationException("Link: libraryCopy.js 资源不存在");
                }

                using (var reader = new System.IO.StreamReader(stream))
                {
                    return reader.ReadToEnd();
                }
            }
        }
    }
}
