using System;

namespace Emby.Plugin.Link
{
    /// <summary>
    /// 单例持有跨组件共享的运行时对象。
    /// 与 danmu 插件的 SingletonManager 模式一致：插件构造函数赋值，控制器/任务读取。
    /// </summary>
    public static class SingletonManager
    {
        public static bool SuppressEvents { get; set; }
        public static ReconcileService Reconcile { get; set; }
    }
}
