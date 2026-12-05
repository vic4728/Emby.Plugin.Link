using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Logging;

namespace Emby.Plugin.Link
{
    /// <summary>
    /// VICETK NFO 保存器：保护性 NFO 写入，防止 Emby 覆写 VICETK 已中文化的元数据。
    ///
    /// 行为策略：
    ///  - NFO 已存在（VICETK 刮削产物）且触发源是 自动导入/下载（MetadataImport/
    ///    MetadataDownload）→ 不写文件。VICETK 的中文数据原样保留。
    ///  - 用户显式编辑（MetadataEdit）→ 读现有 NFO 为 DOM，仅更新用户可编辑的
    ///    核心字段（title/plot/rating/actor 等），其余节点（含 VICETK 私有标记）
    ///    原样保留；lockdata 节点始终保留。
    ///  - NFO 不存在 → 完整写出标准 Kodi 格式 NFO。
    /// </summary>
    public abstract class VicetkNfoSaverBase : IMetadataSaver
    {
        protected readonly ILogger Logger;

        protected VicetkNfoSaverBase(ILogManager logManager)
        {
            Logger = logManager.GetLogger("VicetkNfoSaver");
        }

        public string Name => "VICETK NFO";

        public abstract bool IsEnabledFor(BaseItem item, ItemUpdateType updateType);

        public async Task Save(BaseItem item, LibraryOptions libraryOptions,
            CancellationToken cancellationToken)
        {
            var path = GetSavePath(item);
            if (string.IsNullOrEmpty(path))
            {
                return;
            }

            var exists = File.Exists(path);

            // 核心保护策略：NFO 已存在且非用户显式编辑 → 放弃写入（VICETK 数据不被刷洗）
            var isUserEdit = _lastUpdateType == ItemUpdateType.MetadataEdit;
            if (exists && !isUserEdit)
            {
                Logger.Info("VICETK NFO 保护: {0} 已存在且非用户编辑(updateType={1})，跳过写入，保留 VICETK 数据",
                    path, _lastUpdateType);
                return;
            }

            var xml = exists && isUserEdit
                ? MergeIntoExisting(path, item, cancellationToken)
                : BuildFullNfo(item);

            // 内容未变就不落盘。写 NFO 会改 mtime → Emby 库监控发现父目录变化 →
            // 再刷新条目 → 再次 MetadataEdit → 又写 NFO …… 形成 60 秒一轮的自激回环
            // （2026-12-06 现场：国际机场 4 部每分钟被刷新一次，每次 4×20s TMDB 超时，
            //  并且每次刷新都重新推一条 library.new）。合并是幂等的，比较内容即可断环。
            if (exists && ContentEquals(path, xml))
            {
                Logger.Info("VICETK NFO 内容未变化，跳过写入（避免 mtime 触发库监控回环）: {0}", path);
                return;
            }

            // 原子写入（临时文件 + File.Replace / File.Move）
            var tmp = path + ".vicetk_tmp";
            var encoding = new UTF8Encoding(true); // 带 BOM，与 VICETK 产物一致
            await Task.Run(() =>
            {
                File.WriteAllText(tmp, xml, encoding);
                if (exists)
                {
                    var bak = path + ".vicetk_bak";
                    File.Copy(path, bak, true);
                    File.Delete(path);
                }
                File.Move(tmp, path);
            }, cancellationToken).ConfigureAwait(false);

            Logger.Info("VICETK NFO 已写入: {0} (模式: {1})", path,
                exists ? "保护性合并(用户编辑)" : "全新写入");
        }

