using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Serialization;

namespace Emby.Plugin.Link
{
    /// <summary>
    /// VICETK NFO 元数据提供器（核心实现，通用解析逻辑）。
    /// 对齐 ETK MediaInfo Bridge 的用户可见行为：出现在媒体库"获取器"下拉中，
    /// 数据源为 VICETK 刮削落盘的标准 Kodi 格式 NFO（plot/actor/tmdbid/海报）。
    /// </summary>
    public abstract class VicetkNfoProviderBase
    {
        protected readonly ILogger Logger;

        protected VicetkNfoProviderBase(ILogManager logManager)
        {
            Logger = logManager.GetLogger("VicetkNfo");
        }

        public virtual string Name => "VICETK NFO";

        // 排在 TheMovieDb 之前，本地 NFO 优先（对齐 ETK 的 -1000 强制优先策略）
        public int Order => -100;

        /// <summary>
        /// 按条目路径定位 NFO（VICETK 命名：与视频同名 .nfo、movie.nfo、
        /// tvshow.nfo、season.nfo，以及 episode 的 {title} SxxExx .nfo）。
        /// </summary>
        protected string FindNfoFile(string itemPath, BaseItem itemTypeSample)
        {
            if (string.IsNullOrEmpty(itemPath) || !File.Exists(itemPath))
            {
                return null;
            }

            var dir = Path.GetDirectoryName(itemPath);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
            {
                return null;
            }

            var isEpisode = itemTypeSample is Episode;
            var isSeason = itemTypeSample is Season;
            var isSeries = itemTypeSample is Series;
            var baseName = Path.GetFileNameWithoutExtension(itemPath);

            var candidates = new List<string>();

            if (isEpisode)
            {
                candidates.Add(baseName + ".nfo");
                candidates.Add(FindEpisodeNfo(dir, baseName));
            }
            else if (isSeason)
            {
                candidates.Add("season.nfo");
                candidates.Add(baseName + ".nfo");
            }
            else if (isSeries)
            {
                candidates.Add("tvshow.nfo");
            }
            else
            {
                candidates.Add(baseName + ".nfo");
                candidates.Add("movie.nfo");
            }

            foreach (var c in candidates)
            {
                if (c == null)
                {
                    continue;
                }
                var full = Path.Combine(dir, c);
                if (File.Exists(full))
                {
                    return full;
                }
            }
            return null;
        }

        /// <summary>集匹配：目录内 .nfo 文件名含同名季集标记（SxxExx 或 数字x数字）。</summary>
        private static string FindEpisodeNfo(string dir, string videoBaseName)
        {
            var m = Regex.Match(videoBaseName, @"[sS](\d{1,2})[eE](\d{1,3})");
            string tag;
            if (m.Success)
            {
                tag = string.Format(CultureInfo.InvariantCulture, "s{0:d2}e{1:d2}",
                    int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value));
            }
            else
            {
                m = Regex.Match(videoBaseName, @"(\d{1,2})x(\d{1,3})");
                if (!m.Success)
                {
                    return null;
                }
                tag = string.Format(CultureInfo.InvariantCulture, "s{0:d2}e{1:d2}",
                    int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value));
            }

