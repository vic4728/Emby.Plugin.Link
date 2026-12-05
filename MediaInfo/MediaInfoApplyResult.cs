namespace Emby.Plugin.Link.Media
{
    /// <summary>
    /// 一次回填的完整结果。控制器（外部推送）与回填服务（自动回填）都用它组织响应与日志，
    /// 保证「日志里看到的」和「接口返回的」是同一份事实，而不是各拼一套字符串。
    ///
    /// <see cref="Reason"/> 的取值是**协议的一部分**（Go 侧与诊断接口都按它 grep），
    /// 全部列在下面的 <c>Reason*</c> 常量里，新增必须先在这里登记。
    /// </summary>
    public sealed class MediaInfoApplyResult
    {
        /// <summary>条目 id 非法（&lt;= 0）。</summary>
        public const string ReasonInvalidItem = "invalid-item";

        /// <summary>没有目标（VICETK 没返回）。</summary>
        public const string ReasonNoTarget = "no-target";

        /// <summary>按内部 id 找不到条目。</summary>
        public const string ReasonItemNotFound = "item-not-found";

        /// <summary>mode=none：交给 Emby 自身，插件不做任何事。</summary>
        public const string ReasonModeNone = "mode-none";

        /// <summary>旧轨道读取失败 —— 没有 H15 的比较基准，放弃写轨道。</summary>
        public const string ReasonOldReadFailed = "old-read-failed";

        /// <summary>解析不到 <c>IItemRepository</c>。</summary>
        public const string ReasonNoRepository = "no-repository";

        /// <summary>写库抛异常。</summary>
        public const string ReasonWriteFailed = "write-failed";

        /// <summary>probe 模式但 probePath 为空。</summary>
        public const string ReasonProbePathEmpty = "probe-path-empty";

        /// <summary>probePath 是口径①（Emby strm 路径），送 ffprobe 必然失败。</summary>
        public const string ReasonProbePathWrongRoot = "probe-path-wrong-root";

        /// <summary>解析不到 <c>IMediaProbeManager</c>。</summary>
        public const string ReasonNoProbeManager = "no-probe-manager";

        /// <summary>探测成功但零轨道。</summary>
        public const string ReasonProbeEmpty = "probe-empty";

        /// <summary>探测抛异常。</summary>
        public const string ReasonProbeFailed = "probe-failed";

        /// <summary>处理模式（probe / cached / none）。</summary>
        public string Mode { get; set; }

        /// <summary>条目名（日志用）。</summary>
        public string ItemName { get; set; }

        /// <summary>结果原因，见 <c>Reason*</c> 常量。可能为 null（未走到任何分支）。</summary>
        public string Reason { get; set; }

        /// <summary>Emby 库里原有的轨道数。</summary>
        public int OldCount { get; set; }

        /// <summary>本次要写入的轨道数。</summary>
        public int NewCount { get; set; }

        /// <summary>实际写入的轨道数（未写入为 0）。</summary>
        public int WrittenCount { get; set; }

        /// <summary>轨道是否真的写进了库。</summary>
        public bool StreamsWritten { get; set; }

        /// <summary>条目级字段（时长/码率/宽高）是否有更新并已落库。</summary>
        public bool ItemFieldsUpdated { get; set; }

        /// <summary>章节是否写入。</summary>
        public bool ChaptersWritten { get; set; }

        /// <summary>异常详情（仅失败时）。</summary>
        public string Error { get; set; }

        /// <summary>是否算「处理成功」（轨道写入、或条目级字段更新、或章节写入任一为真）。</summary>
        public bool Succeeded
        {
            get { return StreamsWritten || ItemFieldsUpdated || ChaptersWritten; }
        }

        /// <summary>日志友好描述。</summary>
        /// <returns>形如 <c>probe ok(written=3, old=0, new=3)</c>。</returns>
        public override string ToString()
        {
            return (Mode ?? "?") + " " + (Reason ?? "?")
                + "(written=" + WrittenCount.ToString()
                + ", old=" + OldCount.ToString()
                + ", new=" + NewCount.ToString() + ")";
        }
    }
}
