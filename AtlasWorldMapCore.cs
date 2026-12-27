namespace AtlasWorldMap
{
    using System.Numerics;
    using GameHelper;
    using GameHelper.Localization;
    using GameHelper.Plugin;
    using GameHelper.RemoteEnums;
    using GameHelper.RemoteObjects.Components;
    using GameHelper.Utils;
    using ImGuiNET;
    using Newtonsoft.Json;

    public sealed class AtlasWorldMapSettings : IPSettings
    {
        public bool ShowNames = true;
        public bool ShowContents = true;
        public bool ShowConnections = true;
        public bool ShowFog = true;
        public bool HideCompletedNames;

        public bool ShowHops = true;

        public string Highlight = string.Empty;

        public bool ShowMyGroupRoutes = true;
        public bool MyGroupsIncludePresets = false;
        public int MyGroupsMaxPerRule = 0;
        public List<string> DisabledMyGroups = new();
        public bool MyGroupsHudExpanded = true;
        public Dictionary<string, bool> MyGroupOverrides = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, bool> MyGroupItemOverrides = new(StringComparer.OrdinalIgnoreCase);
        public List<string> CollapsedHudGroups = new();

        public bool ShowMapWindow = true;
        public int MapWindowX;
        public int MapWindowY;
        public int MapWindowWidth;
        public int MapWindowHeight;
    }

    public sealed class AtlasWorldMapCore : PCore<AtlasWorldMapSettings>
    {
        private const int CollectIntervalMs = 500;
        private const int StoreIntervalMs = 30_000;
        private const int ConfirmClearMs = 3000;
        private const int LocateIntervalMs = 66;
        private const int SceneIntervalMs = 2000;

        private readonly AtlasCollector collector = new();
        private readonly AtlasGroupsConfig groupsConfig = new();
        private string character = string.Empty;
        private long nextCollect;
        private long nextStore;
        private long confirmClearUntil;
        private bool atlasWasOpen;
        private bool storeBlocked;
        private Task? store;
        private readonly AtlasViewLocator locator = new();
        private AtlasMapWindow? mapWindow;
        private Task<AtlasScene>? sceneBuild;
        private string sceneKey = string.Empty;
        private long nextScene;
        private long nextLocate;
        private long nextGroupsCheck;
        private string lastHudKey = string.Empty;
        private GroupRoute[] lastGroupRoutes = Array.Empty<GroupRoute>();
        private Vector2? pendingOpenFocusGrid;

        private string SettingsPath => Path.Join(this.DllDirectory, "config", "settings.txt");

        private string AtlasPluginDirectory =>
            Path.Join(Path.GetDirectoryName(this.DllDirectory.TrimEnd('\\', '/')) ?? string.Empty, "Atlas");

        public override void OnEnable(bool isGameOpened)
        {
            if (File.Exists(this.SettingsPath))
            {
                this.Settings = JsonConvert.DeserializeObject<AtlasWorldMapSettings>(File.ReadAllText(this.SettingsPath)) ?? new();
            }

            this.Settings.MyGroupOverrides = new Dictionary<string, bool>(
                this.Settings.MyGroupOverrides ?? new(), StringComparer.OrdinalIgnoreCase);
            this.Settings.MyGroupItemOverrides = new Dictionary<string, bool>(
                this.Settings.MyGroupItemOverrides ?? new(), StringComparer.OrdinalIgnoreCase);
            this.Settings.CollapsedHudGroups ??= new();
            this.Settings.DisabledMyGroups ??= new();
            if (this.Settings.DisabledMyGroups.Count > 0)
            {
                foreach (var name in this.Settings.DisabledMyGroups)
                {
                    if (!string.IsNullOrWhiteSpace(name))
                        this.Settings.MyGroupOverrides.TryAdd(name, false);
                }
                this.Settings.DisabledMyGroups.Clear();
            }
        }

        public override void OnDisable()
        {
            this.CloseMapWindow();
            this.locator.Reset();
            this.StoreNow();
            this.collector.Clear();
            this.character = string.Empty;
        }

        public override void SaveSettings()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(this.SettingsPath)!);
            File.WriteAllText(this.SettingsPath, JsonConvert.SerializeObject(this.Settings, Formatting.Indented));
        }

        public override void DrawSettings()
        {
            ImGui.TextWrapped(this.PluginText.T("settings.help",
                "Records the positions of the maps on your Atlas and shows them in a window. The window is not an overlay and can be placed outside the game screen."));
            ImGui.Separator();
            this.DrawControls();
        }

        public override void DrawUI()
        {
            var state = Core.States.InGameStateObject;
            var ui = state.GameUi;
            var now = Environment.TickCount64;
            var inGame = Core.States.GameCurrentState == GameStateTypes.InGameState;
            var atlasOpen = inGame && ui.Atlas.IsVisible;
            if (this.atlasWasOpen && !atlasOpen) this.nextStore = 0;
            this.atlasWasOpen = atlasOpen;
            this.StoreInBackground(now);
            this.UpdateMapWindow(now);
            if (!inGame) return;

            if (now >= this.nextCollect)
            {
                this.nextCollect = now + CollectIntervalMs;
                this.groupsConfig.EnsureLoaded(this.AtlasPluginDirectory);
                if (state.CurrentAreaInstance.Player.TryGetComponent<Player>(out var player) &&
                    player.Name.Length > 0 && player.Name != this.character)
                {
                    this.SwitchCharacter(player.Name);
                }

                if (atlasOpen && this.character.Length > 0) this.collector.Collect(ui, ImGui.GetIO().DisplaySize, this.groupsConfig);
                if (atlasOpen && this.mapWindow != null) this.locator.UpdateIndex(ui);
            }

            if (atlasOpen && this.mapWindow != null && now >= this.nextLocate)
            {
                this.nextLocate = now + LocateIntervalMs;
                if (this.locator.Locate(ui, ImGui.GetIO().DisplaySize) is { } position) this.mapWindow.SetPosition(position);
            }
        }

        private void DrawControls()
        {
            ImGui.Checkbox(this.PluginText.Label("settings.window", "Show window", "window"), ref this.Settings.ShowMapWindow);
            if (this.Settings.ShowMapWindow)
                ImGui.TextDisabled(this.PluginText.T("panel.window_hint",
                    "Wheel: zoom, drag: move, double click: follow the dot, right click: whole map"));

            ImGui.TextUnformatted(this.PluginText.F("panel.collected", "Collected maps: {0:N0}", this.collector.Count));
            if (this.collector.UnverifiedCount > 0)
                ImGui.TextDisabled(this.PluginText.F("panel.unverified_nodes", "Unverified maps (pan Atlas to refresh): {0:N0}", this.collector.UnverifiedCount));

            ImGui.Checkbox(this.PluginText.Label("settings.names", "Map names", "names"), ref this.Settings.ShowNames);
            ImGui.SameLine();
            ImGui.Checkbox(this.PluginText.Label("settings.contents", "Contents", "contents"), ref this.Settings.ShowContents);
            ImGui.SameLine();
            ImGui.Checkbox(this.PluginText.Label("settings.connections", "Connections", "connections"), ref this.Settings.ShowConnections);
            ImGui.SameLine();
            ImGui.Checkbox(this.PluginText.Label("settings.fog", "Maps in the fog", "fog"), ref this.Settings.ShowFog);
            ImGui.SameLine();
            ImGui.Checkbox(this.PluginText.Label("settings.hide_completed_names", "Hide names of completed maps", "hidecompleted"), ref this.Settings.HideCompletedNames);

            ImGui.SetNextItemWidth(420f);
            ImGui.InputTextWithHint(this.PluginText.Label("settings.highlight", "Highlighted maps", "highlight"),
                this.PluginText.T("settings.highlight_hint", "Separate several names with commas"), ref this.Settings.Highlight, 1024);
            ImGui.SameLine();
            ImGui.BeginDisabled(this.Settings.Highlight.Length == 0);
            if (ImGui.Button(this.PluginText.Label("settings.highlight_clear", "Clear", "clearhighlight"))) this.Settings.Highlight = string.Empty;
            ImGui.EndDisabled();
            ImGui.Checkbox(this.PluginText.Label("settings.hops", "Show the number of maps on the way to a highlighted map", "hops"), ref this.Settings.ShowHops);
            ImGuiHelper.ToolTip(this.PluginText.T("settings.hops_hint",
                "Shown after the name. (0): can be entered now, (3): 3 other maps come first, (?): no known way."));
            var terms = this.HighlightTerms();
            ImGui.TextDisabled(terms.Length == 0
                ? this.PluginText.T("panel.highlight_none", "No highlight: every map gets its name and biome color.")
                : this.PluginText.F("panel.highlight", "Only these get a name and color: {0}", string.Join(", ", terms)));

            ImGui.Separator();
            this.groupsConfig.EnsureLoaded(this.AtlasPluginDirectory);
            if (ImGui.Checkbox(this.PluginText.Label("settings.my_groups_routes", "Show My groups routes (from Atlas)", "mygrouproutes"), ref this.Settings.ShowMyGroupRoutes))
                this.nextScene = 0;

            if (this.Settings.ShowMyGroupRoutes)
            {
                ImGui.SameLine();
                if (ImGui.Checkbox(this.PluginText.Label("settings.my_groups_presets", "Include built-in presets", "mygrouppresets"), ref this.Settings.MyGroupsIncludePresets))
                    this.nextScene = 0;

                ImGui.SetNextItemWidth(160f);
                if (ImGui.InputInt(this.PluginText.Label("settings.my_groups_max_per_rule", "Max routes per rule (0 = all)", "mygroupmaxrule"), ref this.Settings.MyGroupsMaxPerRule))
                {
                    this.Settings.MyGroupsMaxPerRule = Math.Clamp(this.Settings.MyGroupsMaxPerRule, 0, 100);
                    this.nextScene = 0;
                }

                var groups = this.groupsConfig.GetGroupDetails(this.Settings.MyGroupsIncludePresets, NameLanguage(Core.GHSettings.UiLanguage));
                if (groups.Length > 0)
                {
                    ImGui.TextDisabled(this.PluginText.T("settings.my_groups_filter", "Groups from Atlas:"));
                    for (int gi = 0; gi < groups.Length; gi++)
                    {
                        var g = groups[gi];
                        bool enabled = this.IsGroupEnabled(g);
                        int activeRules = 0;
                        foreach (var item in g.Items)
                        {
                            if (this.IsItemEnabled(g.Name, item))
                                activeRules++;
                        }
                        ImGui.PushID($"grp_{gi}");
                        if (ImGui.Checkbox($"{g.Name} ({activeRules})", ref enabled))
                        {
                            this.Settings.MyGroupOverrides[g.Name] = enabled;
                            this.nextScene = 0;
                        }
                        ImGui.PopID();
                        if ((gi + 1) % 3 != 0 && gi + 1 < groups.Length) ImGui.SameLine();
                    }
                }
                else
                {
                    ImGui.TextDisabled(this.PluginText.T("settings.my_groups_empty", "No matching My groups found in Atlas settings."));
                }

                var routes = this.lastGroupRoutes;
                ImGui.TextUnformatted(this.PluginText.F("panel.my_groups_routes_count", "Found routes: {0}", routes.Length));
                if (routes.Length > 0)
                {
                    if (ImGui.BeginChild("##myGroupRoutesList", new Vector2(0f, 180f), ImGuiChildFlags.Borders))
                    {
                        for (int ri = 0; ri < routes.Length; ri++)
                        {
                            var r = routes[ri];
                            var col = new Vector4(r.Color.Red / 255f, r.Color.Green / 255f, r.Color.Blue / 255f, 1f);
                            ImGui.TextColored(col, "●");
                            ImGui.SameLine(0f, 6f);
                            var rowText = string.IsNullOrEmpty(r.Reason)
                                ? $"[{r.Hops}] {r.MapName} ({r.GroupName})"
                                : $"[{r.Hops}] {r.MapName} — {r.Reason} ({r.GroupName})";
                            if (ImGui.Selectable($"{rowText}##route_{ri}"))
                            {
                                var focus = new Vector2(r.TargetGrid.X, r.TargetGrid.Y);
                                this.Settings.ShowMapWindow = true;
                                if (this.mapWindow != null) this.mapWindow.FocusOnGrid(focus);
                                else this.pendingOpenFocusGrid = focus;
                            }
                        }
                    }

                    ImGui.EndChild();
                }
            }

            ImGui.Separator();

            ImGui.BeginDisabled(this.collector.Count == 0);
            var confirming = Environment.TickCount64 < this.confirmClearUntil;
            if (ImGui.Button(confirming ? this.PluginText.Label("panel.clear_confirm", "Click again to delete", "clear") :
                this.PluginText.Label("panel.clear", "Clear collected", "clear")))
            {
                if (confirming) this.ClearCollected();
                this.confirmClearUntil = confirming ? 0 : Environment.TickCount64 + ConfirmClearMs;
            }

            ImGui.EndDisabled();
        }

        private void UpdateMapWindow(long now)
        {
            if (!this.Settings.ShowMapWindow)
            {
                this.CloseMapWindow();
                return;
            }

            if (this.mapWindow == null)
            {
                var game = Core.Process.WindowArea;
                this.mapWindow = new AtlasMapWindow(
                    this.PluginText.T("window.title", "Atlas map"),
                    this.PluginText.T("window.empty", "No maps to show. Pan over the Atlas, or check the fog option."),
                    this.Settings.MapWindowWidth > 0
                        ? new WindowBounds(this.Settings.MapWindowX, this.Settings.MapWindowY, this.Settings.MapWindowWidth, this.Settings.MapWindowHeight)
                        : null,
                    new WindowBounds(game.X, game.Y, game.Width, game.Height));
                if (this.pendingOpenFocusGrid is { } focus)
                {
                    this.mapWindow.FocusOnGrid(focus);
                    this.pendingOpenFocusGrid = null;
                }
                this.sceneKey = string.Empty;
                this.lastHudKey = string.Empty;
                this.nextScene = 0;
            }

            if (this.mapWindow.TakeMovedBounds() is { } bounds)
            {
                (this.Settings.MapWindowX, this.Settings.MapWindowY) = (bounds.X, bounds.Y);
                (this.Settings.MapWindowWidth, this.Settings.MapWindowHeight) = (bounds.Width, bounds.Height);
                this.SaveSettings();
            }

            if (this.mapWindow.TakePendingHudActions() is { Length: > 0 } actions)
            {
                if (this.ApplyHudActions(actions))
                    this.nextScene = 0;
                this.SaveSettings();
            }

            if (this.mapWindow.IsClosed)
            {
                if (this.mapWindow.Error is { } error) this.Logger.Error("The Atlas map window failed.", error);
                this.CloseMapWindow();
                this.Settings.ShowMapWindow = false;
                this.SaveSettings();
                return;
            }

            if (now >= this.nextGroupsCheck)
            {
                this.nextGroupsCheck = now + CollectIntervalMs;
                this.groupsConfig.EnsureLoaded(this.AtlasPluginDirectory);
            }

            var lang = NameLanguage(Core.GHSettings.UiLanguage);
            var hudKey = string.Join('|',
                this.groupsConfig.ConfigVersion,
                this.Settings.ShowMyGroupRoutes,
                this.Settings.MyGroupsIncludePresets,
                this.Settings.MyGroupsHudExpanded,
                FormatOverrides(this.Settings.MyGroupOverrides),
                FormatOverrides(this.Settings.MyGroupItemOverrides),
                string.Join(',', this.Settings.CollapsedHudGroups.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)),
                lang,
                Core.GHSettings.UiLanguage);
            if (hudKey != this.lastHudKey)
            {
                this.lastHudKey = hudKey;
                this.mapWindow.SetHudState(this.BuildHudState(lang));
            }

            if (this.sceneBuild is { IsCompleted: true } built)
            {
                this.sceneBuild = null;
                if (built.IsCompletedSuccessfully)
                {
                    this.lastGroupRoutes = built.Result.GroupRoutes;
                    this.mapWindow.SetScene(built.Result);
                }
                else if (built.Exception?.GetBaseException() is { } error) this.Logger.Error("Could not prepare the Atlas map window.", error);
            }

            if (this.sceneBuild != null || now < this.nextScene) return;
            this.nextScene = now + SceneIntervalMs;
            this.groupsConfig.EnsureLoaded(this.AtlasPluginDirectory);
            var options = this.BuildRenderOptions();
            var key = string.Join('|', this.collector.Version, this.Settings.ShowFog, options.ShowNames, options.HideCompletedNames, options.ShowHops, options.ShowContents,
                options.ShowConnections, options.NameLanguage, string.Join(',', options.Highlights),
                options.ShowMyGroupRoutes, options.MyGroupsIncludePresets, options.MyGroupsMaxPerRule,
                FormatOverrides(options.GroupOverrides), FormatOverrides(options.ItemOverrides), this.groupsConfig.ConfigVersion);
            if (key == this.sceneKey) return;
            this.sceneKey = key;
            var collected = this.collector.Snapshot();
            var atlas = this.Settings.ShowFog
                ? collected
                : collected with { Nodes = collected.Nodes.Where(node => !node.InFog).ToArray() };
            if (atlas.Nodes.Length == 0)
            {
                this.lastGroupRoutes = Array.Empty<GroupRoute>();
                this.mapWindow.SetScene(null);
            }
            else
            {
                this.sceneBuild = Task.Run(() => AtlasImageRenderer.BuildScene(atlas, collected.Nodes, options, this.groupsConfig));
            }
        }

        private void CloseMapWindow()
        {
            this.mapWindow?.Dispose();
            this.mapWindow = null;
            this.sceneBuild = null;
            this.lastGroupRoutes = Array.Empty<GroupRoute>();
        }

        private RenderOptions BuildRenderOptions() => new(
            this.Settings.ShowNames, this.Settings.HideCompletedNames, this.Settings.ShowHops, this.Settings.ShowContents,
            this.Settings.ShowConnections, NameLanguage(Core.GHSettings.UiLanguage), this.AtlasPluginDirectory, this.HighlightTerms(),
            this.Settings.ShowMyGroupRoutes, this.Settings.MyGroupsIncludePresets, this.Settings.MyGroupsMaxPerRule,
            new Dictionary<string, bool>(this.Settings.MyGroupOverrides, StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, bool>(this.Settings.MyGroupItemOverrides, StringComparer.OrdinalIgnoreCase));

        private bool IsGroupEnabled(MyGroupDetail group) =>
            this.Settings.MyGroupOverrides.TryGetValue(group.Name, out var ov) ? ov : group.DefaultEnabled;

        private bool IsItemEnabled(string groupName, MyGroupItemInfo item) =>
            this.Settings.MyGroupItemOverrides.TryGetValue(AtlasGroupsConfig.ItemOverrideKey(groupName, item.Key), out var ov)
                ? ov
                : item.DefaultEnabled;

        private static string FormatOverrides(IReadOnlyDictionary<string, bool> overrides)
        {
            if (overrides.Count == 0) return string.Empty;
            return string.Join(',', overrides
                .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => $"{kv.Key}={(kv.Value ? '1' : '0')}"));
        }

        private MyGroupsHudState BuildHudState(string language)
        {
            var details = this.groupsConfig.GetGroupDetails(this.Settings.MyGroupsIncludePresets, language);
            var collapsed = new HashSet<string>(this.Settings.CollapsedHudGroups, StringComparer.OrdinalIgnoreCase);
            var groups = new HudGroup[details.Length];
            for (int gi = 0; gi < details.Length; gi++)
            {
                var g = details[gi];
                var items = new HudGroupItem[g.Items.Length];
                for (int ii = 0; ii < g.Items.Length; ii++)
                {
                    var item = g.Items[ii];
                    items[ii] = new HudGroupItem(
                        item.Key,
                        item.Label,
                        item.Color,
                        this.IsItemEnabled(g.Name, item));
                }
                groups[gi] = new HudGroup(
                    g.Name,
                    g.Locked,
                    this.IsGroupEnabled(g),
                    collapsed.Contains(g.Name),
                    items);
            }

            var strings = new HudStrings(
                this.PluginText.T("window.my_groups.title", "My groups"),
                this.PluginText.T("window.my_groups.routes", "Routes"),
                this.PluginText.T("window.my_groups.empty", "No My groups in Atlas settings."),
                this.PluginText.T("window.my_groups.disabled", "Routes hidden"));
            return new MyGroupsHudState(this.Settings.MyGroupsHudExpanded, this.Settings.ShowMyGroupRoutes, strings, groups);
        }

        private bool ApplyHudActions(HudAction[] actions)
        {
            bool routeChanged = false;
            foreach (var action in actions)
            {
                switch (action.Kind)
                {
                    case HudActionKind.SetHudExpanded:
                        this.Settings.MyGroupsHudExpanded = action.Value;
                        break;
                    case HudActionKind.SetShowRoutes:
                        this.Settings.ShowMyGroupRoutes = action.Value;
                        routeChanged = true;
                        break;
                    case HudActionKind.SetGroupEnabled:
                        this.Settings.MyGroupOverrides[action.GroupName] = action.Value;
                        routeChanged = true;
                        break;
                    case HudActionKind.SetItemEnabled:
                        this.Settings.MyGroupItemOverrides[AtlasGroupsConfig.ItemOverrideKey(action.GroupName, action.ItemKey)] = action.Value;
                        routeChanged = true;
                        break;
                    case HudActionKind.SetGroupCollapsed:
                        this.Settings.CollapsedHudGroups.RemoveAll(n => string.Equals(n, action.GroupName, StringComparison.OrdinalIgnoreCase));
                        if (action.Value)
                            this.Settings.CollapsedHudGroups.Add(action.GroupName);
                        break;
                }
            }
            return routeChanged;
        }

        private void SwitchCharacter(string name)
        {
            this.StoreNow();
            this.collector.Clear();
            this.locator.Reset();
            this.character = name;
            this.storeBlocked = false;
            var path = AtlasStore.PathFor(this.DllDirectory, name);
            try
            {
                if (AtlasStore.Load(path) is { } saved) this.collector.Load(saved);
            }
            catch (Exception ex)
            {
                this.Logger.Error("Could not read the saved Atlas. It is kept as a .bad file.", ex);
                try
                {
                    File.Move(path, path + ".bad", overwrite: true);
                }
                catch (Exception moveError)
                {
                    this.storeBlocked = true;
                    this.Logger.Error("Could not set the unreadable Atlas file aside. This session is not saved.", moveError);
                }
            }
        }

        private void StoreInBackground(long now)
        {
            if (this.store is { IsCompleted: true } finished)
            {
                this.store = null;
                if (finished.Exception?.GetBaseException() is { } error)
                {
                    this.collector.Changed = true;
                    this.Logger.Error("Could not save the collected Atlas.", error);
                }
            }

            if (this.collector.HasUrgentFlush)
            {
                this.collector.HasUrgentFlush = false;
                this.nextStore = Math.Min(this.nextStore, now + 3000);
            }

            if (this.store != null || !this.collector.Changed || this.storeBlocked || this.character.Length == 0 ||
                now < this.nextStore) return;
            this.nextStore = now + StoreIntervalMs;
            this.collector.Changed = false;
            var saved = this.collector.ToSaved();
            var path = AtlasStore.PathFor(this.DllDirectory, this.character);
            this.store = Task.Run(() => AtlasStore.Save(path, saved));
        }

        private void StoreNow()
        {
            this.WaitForStore();
            if (!this.collector.Changed || this.storeBlocked || this.character.Length == 0) return;
            try
            {
                AtlasStore.Save(AtlasStore.PathFor(this.DllDirectory, this.character), this.collector.ToSaved());
                this.collector.Changed = false;
            }
            catch (Exception ex)
            {
                this.Logger.Error("Could not save the collected Atlas.", ex);
            }
        }

        private void WaitForStore()
        {
            try
            {
                this.store?.Wait();
            }
            catch (AggregateException ex)
            {
                this.collector.Changed = true;
                this.Logger.Error("Could not save the collected Atlas.", ex.GetBaseException());
            }

            this.store = null;
        }

        private void ClearCollected()
        {
            this.WaitForStore();
            this.collector.Clear();
            if (this.character.Length == 0 || this.storeBlocked) return;
            try
            {
                File.Delete(AtlasStore.PathFor(this.DllDirectory, this.character));
            }
            catch (Exception ex)
            {
                this.Logger.Error("Could not delete the saved Atlas.", ex);
            }
        }

        private string[] HighlightTerms() =>
            this.Settings.Highlight
                .Split(',')
                .Select(term => string.Join(' ', term.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)))
                .Where(term => term.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

        private static string NameLanguage(OverlayLanguage language) => language switch
        {
            OverlayLanguage.Korean => "korean",
            OverlayLanguage.Japanese => "japanese",
            OverlayLanguage.French => "french",
            OverlayLanguage.German => "german",
            OverlayLanguage.SpanishSpain => "spanish",
            OverlayLanguage.PortugueseBrazil => "portuguese",
            OverlayLanguage.Russian => "russian",
            OverlayLanguage.Thai => "thai",
            OverlayLanguage.ChineseTraditional or OverlayLanguage.ChineseSimplified => "traditional chinese",
            _ => "english",
        };
    }
}
