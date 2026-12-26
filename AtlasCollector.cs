namespace AtlasWorldMap
{
    using System.Numerics;
    using GameHelper;
    using GameHelper.RemoteObjects.States.InGameStateObjects;
    using GameOffsets.Objects.UiElement;
    using Newtonsoft.Json;

    internal readonly record struct Orientation(Vector2 X, Vector2 Y)
    {
        public static Orientation Default => new(new Vector2(1f, 0f), new Vector2(0f, -1f));

        public Vector2 Apply(Vector2 grid) => new(Vector2.Dot(this.X, grid), Vector2.Dot(this.Y, grid));
    }

    internal readonly record struct Edge((int X, int Y) A, (int X, int Y) B);

    internal sealed record AtlasBadge(string Name, string? Icon);

    internal sealed record AtlasNode(
        string MapId, string DisplayName, int X, int Y, byte Biome, AtlasMapNodeState State, bool Special, string Reward,
        AtlasBadge[] Badges, bool? Fog)
    {
        [JsonIgnore]
        public bool InFog => this.State == AtlasMapNodeState.None && (this.Fog ?? true);
    }

    internal sealed record AtlasSnapshot(AtlasNode[] Nodes, Edge[] Edges, Orientation Orientation);

    internal sealed record SavedAtlas(AtlasNode[] Nodes, Edge[] Edges, Orientation? Orientation);

    internal sealed class AtlasCollector
    {
        private const int MinimumOrientationNodes = 8;
        private readonly Dictionary<(int X, int Y), AtlasNode> nodes = new();
        private readonly HashSet<Edge> edges = new();
        private Orientation? orientation;
        private bool changed;

        public int Count => this.nodes.Count;

        public bool Changed
        {
            get => this.changed;
            set
            {
                this.changed = value;
                if (value) this.Version++;
            }
        }

        public int Version { get; private set; }

        public void Clear()
        {
            this.nodes.Clear();
            this.edges.Clear();
            this.orientation = null;
            this.Changed = false;
            this.Version++;
        }

        public void Load(SavedAtlas saved)
        {
            this.Clear();
            foreach (var node in saved.Nodes) this.nodes[(node.X, node.Y)] = node;
            this.edges.UnionWith(saved.Edges);
            this.orientation = saved.Orientation;
        }

        public SavedAtlas ToSaved() => new(this.nodes.Values.ToArray(), this.edges.ToArray(), this.orientation);

        public AtlasSnapshot Snapshot() =>
            new(this.nodes.Values.ToArray(), this.edges.ToArray(), this.orientation ?? Orientation.Default);

        public void Collect(ImportantUiElements ui, Vector2 screen)
        {
            foreach (var node in ui.AtlasMaps)
            {
                if (string.IsNullOrEmpty(node.MapId)) continue;
                (int X, int Y) key = (node.GridPosition.X, node.GridPosition.Y);
                foreach (var other in node.ConnectedGridPositions)
                {
                    var end = (other.X, other.Y);
                    if (this.edges.Add(key.CompareTo(end) <= 0 ? new Edge(key, end) : new Edge(end, key))) this.Changed = true;
                }

                this.nodes.TryGetValue(key, out var known);
                if (known != null && known.MapId != node.MapId) known = null;
                var reward = node.PlayerHideout?.RewardName is { Length: > 0 } name ? name : known?.Reward ?? string.Empty;

                var fog = ReadFog(node) ?? known?.Fog;
                var keepBadges = known != null && known.State == node.State &&
                    (SameBadges(known.Badges, node.Badges) ||
                     (node.State != AtlasMapNodeState.CompletedBase && node.Badges.Count == 0));
                if (keepBadges && known!.Biome == node.BiomeId && known.Reward == reward && known.Fog == fog) continue;

                this.nodes[key] = new AtlasNode(
                    node.MapId, node.DisplayName, key.X, key.Y, node.BiomeId, node.State,
                    node.Type == "unique" || node.PlayerHideout != null || node.Tags.Count > 0, reward,
                    keepBadges ? known!.Badges : node.Badges.Select(badge => new AtlasBadge(badge.Name, badge.Icon)).ToArray(),
                    fog);
                this.Changed = true;
            }

            if (this.orientation != null) return;
            this.orientation = MeasureOrientation(ui, screen);
            if (this.orientation != null) this.Changed = true;
        }

        private static bool? ReadFog(AtlasMapNode node) =>
            Core.Process.TryRead<UiElementBaseOffset>(node.Address, out var element) && element.Self == node.Address
                ? !UiElementBaseFuncs.IsVisibleChecker(element.Flags)
                : null;

        private static bool SameBadges(AtlasBadge[] known, IReadOnlyList<AtlasMapNodeBadge> current)
        {
            if (known.Length != current.Count) return false;
            for (var i = 0; i < known.Length; i++)
                if (known[i].Name != current[i].Name) return false;
            return true;
        }

        private static Orientation? MeasureOrientation(ImportantUiElements ui, Vector2 screen)
        {
            var samples = new List<(Vector2 Grid, Vector2 Screen)>();
            foreach (var node in ui.AtlasMaps)
            {
                if (ui.Atlas[node.Index] is not { } element || element.Address != node.Address) continue;
                var center = element.Position + (element.Size * 0.5f);
                if (center.X < 0 || center.Y < 0 || center.X > screen.X || center.Y > screen.Y) continue;
                samples.Add((new Vector2(node.GridPosition.X, node.GridPosition.Y), center));
            }

            if (samples.Count < MinimumOrientationNodes) return null;

            var gridMean = Vector2.Zero;
            var screenMean = Vector2.Zero;
            foreach (var (grid, position) in samples)
            {
                gridMean += grid;
                screenMean += position;
            }

            gridMean /= samples.Count;
            screenMean /= samples.Count;

            float gxx = 0, gxy = 0, gyy = 0, xx = 0, xy = 0, yx = 0, yy = 0;
            foreach (var (grid, position) in samples)
            {
                var g = grid - gridMean;
                var p = position - screenMean;
                gxx += g.X * g.X;
                gxy += g.X * g.Y;
                gyy += g.Y * g.Y;
                xx += p.X * g.X;
                xy += p.X * g.Y;
                yx += p.Y * g.X;
                yy += p.Y * g.Y;
            }

            var spread = (gxx * gyy) - (gxy * gxy);
            if (spread < 0.01f * gxx * gyy || spread <= 0f) return null;

            var rowX = new Vector2((xx * gyy) - (xy * gxy), (xy * gxx) - (xx * gxy)) / spread;
            var rowY = new Vector2((yx * gyy) - (yy * gxy), (yy * gxx) - (yx * gxy)) / spread;
            var determinant = (rowX.X * rowY.Y) - (rowX.Y * rowY.X);
            if (rowX.Length() < 1e-3f || rowY.Length() < 1e-3f || MathF.Abs(determinant) < 1e-3f) return null;

            var angle = MathF.Atan2(rowX.Y, rowX.X);
            var quarter = MathF.Round(angle / (MathF.PI / 2f)) * (MathF.PI / 2f);
            if (MathF.Abs(angle - quarter) < 5f * MathF.PI / 180f) angle = quarter;
            var axisX = new Vector2(MathF.Cos(angle), MathF.Sin(angle));
            var axisY = new Vector2(-axisX.Y, axisX.X) * MathF.Sign(determinant);
            return new Orientation(axisX, axisY);
        }
    }
}
