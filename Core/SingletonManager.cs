using System;
using Emby.Plugin.Link.Media;

namespace Emby.Plugin.Link
{
    /// <summary>
    /// 单例持有跨组件共享的运行时对象。
    /// 与 danmu 插件的 SingletonManager 模式一致：插件构造函数赋值，控制器/任务读取。
    /// </summary>
    public static class SingletonManager
    {
        /// <summary>联动服务下发刷新时抑制事件回环（<see cref="LibraryManagerEventsHelper"/> 依赖）。</summary>
        public static bool SuppressEvents { get; set; }

        /// <summary>对账服务实例。</summary>
        public static ReconcileService Reconcile { get; set; }

        /// <summary>双 TTL 抑制表（写入抑制 5s / 自触发刷新抑制 30s）。</summary>
        public static MediaInfoRefreshGuard Guard => MediaInfoRefreshGuard.Instance;

        /// <summary>联动服务出站客户端（基础地址/令牌变化后重新赋值）。</summary>
        public static Link.LinkClient Link { get; set; }

        /// <summary>媒体信息回填服务（<see cref="ServerEntry.Run"/> 里创建并 Start）。</summary>
        public static MediaInfoRestoreService Restore { get; set; }
    }
}