        /// <summary>现有 NFO 与新内容是否等价（忽略 BOM / 行尾 / 末尾空白差异）。</summary>
        private static bool ContentEquals(string path, string xml)
        {
            try
            {
                var old = File.ReadAllText(path, Encoding.UTF8);
                return Normalize(old) == Normalize(xml);
            }
            catch (IOException)
            {
                return false; // 读不了就当有差异，按原逻辑写
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
        }

        private static string Normalize(string s)
        {
            return (s ?? string.Empty)
                .TrimStart('\uFEFF')
                .Replace("\r\n", "\n")
                .TrimEnd();
        }

        /// <summary>由 Emby 调用 Save 前经 IsEnabledFor 传递；保存器接口无此参数透传，用字段暂存。</summary>
        [ThreadStatic]
        private static ItemUpdateType _lastUpdateType;

        /// <summary>供具体子类在 IsEnabledFor 中调用以记录触发源。</summary>
        protected bool CheckEnabled(BaseItem item, ItemUpdateType updateType)
        {
            _lastUpdateType = updateType;
            if (!item.IsFileProtocol)
            {
                return false;
            }
            var enabled = updateType == ItemUpdateType.MetadataEdit
                || updateType == ItemUpdateType.MetadataImport
                || updateType == ItemUpdateType.MetadataDownload;
            if (enabled)
            {
                // 可见性：让"保护跳过"有日志证据（Info 级）
                Logger.Info("VICETK NFO 保存器参与判定: item={0} updateType={1} → 启用",
                    item.Name, updateType);
            }
            return enabled;
        }

        /// <summary>保存路径（与 VICETK/官方 Nfo 命名一致）。</summary>
        protected abstract string GetSavePath(BaseItem item);

        /// <summary>读现有 NFO 为 DOM，仅更新用户可编辑字段，其余节点原样保留。</summary>
        private string MergeIntoExisting(string path, BaseItem item,
            CancellationToken cancellationToken)
        {
            var doc = new XmlDocument();
            doc.PreserveWhitespace = true;
            doc.Load(path);

            var root = doc.DocumentElement;
            if (root == null)
            {
                return BuildFullNfo(item);
            }

            SetOrReplace(doc, root, "title", item.Name);
            SetOrReplace(doc, root, "originaltitle", item.OriginalTitle);
            SetOrReplace(doc, root, "plot", item.Overview);
            SetOrReplace(doc, root, "tagline", item.Tagline);
            SetOrReplace(doc, root, "mpaa", item.OfficialRating);

            if (item.PremiereDate.HasValue)
            {
                SetOrReplace(doc, root, "premiered",
                    item.PremiereDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            }
            if (item.ProductionYear.HasValue)
            {
                SetOrReplace(doc, root, "year",
                    item.ProductionYear.Value.ToString(CultureInfo.InvariantCulture));
            }
            if (item.CommunityRating.HasValue)
            {
                SetOrReplace(doc, root, "rating",
                    item.CommunityRating.Value.ToString(CultureInfo.InvariantCulture));
            }

            // 保留既有 actors/genre/studio（VICETK 中文演员表等），不在合并模式改写它们
            // （人员存取经 ILibraryManager，成本高且 VICETK 数据优先）

            cancellationToken.ThrowIfCancellationRequested();
            return doc.OuterXml;
        }

        private static void SetOrReplace(XmlDocument doc, XmlElement root,
            string nodeName, string value)
        {
            var existing = root.SelectNodes(nodeName);
            for (var i = existing.Count - 1; i >= 0; i--)
            {
                root.RemoveChild(existing[i]);
            }
            if (string.IsNullOrEmpty(value))
            {
                return;
            }
            AppendText(doc, root, nodeName, value);
        }

        private static void AppendText(XmlDocument doc, XmlElement parent,
            string nodeName, string value)
        {
            var node = doc.CreateElement(nodeName);
            node.InnerText = value ?? string.Empty;
            parent.AppendChild(node);
        }

        /// <summary>NFO 不存在时完整写出标准 Kodi 格式。</summary>
        private string BuildFullNfo(BaseItem item)
        {
            var sb = new StringBuilder();
            var rootName = item is Episode ? "episodedetails"
                : item is Series ? "tvshow"
                : item is Season ? "season"
                : "movie";

            sb.AppendLine("<?xml version=\"1.0\" encoding=\"utf-8\" standalone=\"yes\"?>");
            sb.AppendLine("<" + rootName + ">");

            AppendLine(sb, "title", item.Name);
            if (!string.IsNullOrEmpty(item.OriginalTitle))
            {
                AppendLine(sb, "originaltitle", item.OriginalTitle);
            }
            if (!string.IsNullOrEmpty(item.Overview))
            {
                sb.Append("  <plot><![CDATA[").Append(item.Overview)
                    .AppendLine("]]></plot>");
            }
            if (!string.IsNullOrEmpty(item.Tagline))
            {
                AppendLine(sb, "tagline", item.Tagline);
            }
            if (item.PremiereDate.HasValue)
            {
                AppendLine(sb, "premiered",
                    item.PremiereDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            }
            if (item.ProductionYear.HasValue)
            {
                AppendLine(sb, "year",
                    item.ProductionYear.Value.ToString(CultureInfo.InvariantCulture));
            }
            if (item.CommunityRating.HasValue)
            {
                AppendLine(sb, "rating",
                    item.CommunityRating.Value.ToString(CultureInfo.InvariantCulture));
            }
            if (!string.IsNullOrEmpty(item.OfficialRating))
            {
                AppendLine(sb, "mpaa", item.OfficialRating);
            }
            if (item.ProviderIds != null)
            {
                foreach (var pair in item.ProviderIds)
                {
                    var attr = pair.Key.Equals("Tmdb", StringComparison.OrdinalIgnoreCase)
                        ? "tmdb"
                        : pair.Key.Equals("Imdb", StringComparison.OrdinalIgnoreCase)
                        ? "imdb" : pair.Key.ToLowerInvariant();
                    AppendAttrLine(sb, "uniqueid", attr, pair.Value);
                }
            }

            var ep = item as Episode;
            if (ep?.ParentIndexNumber != null)
            {
                AppendLine(sb, "season",
                    ep.ParentIndexNumber.Value.ToString(CultureInfo.InvariantCulture));
            }
            if (ep?.IndexNumber != null)
            {
                AppendLine(sb, "episode",
                    ep.IndexNumber.Value.ToString(CultureInfo.InvariantCulture));
            }

            var season = item as Season;
            if (season?.IndexNumber != null)
            {
                AppendLine(sb, "season",
                    season.IndexNumber.Value.ToString(CultureInfo.InvariantCulture));
            }

            if (item.Genres != null)
            {
                foreach (var g in item.Genres)
                {
                    AppendLine(sb, "genre", g);
                }
            }
            if (item.Studios != null)
            {
                foreach (var s in item.Studios)
                {
                    AppendLine(sb, "studio", s);
                }
            }

            // 标记来源，便于识别此 NFO 由 VICETK 体系管理
            sb.AppendLine("  <lockdata>true</lockdata>");
            sb.AppendLine("</" + rootName + ">");
            return sb.ToString();
        }

        private static void AppendLine(StringBuilder sb, string name, string value,
            int indent = 2)
        {
            if (string.IsNullOrEmpty(value))
            {
                return;
            }
            sb.Append(' ', indent).Append('<').Append(name).Append('>')
                .Append(Escape(value)).Append("</").Append(name).AppendLine(">");
        }

        private static void AppendAttrLine(StringBuilder sb, string name,
            string attrName, string value, int indent = 2)
        {
            if (string.IsNullOrEmpty(value))
            {
                return;
            }
            sb.Append(' ', indent).Append('<').Append(name).Append(" type=\"")
                .Append(attrName).Append("\">").Append(Escape(value))
                .Append("</").Append(name).AppendLine(">");
        }

        private static string Escape(string value)
        {
            return value
                .Replace("&", "&amp;")
                .Replace("<", "&lt;")
                .Replace(">", "&gt;");
        }
    }

    public class VicetkMovieNfoSaver : VicetkNfoSaverBase
    {
        public VicetkMovieNfoSaver(ILogManager logManager) : base(logManager)
        {
        }

        public override bool IsEnabledFor(BaseItem item, ItemUpdateType updateType)
        {
            return item is Movie && !(item is MusicVideo)
                && CheckEnabled(item, updateType);
        }

        protected override string GetSavePath(BaseItem item)
        {
            return VicetkNfoPathResolver.GetMovieNfoPath(item);
        }
    }

    public class VicetkSeriesNfoSaver : VicetkNfoSaverBase
    {
        public VicetkSeriesNfoSaver(ILogManager logManager) : base(logManager)
        {
        }

        public override bool IsEnabledFor(BaseItem item, ItemUpdateType updateType)
        {
            return item is Series && CheckEnabled(item, updateType);
        }

        protected override string GetSavePath(BaseItem item)
        {
            var dir = Path.GetDirectoryName(item.Path);
            return string.IsNullOrEmpty(dir) ? null : Path.Combine(dir, "tvshow.nfo");
        }
    }

    public class VicetkSeasonNfoSaver : VicetkNfoSaverBase
    {
        public VicetkSeasonNfoSaver(ILogManager logManager) : base(logManager)
        {
        }

        public override bool IsEnabledFor(BaseItem item, ItemUpdateType updateType)
        {
            return item is Season && CheckEnabled(item, updateType);
        }

        protected override string GetSavePath(BaseItem item)
        {
            var dir = Path.GetDirectoryName(item.Path);
            return string.IsNullOrEmpty(dir) ? null : Path.Combine(dir, "season.nfo");
        }
    }

    public class VicetkEpisodeNfoSaver : VicetkNfoSaverBase
    {
        public VicetkEpisodeNfoSaver(ILogManager logManager) : base(logManager)
        {
        }

        public override bool IsEnabledFor(BaseItem item, ItemUpdateType updateType)
        {
            return item is Episode && CheckEnabled(item, updateType);
        }

        protected override string GetSavePath(BaseItem item)
        {
            return VicetkNfoPathResolver.GetEpisodeNfoPath(item);
        }
    }

    /// <summary>NFO 路径解析（与读取侧 FindNfoFile 规则一致）。</summary>
    internal static class VicetkNfoPathResolver
    {
        public static string GetMovieNfoPath(BaseItem item)
        {
            var dir = Path.GetDirectoryName(item.Path);
            if (string.IsNullOrEmpty(dir))
            {
                return null;
            }
            var same = Path.GetFileNameWithoutExtension(item.Path) + ".nfo";
            var sameFull = Path.Combine(dir, same);
            return File.Exists(sameFull) ? sameFull : Path.Combine(dir, "movie.nfo");
        }

        public static string GetEpisodeNfoPath(BaseItem item)
        {
            var dir = Path.GetDirectoryName(item.Path);
            if (string.IsNullOrEmpty(dir))
            {
                return null;
            }
            var same = Path.GetFileNameWithoutExtension(item.Path) + ".nfo";
            var sameFull = Path.Combine(dir, same);
            if (File.Exists(sameFull))
            {
                return sameFull;
            }
            var baseName = Path.GetFileNameWithoutExtension(item.Path);
            var m = System.Text.RegularExpressions.Regex.Match(baseName,
                @"[sS](\d{1,2})[eE](\d{1,3})");
            if (!m.Success)
            {
                m = System.Text.RegularExpressions.Regex.Match(baseName, @"(\d{1,2})x(\d{1,3})");
            }
            if (m.Success)
            {
                var tag = string.Format(CultureInfo.InvariantCulture, "s{0:d2}e{1:d2}",
                    int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value));
                try
                {
                    return Directory.GetFiles(dir, "*.nfo")
                        .FirstOrDefault(n => System.Text.RegularExpressions.Regex.IsMatch(
                            Path.GetFileName(n), tag,
                            System.Text.RegularExpressions.RegexOptions.IgnoreCase));
                }
                catch (IOException)
                {
                    return null;
                }
            }
            return null;
        }
    }
}
