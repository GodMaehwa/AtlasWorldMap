namespace AtlasWorldMap
{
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

        private string SettingsPath => Path.Join(this.DllDirectory, "config", "settings.txt");

        private string AtlasPluginDirectory =>
            Path.Join(Path.GetDirectoryName(this.DllDirectory.TrimEnd('\\', '/')) ?? string.Empty, "Atlas");

        public override void OnEnable(bool isGameOpened)
        {
            if (File.Exists(this.SettingsPath))
            {
                this.Settings = JsonConvert.DeserializeObject<AtlasWorldMapSettings>(File.ReadAllText(this.SettingsPath)) ?? new();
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
                if (state.CurrentAreaInstance.Player.TryGetComponent<Player>(out var player) &&
                    player.Name.Length > 0 && player.Name != this.character)
                {
                    this.SwitchCharacter(player.Name);
                }

                if (atlasOpen && this.character.Length > 0) this.collector.Collect(ui, ImGui.GetIO().DisplaySize);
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
                this.sceneKey = string.Empty;
                this.nextScene = 0;
            }

            if (this.mapWindow.TakeMovedBounds() is { } bounds)
            {
                (this.Settings.MapWindowX, this.Settings.MapWindowY) = (bounds.X, bounds.Y);
                (this.Settings.MapWindowWidth, this.Settings.MapWindowHeight) = (bounds.Width, bounds.Height);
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

            if (this.sceneBuild is { IsCompleted: true } built)
            {
                this.sceneBuild = null;
                if (built.IsCompletedSuccessfully) this.mapWindow.SetScene(built.Result);
                else if (built.Exception?.GetBaseException() is { } error) this.Logger.Error("Could not prepare the Atlas map window.", error);
            }

            if (this.sceneBuild != null || now < this.nextScene) return;
            this.nextScene = now + SceneIntervalMs;
            var options = this.BuildRenderOptions();
            var key = string.Join('|', this.collector.Version, this.Settings.ShowFog, options.ShowNames, options.HideCompletedNames, options.ShowHops, options.ShowContents,
                options.ShowConnections, options.NameLanguage, string.Join(',', options.Highlights));
            if (key == this.sceneKey) return;
            this.sceneKey = key;
            var collected = this.collector.Snapshot();
            var atlas = this.Settings.ShowFog
                ? collected
                : collected with { Nodes = collected.Nodes.Where(node => !node.InFog).ToArray() };
            if (atlas.Nodes.Length == 0) this.mapWindow.SetScene(null);
            else this.sceneBuild = Task.Run(() => AtlasImageRenderer.BuildScene(atlas, collected.Nodes, options));
        }

        private void CloseMapWindow()
        {
            this.mapWindow?.Dispose();
            this.mapWindow = null;
            this.sceneBuild = null;
        }

        private RenderOptions BuildRenderOptions() => new(
            this.Settings.ShowNames, this.Settings.HideCompletedNames, this.Settings.ShowHops, this.Settings.ShowContents,
            this.Settings.ShowConnections, NameLanguage(Core.GHSettings.UiLanguage), this.AtlasPluginDirectory, this.HighlightTerms());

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
