using MediaBrowser.Common;

namespace Emby.Plugin.Link
{
    /// <summary>
    /// 持有 IApplicationHost，供运行期解析 Emby 服务（如 IProviderManager）。
    /// 由 Plugin 构造函数通过构造注入赋值。
    /// </summary>
    public static class HostingHost
    {
        private static IApplicationHost _host;

        public static IApplicationHost Current => _host;

        public static void Set(IApplicationHost host)
        {
            _host = host;
        }

        public static T Resolve<T>() where T : class
        {
            if (_host == null) return null;
            return _host.Resolve<T>();
        }
    }
}