            try
            {
                return Directory.GetFiles(dir, "*.nfo")
                    .FirstOrDefault(n =>
                        Regex.IsMatch(Path.GetFileName(n), tag, RegexOptions.IgnoreCase));
            }
            catch (IOException)
            {
                return null;
            }
        }

        /// <summary>解析 NFO 并填充结果。返回是否命中。</summary>
        protected bool ParseNfo(string nfoPath, BaseItem item,
            MediaBrowser.Controller.Providers.BaseMetadataResult result)
        {
            try
            {
                var settings = new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Ignore,
                    XmlResolver = null,
                    IgnoreComments = true
                };

                using (var stream = File.OpenRead(nfoPath))
                using (var reader = XmlReader.Create(stream, settings))
                {
                    MapXmlToItem(reader, item, result);
                }

                result.HasMetadata = true;
                result.Provider = Name;
                result.ResultLanguage = "zh-CN";

                Logger.Debug("VICETK NFO 命中: {0}", nfoPath);
                return true;
            }
            catch (XmlException ex)
            {
                Logger.Error("VICETK NFO 解析失败 {0}: {1}", nfoPath, ex.Message);
            }
            catch (IOException ex)
            {
                Logger.Error("VICETK NFO 读取失败 {0}: {1}", nfoPath, ex.Message);
            }
            return false;
        }

        private void MapXmlToItem(XmlReader reader, BaseItem item,
            MediaBrowser.Controller.Providers.BaseMetadataResult result)
        {
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.Element && reader.Depth == 0)
                {
                    break;
                }
            }

            var people = new List<PersonInfo>();
            var studios = new List<string>();
            var genres = new List<string>();
            var tags = new List<string>();

            int? seasonNum = null;
            int? episodeNum = null;

            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element)
                {
                    continue;
                }

                var name = reader.LocalName;
                if (name == "actor")
                {
                    var sub = reader.ReadSubtree();
                    var person = ParseActor(sub);
                    if (person != null)
                    {
                        people.Add(person);
                    }
                    continue;
                }

                switch (name)
                {
                    case "title":
                        item.Name = ReadString(reader);
                        break;
                    case "originaltitle":
                        item.OriginalTitle = ReadString(reader);
                        break;
                    case "plot":
                        item.Overview = ReadString(reader);
                        break;
                    case "outline":
                        if (string.IsNullOrEmpty(item.Overview))
                        {
                            item.Overview = ReadString(reader);
                        }
                        break;
                    case "tagline":
                        item.Tagline = ReadString(reader);
                        break;
                    case "premiered":
                    case "releasedate":
                        if (DateTime.TryParse(ReadString(reader), CultureInfo.InvariantCulture,
                            DateTimeStyles.None, out var pd))
                        {
                            item.PremiereDate = pd;
                        }
                        break;
                    case "year":
                        if (item.PremiereDate == null &&
                            int.TryParse(ReadString(reader), out var y) &&
                            y > 1880 && y < 2100)
                        {
                            item.ProductionYear = y;
                        }
                        break;
                    case "rating":
                        if (float.TryParse(ReadString(reader), NumberStyles.Float,
                            CultureInfo.InvariantCulture, out var r))
                        {
                            item.CommunityRating = r;
                        }
                        break;
                    case "runtime":
                        if (int.TryParse(ReadString(reader), out var mi))
                        {
                            item.RunTimeTicks = TimeSpan.FromMinutes(mi).Ticks;
                        }
                        break;
                    case "mpaa":
                        item.OfficialRating = ReadString(reader);
                        break;
                    case "tmdbid":
                        SetProviderId(item, "Tmdb", ReadString(reader));
                        break;
                    case "imdbid":
                        SetProviderId(item, "Imdb", ReadString(reader));
                        break;
                    case "uniqueid":
                        {
                            var type = reader.GetAttribute("type");
                            var value = reader.ReadElementContentAsString();
                            if (!string.IsNullOrWhiteSpace(type) &&
                                !string.IsNullOrWhiteSpace(value))
                            {
                                var key = type.Equals("tmdb", StringComparison.OrdinalIgnoreCase)
                                    ? "Tmdb"
                                    : type.Equals("imdb", StringComparison.OrdinalIgnoreCase)
                                    ? "Imdb" : type;
                                SetProviderId(item, key, value);
                            }
                            break;
                        }
                    case "season":
                        if (int.TryParse(ReadString(reader), out var s))
                        {
                            seasonNum = s;
                        }
                        break;
                    case "episode":
                        if (int.TryParse(ReadString(reader), out var e))
                        {
                            episodeNum = e;
                        }
                        break;
                    case "studio":
                        var st = ReadString(reader);
                        if (!string.IsNullOrWhiteSpace(st))
                        {
                            studios.Add(st.Trim());
                        }
                        break;
                    case "genre":
                        var g = ReadString(reader);
                        if (!string.IsNullOrWhiteSpace(g))
                        {
                            genres.Add(g.Trim());
                        }
                        break;
                    case "tag":
                        var tg = ReadString(reader);
                        if (!string.IsNullOrWhiteSpace(tg))
                        {
                            tags.Add(tg.Trim());
                        }
                        break;
                    case "id":
                        if (!item.ProviderIds.ContainsKey("Imdb"))
                        {
                            var old = ReadString(reader);
                            if (!string.IsNullOrWhiteSpace(old) && old.StartsWith("tt"))
                            {
                                item.ProviderIds["Imdb"] = old.Trim();
                            }
                        }
                        break;
                    default:
                        reader.Skip();
                        break;
                }
            }

            if (people.Count > 0)
            {
                result.ResetPeople();
                foreach (var p in people)
                {
                    result.AddPerson(p);
                }
            }
            if (studios.Count > 0)
            {
                item.Studios = studios.ToArray();
            }
            if (genres.Count > 0)
            {
                item.Genres = genres.ToArray();
            }
            if (tags.Count > 0)
            {
                item.Tags = tags.ToArray();
            }

            var ep = item as Episode;
            if (ep != null)
            {
                if (seasonNum.HasValue)
                {
                    ep.ParentIndexNumber = seasonNum.Value;
                }
                if (episodeNum.HasValue)
                {
                    ep.IndexNumber = episodeNum.Value;
                }
            }

            var season = item as Season;
            if (season != null && seasonNum.HasValue)
            {
                season.IndexNumber = seasonNum.Value;
            }
        }

        private static void SetProviderId(BaseItem item, string key, string value)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                item.ProviderIds[key] = value.Trim();
            }
        }

        private static string ReadString(XmlReader reader)
        {
            var s = reader.ReadElementContentAsString();
            return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        }

        private static PersonInfo ParseActor(XmlReader reader)
        {
            var p = new PersonInfo();
            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element)
                {
                    continue;
                }
                switch (reader.LocalName)
                {
                    case "name":
                        p.Name = reader.ReadElementContentAsString().Trim();
                        break;
                    case "role":
                        p.Role = reader.ReadElementContentAsString().Trim();
                        break;
                    case "type":
                        var t = reader.ReadElementContentAsString().Trim();
                        if (t.Equals("Director", StringComparison.OrdinalIgnoreCase))
                        {
                            p.Type = PersonType.Director;
                        }
                        else if (t.Equals("Writer", StringComparison.OrdinalIgnoreCase))
                        {
                            p.Type = PersonType.Writer;
                        }
                        else
                        {
                            p.Type = PersonType.Actor;
                        }
                        break;
                    case "tmdbid":
                        var id = reader.ReadElementContentAsString().Trim();
                        if (!string.IsNullOrWhiteSpace(id))
                        {
                            p.ProviderIds["Tmdb"] = id;
                        }
                        break;
                    default:
                        reader.Skip();
                        break;
                }
            }
            return string.IsNullOrWhiteSpace(p.Name) ? null : p;
        }
    }
}
