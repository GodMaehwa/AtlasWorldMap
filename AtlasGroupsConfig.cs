namespace AtlasWorldMap
{
    using System.Globalization;
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using SkiaSharp;

    internal sealed record MyGroupInfo(string Name, bool Locked, bool DrawPaths, float LineThickness, int ActiveRules);

    internal sealed record MyGroupItemInfo(string Key, string Label, SKColor Color, bool DefaultEnabled, int MaxHops);

    internal sealed record MyGroupDetail(
        string Name, bool Locked, bool DefaultEnabled, float LineThickness, MyGroupItemInfo[] Items);

    internal sealed record GroupRouteMatch(
        string GroupName, string ItemKey, string Reason, SKColor Color, float Thickness, int MaxHops);

    internal sealed class MapCatalogEntry
    {
        public string Name { get; init; } = string.Empty;
        public string Type { get; init; } = "normal";
        public HashSet<string> Tags { get; init; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> Translates { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    }

    internal sealed class AtlasGroupsConfig
    {
        private const string StatMatchPrefix = "stat:";
        private const string RecruitMatchPrefix = "recruit:";

        private readonly object gate = new();
        private DateTime lastAtlasSettingsUtc = DateTime.MinValue;
        private bool catalogsLoaded;
        private string atlasDirectory = string.Empty;

        private List<RawContentGroup> groups = new();
        private readonly Dictionary<string, MapCatalogEntry> mapsById = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Dictionary<string, string>> contentTranslatesByName = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> modNameByStat = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<uint, string> modStatById = new();
        private readonly Dictionary<string, Dictionary<string, string>> expModLocaleByLang = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<int, string> recruitRowToTroopId = new();
        private readonly Dictionary<string, (string Name, int Veterancy)> troopDisplayById = new(StringComparer.OrdinalIgnoreCase);

        public int ConfigVersion { get; private set; }

        public static string ItemOverrideKey(string groupName, string itemKey) => $"{groupName}\0{itemKey}";

        public void EnsureLoaded(string atlasPluginDir)
        {
            if (string.IsNullOrEmpty(atlasPluginDir))
                return;

            lock (this.gate)
            {
                this.atlasDirectory = atlasPluginDir;
                if (!this.catalogsLoaded)
                {
                    this.catalogsLoaded = true;
                    this.LoadMapsCatalog(Path.Join(atlasPluginDir, "json", "maps.json"));
                    this.LoadMapContentCatalog(Path.Join(atlasPluginDir, "json", "mapcontent.json"));
                    this.LoadExpeditionMods(Path.Join(atlasPluginDir, "json", "expeditionmods.json"));
                    this.LoadConquerorsCatalog(Path.Join(atlasPluginDir, "json", "conquerors.json"));
                }

                var settingsPath = Path.Join(atlasPluginDir, "config", "settings.txt");
                if (!File.Exists(settingsPath))
                {
                    if (this.groups.Count > 0)
                    {
                        this.groups = new();
                        this.lastAtlasSettingsUtc = DateTime.MinValue;
                        this.ConfigVersion++;
                    }
                    return;
                }

                var mtime = File.GetLastWriteTimeUtc(settingsPath);
                if (mtime == this.lastAtlasSettingsUtc)
                    return;

                if (TryReadContentGroups(settingsPath, out var parsed))
                {
                    this.groups = parsed;
                    this.lastAtlasSettingsUtc = mtime;
                    this.ConfigVersion++;
                }
            }
        }

        public string? TryResolveRecruitId(byte recruitRow)
        {
            lock (this.gate)
                return this.recruitRowToTroopId.TryGetValue(recruitRow, out var id) ? id : null;
        }

        public string? TryResolveExpeditionStat(uint statId)
        {
            lock (this.gate)
                return this.modStatById.TryGetValue(statId, out var stat) ? stat : null;
        }

        public MyGroupInfo[] GetGroups(bool includePresets)
        {
            lock (this.gate)
            {
                var list = new List<MyGroupInfo>(this.groups.Count);
                foreach (var g in this.groups)
                {
                    if (!includePresets && g.Locked)
                        continue;
                    int active = g.Contents?.Count(e => e != null && e.DrawPath) ?? 0;
                    list.Add(new MyGroupInfo(
                        string.IsNullOrWhiteSpace(g.Name) ? "(unnamed)" : g.Name,
                        g.Locked,
                        g.DrawPaths,
                        g.LineThickness > 0 ? g.LineThickness : 1f,
                        active));
                }
                return list.ToArray();
            }
        }

        public MyGroupDetail[] GetGroupDetails(bool includePresets, string language)
        {
            lock (this.gate)
            {
                var list = new List<MyGroupDetail>(this.groups.Count);
                foreach (var g in this.groups)
                {
                    if (!includePresets && g.Locked)
                        continue;
                    var groupName = string.IsNullOrWhiteSpace(g.Name) ? "(unnamed)" : g.Name;
                    var items = new List<MyGroupItemInfo>(g.Contents?.Count ?? 0);
                    if (g.Contents != null)
                    {
                        foreach (var entry in g.Contents)
                        {
                            if (entry == null)
                                continue;
                            var itemKey = EntryKey(entry);
                            if (string.IsNullOrEmpty(itemKey))
                                continue;
                            items.Add(new MyGroupItemInfo(
                                itemKey,
                                this.ResolveEntryLabel(entry, language),
                                EntryColor(entry),
                                entry.DrawPath,
                                Math.Max(0, entry.MaxHops)));
                        }
                    }

                    list.Add(new MyGroupDetail(
                        groupName,
                        g.Locked,
                        g.DrawPaths,
                        g.LineThickness > 0 ? g.LineThickness : 1f,
                        items.ToArray()));
                }
                return list.ToArray();
            }
        }

        public List<GroupRouteMatch> GetMatchingRules(
            AtlasNode node,
            bool includePresets,
            IReadOnlyDictionary<string, bool> groupOverrides,
            IReadOnlyDictionary<string, bool> itemOverrides,
            string language)
        {
            var matches = new List<GroupRouteMatch>();
            lock (this.gate)
            {
                if (this.groups.Count == 0)
                    return matches;

                this.mapsById.TryGetValue(node.MapId, out var mapInfo);
                foreach (var grp in this.groups)
                {
                    if (!includePresets && grp.Locked)
                        continue;
                    if (grp.Contents is not { Count: > 0 })
                        continue;
                    var groupName = string.IsNullOrWhiteSpace(grp.Name) ? "(unnamed)" : grp.Name;
                    bool groupEnabled = groupOverrides.TryGetValue(groupName, out var gOv) ? gOv : grp.DrawPaths;
                    if (!groupEnabled)
                        continue;

                    foreach (var entry in grp.Contents)
                    {
                        if (entry == null)
                            continue;
                        var itemKey = EntryKey(entry);
                        if (string.IsNullOrEmpty(itemKey))
                            continue;
                        bool itemEnabled = itemOverrides.TryGetValue(ItemOverrideKey(groupName, itemKey), out var iOv)
                            ? iOv
                            : entry.DrawPath;
                        if (!itemEnabled)
                            continue;
                        if (!this.EntryMatches(entry, node, mapInfo, language, out var reason))
                            continue;

                        float thickness = grp.LineThickness > 0
                            ? grp.LineThickness
                            : entry.LineThickness > 0 ? entry.LineThickness : 1f;

                        matches.Add(new GroupRouteMatch(
                            groupName,
                            itemKey,
                            reason,
                            EntryColor(entry),
                            thickness,
                            Math.Max(0, entry.MaxHops)));
                    }
                }

                return matches;
            }
        }

        private static string EntryKey(RawContentEntry entry) =>
            !string.IsNullOrEmpty(entry.Match) ? entry.Match : (entry.ContentName ?? string.Empty);

        private static SKColor EntryColor(RawContentEntry entry)
        {
            var c = entry.LineColor;
            byte r = FloatToByte(c?.X ?? 1f);
            byte g = FloatToByte(c?.Y ?? 0.85f);
            byte b = FloatToByte(c?.Z ?? 0.2f);
            byte a = FloatToByte(c?.W ?? 1f);
            return new SKColor(r, g, b, Math.Max((byte)180, a));
        }

        private string ResolveEntryLabel(RawContentEntry entry, string language)
        {
            if (!string.IsNullOrEmpty(entry.Match))
            {
                var spec = entry.Match;
                if (spec.StartsWith(StatMatchPrefix, StringComparison.OrdinalIgnoreCase))
                    return this.ResolveExpeditionModName(spec[StatMatchPrefix.Length..], language);
                if (spec.StartsWith(RecruitMatchPrefix, StringComparison.OrdinalIgnoreCase))
                    return this.FormatTroopReason(spec[RecruitMatchPrefix.Length..]);

                int colon = spec.IndexOf(':');
                if (colon > 0)
                {
                    var kind = spec[..colon];
                    var val = spec[(colon + 1)..];
                    if (kind.Equals("id", StringComparison.OrdinalIgnoreCase))
                        return this.ResolveMapName(val, language);
                    if (kind.Equals("name", StringComparison.OrdinalIgnoreCase))
                        return this.ResolveMapNameByEnglish(val, language);
                    return val;
                }
                return spec;
            }

            return !string.IsNullOrEmpty(entry.ContentName)
                ? this.ResolveContentName(entry.ContentName, language)
                : string.Empty;
        }

        private bool EntryMatches(
            RawContentEntry entry,
            AtlasNode node,
            MapCatalogEntry? mapInfo,
            string language,
            out string reason)
        {
            reason = string.Empty;
            if (!string.IsNullOrEmpty(entry.Match))
            {
                var spec = entry.Match;
                if (spec.StartsWith(StatMatchPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    var statName = spec[StatMatchPrefix.Length..];
                    if (node.ExpeditionStats is not { Length: > 0 })
                        return false;
                    foreach (var s in node.ExpeditionStats)
                    {
                        if (string.Equals(s, statName, StringComparison.OrdinalIgnoreCase))
                        {
                            reason = this.ResolveExpeditionModName(statName, language);
                            return true;
                        }
                    }
                    return false;
                }

                if (spec.StartsWith(RecruitMatchPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    var troopId = spec[RecruitMatchPrefix.Length..];
                    if (string.IsNullOrEmpty(node.RecruitId) ||
                        !string.Equals(node.RecruitId, troopId, StringComparison.OrdinalIgnoreCase))
                        return false;

                    reason = this.FormatTroopReason(troopId);
                    return true;
                }

                int colon = spec.IndexOf(':');
                if (colon <= 0)
                    return false;
                var kind = spec[..colon];
                var val = spec[(colon + 1)..];
                var matched = kind.ToLowerInvariant() switch
                {
                    "id" => string.Equals(node.MapId, val, StringComparison.OrdinalIgnoreCase),
                    "name" => mapInfo != null
                        ? string.Equals(mapInfo.Name, val, StringComparison.OrdinalIgnoreCase)
                        : string.Equals(node.DisplayName, val, StringComparison.OrdinalIgnoreCase),
                    "tag" => mapInfo != null && mapInfo.Tags.Contains(val),
                    "type" => string.Equals(mapInfo?.Type ?? "normal", val, StringComparison.OrdinalIgnoreCase),
                    _ => false,
                };
                if (!matched)
                    return false;

                reason = kind.Equals("id", StringComparison.OrdinalIgnoreCase)
                    ? this.ResolveMapName(val, language)
                    : kind.Equals("name", StringComparison.OrdinalIgnoreCase)
                        ? this.ResolveMapNameByEnglish(val, language)
                        : val;
                return true;
            }

            if (string.IsNullOrEmpty(entry.ContentName))
                return false;

            foreach (var badge in node.Badges)
            {
                var effective = EffectiveContentName(badge.Name, mapInfo);
                if (ContentNamesMatch(effective, entry.ContentName))
                {
                    reason = this.ResolveContentName(entry.ContentName, language);
                    return true;
                }
            }

            if (node.Effects is { Length: > 0 })
            {
                foreach (var eff in node.Effects)
                {
                    var effective = EffectiveContentName(eff, mapInfo);
                    if (ContentNamesMatch(effective, entry.ContentName))
                    {
                        reason = this.ResolveContentName(entry.ContentName, language);
                        return true;
                    }
                }
            }

            return false;
        }

        private static string EffectiveContentName(string rawName, MapCatalogEntry? mapInfo)
        {
            if (!string.Equals(rawName, "Powerful Map Boss", StringComparison.OrdinalIgnoreCase) || mapInfo == null)
                return rawName;
            if (mapInfo.Tags.Contains("pinnacle"))
                return "Pinnacle Map Boss";
            return mapInfo.Tags.Contains("deadlyboss") ? "Deadly Map Boss" : rawName;
        }

        private static bool ContentNamesMatch(string effectiveNodeContent, string ruleContentName)
        {
            if (string.Equals(effectiveNodeContent, ruleContentName, StringComparison.OrdinalIgnoreCase))
                return true;
            return IsBehemothAlias(effectiveNodeContent) && IsBehemothAlias(ruleContentName);
        }

        private static bool IsBehemothAlias(string name) =>
            string.Equals(name, "Monstrous Treasure", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, "Behemoth's Bounty", StringComparison.OrdinalIgnoreCase);

        private string ResolveContentName(string contentName, string language)
        {
            if (!string.IsNullOrEmpty(language) &&
                !string.Equals(language, "english", StringComparison.OrdinalIgnoreCase) &&
                this.contentTranslatesByName.TryGetValue(contentName, out var translates) &&
                translates.TryGetValue(language, out var localized) &&
                localized.Length > 0)
            {
                return localized;
            }
            return contentName;
        }

        private string ResolveExpeditionModName(string statName, string language)
        {
            if (!string.IsNullOrEmpty(language) &&
                !string.Equals(language, "english", StringComparison.OrdinalIgnoreCase))
            {
                var expMap = this.GetExpModLocale(language);
                if (expMap.TryGetValue(statName, out var localized) && localized.Length > 0)
                    return localized;
            }
            return this.modNameByStat.TryGetValue(statName, out var label) ? label : statName;
        }

        private Dictionary<string, string> GetExpModLocale(string language)
        {
            if (this.expModLocaleByLang.TryGetValue(language, out var cached))
                return cached;

            cached = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            this.expModLocaleByLang[language] = cached;
            if (string.IsNullOrEmpty(this.atlasDirectory))
                return cached;

            var code = LocalizationFileForLanguage(language);
            if (code == null)
                return cached;

            var path = Path.Join(this.atlasDirectory, "Localization", code + ".json");
            if (!File.Exists(path))
                return cached;

            try
            {
                const string prefix = "atlas.expmod.";
                var root = JObject.Parse(File.ReadAllText(path));
                foreach (var prop in root.Properties())
                {
                    if (!prop.Name.StartsWith(prefix, StringComparison.Ordinal))
                        continue;
                    var val = prop.Value?.ToString();
                    if (!string.IsNullOrWhiteSpace(val))
                        cached[prop.Name[prefix.Length..]] = val;
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
            }

            return cached;
        }

        private static string? LocalizationFileForLanguage(string language) => language.ToLowerInvariant() switch
        {
            "russian" => "ru-RU",
            "korean" => "ko-KR",
            "japanese" => "ja-JP",
            "french" => "fr-FR",
            "german" => "de-DE",
            "spanish" => "es-ES",
            "portuguese" => "pt-BR",
            "thai" => "th-TH",
            "traditional chinese" => "zh-Hant",
            "english" => "en-US",
            _ => null,
        };

        private string FormatTroopReason(string troopId)
        {
            if (!this.troopDisplayById.TryGetValue(troopId, out var info) || string.IsNullOrEmpty(info.Name))
                return troopId;
            return info.Veterancy switch
            {
                1 => info.Name + " (V)",
                2 => info.Name + " (E)",
                _ => info.Name,
            };
        }

        private string ResolveMapName(string mapId, string language)
        {
            if (this.mapsById.TryGetValue(mapId, out var info))
            {
                if (!string.IsNullOrEmpty(language) && info.Translates.TryGetValue(language, out var localized) && localized.Length > 0)
                    return localized;
                if (info.Name.Length > 0)
                    return info.Name;
            }
            return mapId;
        }

        private string ResolveMapNameByEnglish(string englishName, string language)
        {
            if (!string.IsNullOrEmpty(language) && !string.Equals(language, "english", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var info in this.mapsById.Values)
                {
                    if (string.Equals(info.Name, englishName, StringComparison.OrdinalIgnoreCase) &&
                        info.Translates.TryGetValue(language, out var localized) && localized.Length > 0)
                        return localized;
                }
            }
            return englishName;
        }

        private static byte FloatToByte(float v) => (byte)Math.Clamp((int)MathF.Round(v * 255f), 0, 255);

        private static bool TryReadContentGroups(string path, out List<RawContentGroup> result)
        {
            result = new();
            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    using var reader = new StreamReader(stream);
                    var text = reader.ReadToEnd();
                    if (string.IsNullOrWhiteSpace(text))
                        return false;
                    var root = JObject.Parse(text);
                    if (root["ContentGroups"] is JArray arr)
                        result = arr.ToObject<List<RawContentGroup>>() ?? new();
                    return true;
                }
                catch (IOException) when (attempt == 0)
                {
                    Thread.Sleep(10);
                }
                catch (Exception ex) when (ex is IOException or JsonException)
                {
                    return false;
                }
            }
            return false;
        }

        private void LoadMapsCatalog(string path)
        {
            this.mapsById.Clear();
            if (!File.Exists(path))
                return;
            try
            {
                var root = JObject.Parse(File.ReadAllText(path));
                foreach (var prop in root.Properties())
                {
                    if (prop.Value is not JObject obj)
                        continue;
                    var tags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    if (obj["tags"] is JArray tagArr)
                        foreach (var t in tagArr)
                            if (t?.ToString() is { Length: > 0 } ts) tags.Add(ts);

                    var translates = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    if (obj["translates"] is JObject trObj)
                        foreach (var tr in trObj.Properties())
                            if (tr.Value?.ToString() is { Length: > 0 } s) translates[tr.Name] = s;

                    this.mapsById[prop.Name] = new MapCatalogEntry
                    {
                        Name = obj["name"]?.ToString() ?? string.Empty,
                        Type = obj["type"]?.ToString() ?? "normal",
                        Tags = tags,
                        Translates = translates,
                    };
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
            }
        }

        private void LoadMapContentCatalog(string path)
        {
            this.contentTranslatesByName.Clear();
            if (!File.Exists(path))
                return;
            try
            {
                var root = JObject.Parse(File.ReadAllText(path));
                foreach (var prop in root.Properties())
                {
                    if (prop.Value is not JObject obj)
                        continue;
                    var name = obj["name"]?.ToString();
                    if (string.IsNullOrWhiteSpace(name))
                        continue;
                    if (obj["translates"] is not JObject trObj)
                        continue;

                    if (!this.contentTranslatesByName.TryGetValue(name, out var map))
                    {
                        map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        this.contentTranslatesByName[name] = map;
                    }

                    foreach (var tr in trObj.Properties())
                    {
                        if (tr.Value is JObject entryObj &&
                            entryObj["name"]?.ToString() is { Length: > 0 } localizedName)
                        {
                            map[tr.Name] = localizedName;
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
            }
        }

        private void LoadExpeditionMods(string path)
        {
            this.modNameByStat.Clear();
            this.modStatById.Clear();
            if (!File.Exists(path))
                return;
            try
            {
                var root = JObject.Parse(File.ReadAllText(path));
                foreach (var prop in root.Properties())
                {
                    if (!uint.TryParse(prop.Name, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint statId))
                        continue;
                    if (prop.Value is not JObject obj)
                        continue;
                    var stat = obj["stat"]?.ToString() ?? string.Empty;
                    var name = obj["name"]?.ToString() ?? stat;
                    if (stat.Length == 0)
                        continue;
                    this.modStatById[statId] = stat;
                    this.modNameByStat[stat] = name;
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
            }
        }

        private void LoadConquerorsCatalog(string path)
        {
            this.recruitRowToTroopId.Clear();
            this.troopDisplayById.Clear();
            if (!File.Exists(path))
                return;
            try
            {
                var root = JObject.Parse(File.ReadAllText(path));
                var rowToId = new Dictionary<int, string>();
                if (root["troops"] is JArray troops)
                {
                    foreach (var item in troops)
                    {
                        int row = item["row"]?.Value<int>() ?? -1;
                        var id = item["id"]?.ToString() ?? string.Empty;
                        var name = item["name"]?.ToString() ?? id;
                        int vet = item["veterancy"]?.Value<int>() ?? 0;
                        if (row >= 0 && id.Length > 0)
                        {
                            rowToId[row] = id;
                            this.troopDisplayById[id] = (name, vet);
                        }
                    }
                }

                if (root["recruits"] is JArray recruits)
                {
                    foreach (var item in recruits)
                    {
                        int recRow = item["row"]?.Value<int>() ?? -1;
                        int troopRow = item["troop"]?.Value<int>() ?? -1;
                        if (recRow >= 0 && rowToId.TryGetValue(troopRow, out var troopId))
                            this.recruitRowToTroopId[recRow] = troopId;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
            }
        }

        private sealed class RawContentGroup
        {
            public string Name { get; set; } = string.Empty;
            public bool DrawPaths { get; set; } = true;
            public bool Locked { get; set; }
            public float LineThickness { get; set; } = 1f;
            public List<RawContentEntry> Contents { get; set; } = new();
        }

        private sealed class RawContentEntry
        {
            public string ContentName { get; set; } = string.Empty;
            public RawVec4? LineColor { get; set; }
            public float LineThickness { get; set; } = 1f;
            public bool DrawPath { get; set; } = true;
            public int MaxHops { get; set; }
            public string? Match { get; set; }
        }

        private sealed class RawVec4
        {
            public float X { get; set; }
            public float Y { get; set; }
            public float Z { get; set; }
            public float W { get; set; }
        }
    }
}
