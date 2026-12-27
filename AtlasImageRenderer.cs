namespace AtlasWorldMap
{
    using System.Numerics;
    using GameHelper.RemoteObjects.States.InGameStateObjects;
    using Newtonsoft.Json.Linq;
    using SkiaSharp;

    internal sealed record RenderOptions(
        bool ShowNames,
        bool HideCompletedNames,
        bool ShowHops,
        bool ShowContents,
        bool ShowConnections,
        string NameLanguage,
        string AtlasDirectory,
        string[] Highlights,
        bool ShowMyGroupRoutes,
        bool MyGroupsIncludePresets,
        int MyGroupsMaxPerRule,
        IReadOnlyDictionary<string, bool> GroupOverrides,
        IReadOnlyDictionary<string, bool> ItemOverrides);

    internal sealed record GroupRoute(
        string GroupName,
        string Reason,
        string MapName,
        (int X, int Y) TargetGrid,
        (int X, int Y)[] Path,
        int Hops,
        SKColor Color,
        float Thickness);

    internal readonly record struct Viewport(Vector2 Origin, float Scale)
    {
        public Vector2 ToImage(Vector2 point) => (point - this.Origin) * this.Scale;

        public Vector2 ToMap(Vector2 image) => (image / this.Scale) + this.Origin;
    }

    internal sealed record AtlasScene(
        AtlasSnapshot Atlas, RenderOptions Options, Dictionary<(int X, int Y), Vector2> Positions, Vector2 Min, Vector2 Max,
        Dictionary<string, string> Names, int[] Matches, Dictionary<(int X, int Y), int>? Hops,
        GroupRoute[] GroupRoutes, SKTypeface Typeface)
    {
        public bool Filtering => this.Options.Highlights.Length > 0;
    }

    internal static class AtlasImageRenderer
    {
        private const int MaxIcons = 4;
        private const string CenterMapId = "G_Endgame_Town";

        public static readonly SKColor Background = new(16, 18, 24);
        private static readonly SKColor Gold = new(255, 205, 80);
        private static readonly SKColor RouteStartGreen = new(75, 230, 105);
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

        public static AtlasScene BuildScene(
            AtlasSnapshot atlas, AtlasNode[] collected, RenderOptions options, AtlasGroupsConfig groups)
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

            var needTree = (options.ShowHops && options.Highlights.Length > 0) || options.ShowMyGroupRoutes;
            Dictionary<(int X, int Y), int>? hops = null;
            var groupRoutes = Array.Empty<GroupRoute>();
            if (needTree)
            {
                var (treeHops, cameFrom, accessible) = BuildRouteTree(collected, atlas.Edges);
                if (options.ShowHops && options.Highlights.Length > 0)
                    hops = treeHops;

                if (options.ShowMyGroupRoutes)
                {
                    groups.EnsureLoaded(options.AtlasDirectory);
                    var nodeCandidates = new List<(AtlasNode Node, (int X, int Y)[] Path, int Hops, string MapName, List<GroupRouteMatch> Matches)>();
                    foreach (var node in atlas.Nodes)
                    {
                        if (node.State == AtlasMapNodeState.CompletedBase || node.IsFailed)
                            continue;
                        var matchesForNode = groups.GetMatchingRules(
                            node,
                            options.MyGroupsIncludePresets,
                            options.GroupOverrides,
                            options.ItemOverrides,
                            options.NameLanguage);
                        if (matchesForNode.Count == 0)
                            continue;
                        var path = BuildPath((node.X, node.Y), cameFrom, accessible);
                        if (path == null || path.Length == 0)
                            continue;
                        int routeHops = path.Length - 1;
                        var hopFiltered = new List<GroupRouteMatch>(matchesForNode.Count);
                        foreach (var m in matchesForNode)
                        {
                            if (m.MaxHops <= 0 || routeHops <= m.MaxHops)
                                hopFiltered.Add(m);
                        }
                        if (hopFiltered.Count == 0)
                            continue;

                        nodeCandidates.Add((node, path, routeHops, NameOf(node, names), hopFiltered));
                    }

                    nodeCandidates.Sort((a, b) =>
                    {
                        int c = a.Hops.CompareTo(b.Hops);
                        if (c != 0) return c;
                        c = string.Compare(a.Matches[0].GroupName, b.Matches[0].GroupName, StringComparison.OrdinalIgnoreCase);
                        if (c != 0) return c;
                        c = string.Compare(a.Matches[0].Reason, b.Matches[0].Reason, StringComparison.OrdinalIgnoreCase);
                        return c != 0 ? c : string.Compare(a.MapName, b.MapName, StringComparison.OrdinalIgnoreCase);
                    });

                    var found = new List<GroupRoute>(nodeCandidates.Count);
                    var counts = new Dictionary<(string Group, string ItemKey), int>();
                    foreach (var candidate in nodeCandidates)
                    {
                        GroupRouteMatch? selected = null;
                        foreach (var m in candidate.Matches)
                        {
                            if (options.MyGroupsMaxPerRule > 0)
                            {
                                var ruleKey = (m.GroupName, m.ItemKey);
                                int count = counts.GetValueOrDefault(ruleKey);
                                if (count >= options.MyGroupsMaxPerRule)
                                    continue;
                                counts[ruleKey] = count + 1;
                            }
                            selected = m;
                            break;
                        }
                        if (selected == null)
                            continue;

                        found.Add(new GroupRoute(
                            selected.GroupName,
                            selected.Reason,
                            candidate.MapName,
                            (candidate.Node.X, candidate.Node.Y),
                            candidate.Path,
                            candidate.Hops,
                            selected.Color,
                            selected.Thickness));
                    }

                    found.Sort((a, b) =>
                    {
                        int c = a.Hops.CompareTo(b.Hops);
                        if (c != 0) return c;
                        c = string.Compare(a.GroupName, b.GroupName, StringComparison.OrdinalIgnoreCase);
                        if (c != 0) return c;
                        c = string.Compare(a.Reason, b.Reason, StringComparison.OrdinalIgnoreCase);
                        return c != 0 ? c : string.Compare(a.MapName, b.MapName, StringComparison.OrdinalIgnoreCase);
                    });

                    groupRoutes = found.ToArray();
                }
            }

            var typefaceText = string.Concat(atlas.Nodes.Select(node => NameOf(node, names)))
                + string.Concat(groupRoutes.Select(r => r.Reason));
            var typeface = PickTypeface(typefaceText);
            return new AtlasScene(atlas, options, positions, min, max, names, matches, hops, groupRoutes, typeface);
        }

        private static (
            Dictionary<(int X, int Y), int> Hops,
            Dictionary<(int X, int Y), (int X, int Y)> CameFrom,
            HashSet<(int X, int Y)> Accessible) BuildRouteTree(AtlasNode[] nodes, Edge[] edges)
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
            var cameFrom = new Dictionary<(int X, int Y), (int X, int Y)>();
            var accessible = new HashSet<(int X, int Y)>();
            var blocked = new HashSet<(int X, int Y)>();
            var noTransit = new HashSet<(int X, int Y)>();
            var queue = new Queue<(int X, int Y)>();

            foreach (var node in nodes)
            {
                var pt = (node.X, node.Y);
                if (node.IsFailed)
                {
                    blocked.Add(pt);
                    continue;
                }
                if (node.NoTransit)
                    noTransit.Add(pt);
                if (node.State == AtlasMapNodeState.AccessibleNow && !node.NoTransit && hops.TryAdd(pt, 0))
                {
                    accessible.Add(pt);
                    queue.Enqueue(pt);
                }
            }

            while (queue.TryDequeue(out var current))
            {
                if (!neighbors.TryGetValue(current, out var list)) continue;
                foreach (var next in list)
                {
                    if (blocked.Contains(next) || !hops.TryAdd(next, hops[current] + 1))
                        continue;
                    cameFrom[next] = current;
                    if (!noTransit.Contains(next))
                        queue.Enqueue(next);
                }
            }

            return (hops, cameFrom, accessible);
        }

        private static (int X, int Y)[]? BuildPath(
            (int X, int Y) target,
            Dictionary<(int X, int Y), (int X, int Y)> cameFrom,
            HashSet<(int X, int Y)> accessible)
        {
            if (accessible.Contains(target))
                return [target];
            if (!cameFrom.ContainsKey(target))
                return null;

            var reversed = new List<(int X, int Y)>(16) { target };
            var cur = target;
            for (int guard = 0; guard < 512; guard++)
            {
                if (!cameFrom.TryGetValue(cur, out var prev))
                    return null;
                reversed.Add(prev);
                if (accessible.Contains(prev))
                {
                    reversed.Reverse();
                    return reversed.ToArray();
                }
                cur = prev;
            }
            return null;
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

            var routeByTarget = new Dictionary<(int X, int Y), GroupRoute>(scene.GroupRoutes.Length);
            foreach (var route in scene.GroupRoutes)
                routeByTarget.TryAdd(route.TargetGrid, route);

            using var fill = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill };
            using var ring = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke };
            var centers = new Vector2[nodes.Length];
            for (var i = 0; i < nodes.Length; i++)
            {
                var node = nodes[i];
                centers[i] = view.ToImage(scene.Positions[(node.X, node.Y)]);
                if (matches[i] >= 0 || routeByTarget.ContainsKey((node.X, node.Y)) || !visible.Contains(centers[i].X, centers[i].Y)) continue;
                DrawNode(canvas, node.State, filtering ? Muted : BiomeColor(node.Biome), centers[i], NodeRadius(node, scale),
                    filtering ? MutedRing : Gold, false, fill, ring);
            }

            if (scene.GroupRoutes.Length > 0)
            {
                using var routeLine = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round };
                using var routeOutline = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round, Color = new SKColor(8, 10, 14, 210) };
                foreach (var route in scene.GroupRoutes)
                {
                    if (route.Path.Length >= 2)
                    {
                        float stroke = Math.Clamp(scale * 0.14f * MathF.Sqrt(Math.Max(1f, route.Thickness)), 1.6f, 8f);
                        routeOutline.StrokeWidth = stroke + 2f;
                        routeLine.StrokeWidth = stroke;
                        routeLine.Color = route.Color.WithAlpha(225);
                        for (int p = 0; p + 1 < route.Path.Length; p++)
                        {
                            if (!scene.Positions.TryGetValue(route.Path[p], out var gp0) ||
                                !scene.Positions.TryGetValue(route.Path[p + 1], out var gp1))
                                continue;
                            var s0 = view.ToImage(gp0);
                            var s1 = view.ToImage(gp1);
                            if (Math.Max(s0.X, s1.X) < visible.Left || Math.Min(s0.X, s1.X) > visible.Right ||
                                Math.Max(s0.Y, s1.Y) < visible.Top || Math.Min(s0.Y, s1.Y) > visible.Bottom)
                                continue;
                            canvas.DrawLine(s0.X, s0.Y, s1.X, s1.Y, routeOutline);
                            canvas.DrawLine(s0.X, s0.Y, s1.X, s1.Y, routeLine);
                        }
                    }

                    if (scene.Positions.TryGetValue(route.Path[0], out var startGridPos))
                    {
                        var sp = view.ToImage(startGridPos);
                        if (visible.Contains(sp.X, sp.Y))
                        {
                            float dotR = Math.Clamp(scale * 0.22f, 3.2f, 7f);
                            fill.Color = RouteStartGreen;
                            canvas.DrawCircle(sp.X, sp.Y, dotR, fill);
                            ring.Color = new SKColor(8, 10, 14);
                            ring.StrokeWidth = Math.Max(1.2f, dotR * 0.35f);
                            canvas.DrawCircle(sp.X, sp.Y, dotR, ring);
                        }
                    }
                }
            }

            var highlightRadius = Math.Max(8f, scale * 0.8f);
            for (var i = 0; i < nodes.Length; i++)
            {
                if (matches[i] < 0 || nodes[i].State == AtlasMapNodeState.CompletedBase ||
                    routeByTarget.ContainsKey((nodes[i].X, nodes[i].Y)) ||
                    !visible.Contains(centers[i].X, centers[i].Y)) continue;
                DrawNode(canvas, nodes[i].State, HighlightColor(matches[i]), centers[i], highlightRadius, SKColors.White, true, fill, ring);
            }

            for (var i = 0; i < nodes.Length; i++)
            {
                if (!routeByTarget.TryGetValue((nodes[i].X, nodes[i].Y), out var route) ||
                    !visible.Contains(centers[i].X, centers[i].Y))
                    continue;
                float routeRadius = NodeRadius(nodes[i], scale) * 1.1f;
                DrawNode(canvas, nodes[i].State, route.Color, centers[i], routeRadius, SKColors.White, true, fill, ring);
                if (routeRadius >= 2f)
                {
                    ring.Color = route.Color;
                    ring.StrokeWidth = Math.Clamp(routeRadius * 0.2f, 1f, 2.5f);
                    canvas.DrawCircle(centers[i].X, centers[i].Y, routeRadius * 1.18f, ring);
                }
            }

            if (!showNames && !showContents && routeByTarget.Count == 0) return;
            using var nameFont = new SKFont(scene.Typeface, nameSize);
            using var outline = new SKPaint
            {
                IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = Math.Max(2f, nameSize * 0.25f),
                StrokeJoin = SKStrokeJoin.Round, Color = new SKColor(8, 9, 12, 230),
            };
            float routeFontSize = Math.Max(nameSize, 12f);
            using var routeFont = new SKFont(scene.Typeface, routeFontSize);
            using var routeTextOutline = new SKPaint
            {
                IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = Math.Max(2.2f, routeFontSize * 0.25f),
                StrokeJoin = SKStrokeJoin.Round, Color = new SKColor(8, 9, 12, 235),
            };
            for (var i = 0; i < nodes.Length; i++)
            {
                if (!visible.Contains(centers[i].X, centers[i].Y)) continue;
                var node = nodes[i];
                var center = centers[i];
                bool isRouteTarget = routeByTarget.TryGetValue((node.X, node.Y), out var targetRoute);

                if (!isRouteTarget && filtering && matches[i] < 0) continue;
                if (!isRouteTarget && filtering && node.State == AtlasMapNodeState.CompletedBase) continue;

                var radius = isRouteTarget ? NodeRadius(node, scale) * 1.1f : filtering ? highlightRadius : NodeRadius(node, scale);
                if (showContents && (isRouteTarget || !filtering || matches[i] >= 0))
                    DrawContents(canvas, node, center, radius, scale, scene.Options.AtlasDirectory, icons, fill);

                if (isRouteTarget && targetRoute != null)
                {
                    var y = center.Y + radius + routeFontSize;
                    DrawOutlined(canvas, $"{targetRoute.MapName} ({targetRoute.Hops})", center.X, y, routeFont, routeTextOutline, fill, targetRoute.Color);
                    if (!string.IsNullOrEmpty(targetRoute.Reason))
                        DrawOutlined(canvas, targetRoute.Reason, center.X, y + (routeFontSize * 1.15f), routeFont, routeTextOutline, fill, targetRoute.Color);
                    if (node.Reward.Length > 0)
                        DrawOutlined(canvas, node.Reward, center.X, y + (routeFontSize * (string.IsNullOrEmpty(targetRoute.Reason) ? 1.15f : 2.3f)), routeFont, routeTextOutline, fill, Gold);
                    continue;
                }

                var completed = node.State == AtlasMapNodeState.CompletedBase;
                if (!showNames || (completed && scene.Options.HideCompletedNames)) continue;
                var ny = center.Y + radius + nameSize;
                var name = NameOf(node, scene.Names);
                if (scene.Hops != null) name += scene.Hops.TryGetValue((node.X, node.Y), out var hops) ? $" ({hops})" : " (?)";
                DrawOutlined(canvas, name, center.X, ny, nameFont, outline, fill,
                    filtering ? HighlightColor(matches[i]) : node.Special ? Gold : completed ? new SKColor(150, 152, 160) : SKColors.White);
                if (node.Reward.Length > 0)
                    DrawOutlined(canvas, node.Reward, center.X, ny + (nameSize * 1.15f), nameFont, outline, fill, Gold);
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
                var path = Path.Join(options.AtlasDirectory, "json", "maps.json");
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
