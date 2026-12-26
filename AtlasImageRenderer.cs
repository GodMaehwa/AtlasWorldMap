namespace AtlasWorldMap
{
    using System.Numerics;
    using GameHelper.RemoteObjects.States.InGameStateObjects;
    using Newtonsoft.Json.Linq;
    using SkiaSharp;

    internal sealed record RenderOptions(
        bool ShowNames, bool HideCompletedNames, bool ShowHops, bool ShowContents, bool ShowConnections, string NameLanguage, string AtlasPluginDirectory,
        string[] Highlights);

    internal readonly record struct Viewport(Vector2 Origin, float Scale)
    {
        public Vector2 ToImage(Vector2 point) => (point - this.Origin) * this.Scale;

        public Vector2 ToMap(Vector2 image) => (image / this.Scale) + this.Origin;
    }

    internal sealed record AtlasScene(
        AtlasSnapshot Atlas, RenderOptions Options, Dictionary<(int X, int Y), Vector2> Positions, Vector2 Min, Vector2 Max,
        Dictionary<string, string> Names, int[] Matches, Dictionary<(int X, int Y), int>? Hops,
        SKTypeface Typeface)
    {
        public bool Filtering => this.Options.Highlights.Length > 0;
    }

    internal static class AtlasImageRenderer
    {
        private const int MaxIcons = 4;
        private const string CenterMapId = "G_Endgame_Town";

        public static readonly SKColor Background = new(16, 18, 24);
        private static readonly SKColor Gold = new(255, 205, 80);
        private static readonly SKColor Unknown = new(150, 150, 160);

        private static readonly SKColor Muted = new(98, 102, 114);
        private static readonly SKColor MutedRing = new(165, 168, 180);

        private static readonly SKColor[] HighlightColors =
        [
            new(255, 82, 82), new(64, 196, 255), new(255, 214, 0), new(105, 240, 90), new(234, 90, 255),
            new(255, 145, 40), new(60, 240, 200), new(255, 130, 175), new(150, 140, 255), new(200, 230, 110),
        ];

        private static readonly SKColor[] BiomeColors =
        [
            new(95, 166, 248), new(226, 218, 200), new(70, 205, 60), new(40, 125, 55), new(120, 112, 92),
            new(251, 197, 97), new(240, 97, 97), new(240, 97, 97), new(240, 97, 97), new(170, 60, 215),
            new(30, 90, 150), new(71, 150, 134), new(240, 97, 97),
        ];

        public static AtlasScene BuildScene(AtlasSnapshot atlas, AtlasNode[] collected, RenderOptions options)
        {
            var positions = new Dictionary<(int X, int Y), Vector2>(atlas.Nodes.Length);
            var min = new Vector2(float.MaxValue);
            var max = new Vector2(float.MinValue);
            foreach (var node in atlas.Nodes)
            {
                var point = atlas.Orientation.Apply(new Vector2(node.X, node.Y));
                positions[(node.X, node.Y)] = point;
                min = Vector2.Min(min, point);
                max = Vector2.Max(max, point);
            }

            if (atlas.Nodes.FirstOrDefault(node => node.MapId == CenterMapId) is { } refuge)
            {
                var middle = positions[(refuge.X, refuge.Y)];
                var reach = Vector2.Max(max - middle, middle - min);
                min = middle - reach;
                max = middle + reach;
            }

            var names = LoadNames(options);
            var matches = atlas.Nodes.Select(node => MatchHighlight(node, names, options.Highlights)).ToArray();
            var typeface = PickTypeface(string.Concat(atlas.Nodes.Select(node => NameOf(node, names))));
            return new AtlasScene(atlas, options, positions, min, max, names, matches,
                options.ShowHops && options.Highlights.Length > 0 ? CountHops(collected, atlas.Edges) : null, typeface);
        }

        private static Dictionary<(int X, int Y), int> CountHops(AtlasNode[] nodes, Edge[] edges)
        {
            var neighbors = new Dictionary<(int X, int Y), List<(int X, int Y)>>();
            void Connect((int X, int Y) from, (int X, int Y) to)
            {
                if (!neighbors.TryGetValue(from, out var list)) neighbors[from] = list = new List<(int X, int Y)>(4);
                list.Add(to);
            }

            foreach (var edge in edges)
            {
                Connect(edge.A, edge.B);
                Connect(edge.B, edge.A);
            }

            var hops = new Dictionary<(int X, int Y), int>();
            var completed = new HashSet<(int X, int Y)>();
            var queue = new Queue<(int X, int Y)>();
            foreach (var node in nodes)
            {
                if (node.State == AtlasMapNodeState.CompletedBase) completed.Add((node.X, node.Y));
                else if (node.State == AtlasMapNodeState.AccessibleNow && hops.TryAdd((node.X, node.Y), 0)) queue.Enqueue((node.X, node.Y));
            }

            while (queue.TryDequeue(out var current))
            {
                if (!neighbors.TryGetValue(current, out var list)) continue;
                foreach (var next in list)
                    if (!completed.Contains(next) && hops.TryAdd(next, hops[current] + 1)) queue.Enqueue(next);
            }

            return hops;
        }

        public static void DrawMap(
            SKCanvas canvas, AtlasScene scene, Viewport view, SKRect area, bool showNames, bool showContents, float nameSize,
            Dictionary<string, SKImage?> icons)
        {
            var nodes = scene.Atlas.Nodes;
            var matches = scene.Matches;
            var filtering = scene.Filtering;
            var scale = view.Scale;

            var visible = area;
            visible.Inflate(Math.Max(scale * 2f, nameSize * 8f), Math.Max(scale * 2f, nameSize * 4f));
            if (scene.Options.ShowConnections)
            {
                using var line = new SKPaint
                {
                    IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = Math.Max(1f, scale * 0.07f),
                    Color = new SKColor(120, 124, 140, 150),
                };
                foreach (var edge in scene.Atlas.Edges)
                {
                    if (!scene.Positions.TryGetValue(edge.A, out var a) || !scene.Positions.TryGetValue(edge.B, out var b)) continue;
                    var from = view.ToImage(a);
                    var to = view.ToImage(b);
                    if (Math.Max(from.X, to.X) < area.Left || Math.Min(from.X, to.X) > area.Right ||
                        Math.Max(from.Y, to.Y) < area.Top || Math.Min(from.Y, to.Y) > area.Bottom) continue;
                    canvas.DrawLine(from.X, from.Y, to.X, to.Y, line);
                }
            }

            using var fill = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill };
            using var ring = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke };
            var centers = new Vector2[nodes.Length];
            for (var i = 0; i < nodes.Length; i++)
            {
                var node = nodes[i];
                centers[i] = view.ToImage(scene.Positions[(node.X, node.Y)]);
                if (matches[i] >= 0 || !visible.Contains(centers[i].X, centers[i].Y)) continue;
                DrawNode(canvas, node.State, filtering ? Muted : BiomeColor(node.Biome), centers[i], NodeRadius(node, scale),
                    filtering ? MutedRing : Gold, false, fill, ring);
            }

            var highlightRadius = Math.Max(8f, scale * 0.8f);
            for (var i = 0; i < nodes.Length; i++)
            {
                if (matches[i] < 0 || nodes[i].State == AtlasMapNodeState.CompletedBase ||
                    !visible.Contains(centers[i].X, centers[i].Y)) continue;
                DrawNode(canvas, nodes[i].State, HighlightColor(matches[i]), centers[i], highlightRadius, SKColors.White, true, fill, ring);
            }

            if (!showNames && !showContents) return;
            using var nameFont = new SKFont(scene.Typeface, nameSize);
            using var outline = new SKPaint
            {
                IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = Math.Max(2f, nameSize * 0.25f),
                StrokeJoin = SKStrokeJoin.Round, Color = new SKColor(8, 9, 12, 230),
            };
            for (var i = 0; i < nodes.Length; i++)
            {
                if ((filtering && matches[i] < 0) || !visible.Contains(centers[i].X, centers[i].Y)) continue;
                var node = nodes[i];
                if (filtering && node.State == AtlasMapNodeState.CompletedBase) continue;
                var center = centers[i];
                var radius = filtering ? highlightRadius : NodeRadius(node, scale);
                if (showContents)
                    DrawContents(canvas, node, center, radius, scale, scene.Options.AtlasPluginDirectory, icons, fill);

                var completed = node.State == AtlasMapNodeState.CompletedBase;
                if (!showNames || (completed && scene.Options.HideCompletedNames)) continue;
                var y = center.Y + radius + nameSize;
                var name = NameOf(node, scene.Names);
                if (scene.Hops != null) name += scene.Hops.TryGetValue((node.X, node.Y), out var hops) ? $" ({hops})" : " (?)";
                DrawOutlined(canvas, name, center.X, y, nameFont, outline, fill,
                    filtering ? HighlightColor(matches[i]) : node.Special ? Gold : completed ? new SKColor(150, 152, 160) : SKColors.White);
                if (node.Reward.Length > 0)
                    DrawOutlined(canvas, node.Reward, center.X, y + (nameSize * 1.15f), nameFont, outline, fill, Gold);
            }
        }

        private static SKColor HighlightColor(int index) => HighlightColors[index % HighlightColors.Length];

        private static int MatchHighlight(AtlasNode node, Dictionary<string, string> names, string[] terms)
        {
            var name = NameOf(node, names);
            return Array.FindIndex(terms, term =>
                name.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                node.DisplayName.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                node.Badges.Any(badge => !badge.Name.StartsWith('[') && badge.Name.Contains(term, StringComparison.OrdinalIgnoreCase)));
        }

        private static float NodeRadius(AtlasNode node, float scale) =>
            Math.Max(1.5f, scale * (node.Special ? 0.55f : 0.42f));

        private static SKColor BiomeColor(byte biome) => biome < BiomeColors.Length ? BiomeColors[biome] : Unknown;

        private static void DrawNode(
            SKCanvas canvas, AtlasMapNodeState state, SKColor color, Vector2 center, float radius, SKColor availableRing,
            bool highlighted, SKPaint fill, SKPaint ring)
        {
            fill.Color = Background;
            canvas.DrawCircle(center.X, center.Y, radius, fill);
            fill.Color = !highlighted && state == AtlasMapNodeState.None ? color.WithAlpha(120) : color;
            canvas.DrawCircle(center.X, center.Y, radius, fill);
            if (radius < 2.5f && state != AtlasMapNodeState.AccessibleNow) return;

            ring.StrokeWidth = Math.Max(1f, radius * (state == AtlasMapNodeState.AccessibleNow ? 0.32f : 0.14f));
            ring.Color = state == AtlasMapNodeState.AccessibleNow ? availableRing : new SKColor(8, 9, 12);
            canvas.DrawCircle(center.X, center.Y, radius, ring);
            if (state != AtlasMapNodeState.CompletedBase) return;

            ring.Color = new SKColor(12, 14, 18);
            ring.StrokeWidth = Math.Max(1f, radius * 0.28f);
            canvas.DrawLine(center.X - (radius * 0.45f), center.Y, center.X - (radius * 0.1f), center.Y + (radius * 0.4f), ring);
            canvas.DrawLine(center.X - (radius * 0.1f), center.Y + (radius * 0.4f), center.X + (radius * 0.5f), center.Y - (radius * 0.35f), ring);
        }

        private static void DrawContents(
            SKCanvas canvas, AtlasNode node, Vector2 center, float radius, float scale, string atlasPlugin,
            Dictionary<string, SKImage?> icons, SKPaint fill)
        {
            var count = Math.Min(node.Badges.Length, MaxIcons);
            if (count == 0) return;
            var size = Math.Max(3f, scale * 0.62f);
            var x = center.X - (count * size * 0.5f);
            var y = center.Y - radius - size;
            for (var i = 0; i < count; i++, x += size)
            {
                if (LoadIcon(node.Badges[i].Icon, atlasPlugin, icons) is { } icon)
                {
                    canvas.DrawImage(icon, new SKRect(x, y, x + size, y + size), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear), null);
                    continue;
                }

                fill.Color = Gold;
                canvas.DrawCircle(x + (size * 0.5f), y + (size * 0.6f), size * 0.22f, fill);
            }
        }

        private static SKImage? LoadIcon(string? name, string atlasPlugin, Dictionary<string, SKImage?> icons)
        {
            if (string.IsNullOrEmpty(name)) return null;
            if (icons.TryGetValue(name, out var cached)) return cached;

            SKImage? icon = null;
            try
            {
                var path = Path.Join(atlasPlugin, "icons", name + ".png");
                if (File.Exists(path)) icon = SKImage.FromEncodedData(File.ReadAllBytes(path));
            }
            catch (IOException)
            {
            }

            return icons[name] = icon;
        }

        private static void DrawOutlined(
            SKCanvas canvas, string value, float x, float y, SKFont font, SKPaint outline, SKPaint fill, SKColor color)
        {
            canvas.DrawText(value, x, y, SKTextAlign.Center, font, outline);
            fill.Color = color;
            canvas.DrawText(value, x, y, SKTextAlign.Center, font, fill);
        }

        private static string NameOf(AtlasNode node, Dictionary<string, string> names) =>
            names.TryGetValue(node.MapId, out var name) ? name : node.DisplayName;

        private static Dictionary<string, string> LoadNames(RenderOptions options)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            if (options.NameLanguage == "english") return result;
            try
            {
                var path = Path.Join(options.AtlasPluginDirectory, "json", "maps.json");
                if (!File.Exists(path)) return result;
                foreach (var map in JObject.Parse(File.ReadAllText(path)).Properties())
                {
                    if (map.Value is JObject entry && entry["translates"] is JObject translations &&
                        translations[options.NameLanguage]?.ToString() is { Length: > 0 } name)
                        result[map.Name] = name;
                }
            }
            catch (Exception ex) when (ex is IOException or Newtonsoft.Json.JsonException)
            {
                result.Clear();
            }

            return result;
        }

        public static SKTypeface PickTypeface(string text)
        {
            var sample = text.FirstOrDefault(c => c > 0x24F && char.IsLetter(c));
            return (sample == default ? null : SKFontManager.Default.MatchCharacter(sample))
                ?? SKTypeface.FromFamilyName("Segoe UI") ?? SKTypeface.Default;
        }
    }
}
