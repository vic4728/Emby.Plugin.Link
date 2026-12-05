namespace Emby.Plugin.Link.Media
{
    /// <summary>写轨道的动作分类。</summary>
    public enum StreamWriteAction
    {
        /// <summary>探测出空，写下去等于清空轨道 → 不写。</summary>
        SkipEmpty = 0,

        /// <summary>Emby 侧本来就没有轨道 → 首次写入。</summary>
        WriteFirst = 1,

        /// <summary>流数不减少 → 正常写入。</summary>
        WriteOk = 2,

        /// <summary>流数下降且未允许降级 → 不写（H15 保护）。</summary>
        SkipDowngradeBlocked = 3,

        /// <summary>流数下降但显式允许降级 → 写。</summary>
        WriteDowngradeAllowed = 4
    }

    /// <summary>
    /// H15 覆盖保护的**纯判定**（H15 = 禁止用更少的流覆盖更多的流）。
    ///
    /// 背景：<c>SaveMediaStreams</c> 是**覆盖**语义（IL 先 <c>delete from mediastreams2 where ItemId=@ItemId</c>
    /// 再 <c>InsertMediaStreams</c>，T01 双重证据）。所以我们推 2 条会把 Emby 自己探到的 4 条（含两条
    /// <c>PGSSUB</c> 字幕）静默吃掉，用户在客户端直接选不到字幕且无任何报错 —— 比「轨道越刷越多」更隐蔽。
    ///
    /// 这个类刻意做成**零依赖纯逻辑**（不引用任何 Emby 程序集），这样单测可以直接源码链接，
    /// 不用把 Emby 拖进测试进程。
    ///
    /// **判定顺序不可调换**：<see cref="StreamWriteAction.SkipEmpty"/> 必须排第一。
    /// 否则「探测出空 + 旧流也是空」会落到 first-write 被写成空（无害但日志误导），
    /// 而「探测出空 + 旧流有 4 条」会落到 downgrade-blocked —— 两种完全不同的原因被记成同一条日志，
    /// 事后查不出来。
    ///
    /// **开关只在「流数下降」这一行被读取**：其余四行无论开关开不开动作完全一致。
    /// 用户不该以为「勾了就会用探测结果覆盖一切」，勾上只是解除了「少流」这一个禁令。
    /// </summary>
    public sealed class StreamWriteDecision
    {
        /// <summary>原因常量：探测出空。</summary>
        public const string ReasonEmpty = "empty";

        /// <summary>原因常量：首次写入。</summary>
        public const string ReasonFirstWrite = "first-write";

        /// <summary>原因常量：正常写入。</summary>
        public const string ReasonOk = "ok";

        /// <summary>原因常量：流数下降被拦下。</summary>
        public const string ReasonDowngradeBlocked = "downgrade-blocked";

        /// <summary>原因常量：流数下降但显式允许。</summary>
        public const string ReasonDowngradeAllowed = "downgrade-allowed";

        private StreamWriteDecision(StreamWriteAction action, bool shouldWrite, string reason)
        {
            Action = action;
            ShouldWrite = shouldWrite;
            Reason = reason;
        }

        /// <summary>动作分类。</summary>
        public StreamWriteAction Action { get; private set; }

        /// <summary>是否应该真的调用 <c>SaveMediaStreams</c>。</summary>
        public bool ShouldWrite { get; private set; }

        /// <summary>日志里用的原因标签（见 <c>Reason*</c> 常量）。</summary>
        public string Reason { get; private set; }

        /// <summary>
        /// 按 H15 判定表决定写不写。**这是唯一的判定入口**，任何写轨道的路径都必须先过这里。
        /// </summary>
        /// <param name="newCount">本次探测/缓存得到的轨道数。</param>
        /// <param name="oldCount">Emby 库里现有的轨道数（读失败时**不许**传 0，见调用方注释）。</param>
        /// <param name="allowDowngrade">配置 <c>AllowStreamDowngrade</c>，默认 false。</param>
        /// <returns>判定结果。</returns>
        public static StreamWriteDecision Decide(int newCount, int oldCount, bool allowDowngrade)
        {
            // 第 1 行：探测出空 —— 任何情况下都不写。顺序不可调换。
            if (newCount <= 0)
            {
                return new StreamWriteDecision(StreamWriteAction.SkipEmpty, false, ReasonEmpty);
            }

            // 第 2 行：Emby 侧本来就没有轨道 —— 首次写入，主场景。
            if (oldCount <= 0)
            {
                return new StreamWriteDecision(StreamWriteAction.WriteFirst, true, ReasonFirstWrite);
            }

            // 第 3 行：不减少 —— 正常写入。
            if (newCount >= oldCount)
            {
                return new StreamWriteDecision(StreamWriteAction.WriteOk, true, ReasonOk);
            }

            // 第 4/5 行：流数下降。开关**只在这里**被读取。
            if (allowDowngrade)
            {
                return new StreamWriteDecision(StreamWriteAction.WriteDowngradeAllowed, true, ReasonDowngradeAllowed);
            }

            return new StreamWriteDecision(StreamWriteAction.SkipDowngradeBlocked, false, ReasonDowngradeBlocked);
        }

        /// <summary>日志友好描述。</summary>
        /// <returns>形如 <c>downgrade-blocked(write=false)</c>。</returns>
        public override string ToString()
        {
            return Reason + "(write=" + (ShouldWrite ? "true" : "false") + ")";
        }
    }
}
