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
        AtlasBadge[] Badges, bool? Fog,
        string[]? Effects = null, string? RecruitId = null, string[]? ExpeditionStats = null, bool NoTransit = false,
        [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] ulong? ModSig = null)
    {
        [JsonIgnore]
        public bool InFog => this.State == AtlasMapNodeState.None && (this.Fog ?? true);

        [JsonIgnore]
        public bool IsFailed => (int)this.State == 4;
    }

    internal sealed record AtlasSnapshot(AtlasNode[] Nodes, Edge[] Edges, Orientation Orientation);

    internal sealed record SavedAtlas(AtlasNode[] Nodes, Edge[] Edges, Orientation? Orientation);

    internal sealed class AtlasCollector
    {
        private const int MinimumOrientationNodes = 8;
        private const int MassChangeThreshold = 3;
        private const int RecruitRowByteOffset = 0x369;
        private const int UnlockedGateByteOffset = 0x303;
        private const int NodeDatRowPtrOffset = 0x310;
        private const int NodeAtlasRowPtrOffset = 0x338;
        private const int AtlasRowPinOverrideOffset = 0x68;
        private const int MapRowPinOffset = 0x3C;
        private readonly Dictionary<(int X, int Y), AtlasNode> nodes = new();
        private readonly HashSet<Edge> edges = new();
        private readonly HashSet<(int X, int Y)> unverifiedNodes = new();
        private readonly object unverifiedGate = new();
        private Orientation? orientation;
        private bool changed;
        private volatile bool hasUrgentFlush;

        public int Count => this.nodes.Count;

        public int UnverifiedCount
        {
            get
            {
                lock (this.unverifiedGate) return this.unverifiedNodes.Count;
            }
        }

        public bool HasUrgentFlush
        {
            get => this.hasUrgentFlush;
            set => this.hasUrgentFlush = value;
        }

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
            lock (this.unverifiedGate) this.unverifiedNodes.Clear();
            this.hasUrgentFlush = false;
            this.orientation = null;
            this.Changed = false;
            this.Version++;
        }

        public void Load(SavedAtlas saved)
        {
            this.Clear();
            var healed = false;
            foreach (var rawNode in saved.Nodes)
            {
                var node = rawNode;
                if ((int)node.State == 4)
                {
                    node = node with
                    {
                        State = AtlasMapNodeState.None,
                        NoTransit = string.Equals(node.MapId, "RitualLeagueBoss", StringComparison.OrdinalIgnoreCase),
                    };
                    healed = true;
                }
                this.nodes[(node.X, node.Y)] = node;
            }
            this.edges.UnionWith(saved.Edges);
            this.orientation = saved.Orientation;
            if (healed)
            {
                this.Changed = true;
                this.hasUrgentFlush = true;
            }
        }

        public SavedAtlas ToSaved() => new(this.nodes.Values.ToArray(), this.edges.ToArray(), this.orientation);

        public AtlasSnapshot Snapshot() =>
            new(this.nodes.Values.ToArray(), this.edges.ToArray(), this.orientation ?? Orientation.Default);

        public void Collect(ImportantUiElements ui, Vector2 screen, AtlasGroupsConfig groups)
        {
            var renderedThisPass = new HashSet<(int X, int Y)>();
            int renderedModChanges = 0;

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
                var wasRevealed = known != null && (known.Fog == false || known.State != AtlasMapNodeState.None);
                if (known != null && known.MapId != node.MapId) known = null;

                var state = node.State;
                bool failed = (int)state == 4;
                bool gateLocked = false;
                if (failed)
                {
                    state = (AtlasMapNodeState)4;
                }
                else if (state == AtlasMapNodeState.AccessibleNow && ReadNodeGateLocked(node.Address))
                {
                    state = AtlasMapNodeState.None;
                    gateLocked = true;
                }

                bool noTransit = failed || gateLocked ||
                    (state != AtlasMapNodeState.CompletedBase &&
                     string.Equals(node.MapId, "RitualLeagueBoss", StringComparison.OrdinalIgnoreCase));

                var liveFog = ReadFog(node);
                bool? fog = wasRevealed || node.State != AtlasMapNodeState.None ? false : liveFog ?? known?.Fog;
                bool isRendered = liveFog == false;
                bool special = node.Type == "unique" || node.PlayerHideout != null || node.Tags.Count > 0;

                var currentEffects = ReadEffects(node);
                var currentRecruitId = ReadRecruitId(node, groups);
                var currentStats = ReadExpeditionStats(node, groups);
                bool sameBadges = known != null && SameBadges(known.Badges, node.Badges);

                string reward;
                AtlasBadge[] badges;
                string[]? effects;
                string? recruitId;
                string[]? expStats;
                ulong? modSig;

                if (isRendered)
                {
                    renderedThisPass.Add(key);
                    reward = node.PlayerHideout?.RewardName ?? string.Empty;
                    badges = node.Badges.Select(badge => new AtlasBadge(badge.Name, badge.Icon)).ToArray();
                    effects = currentEffects;
                    recruitId = currentRecruitId;
                    expStats = currentStats;
                    modSig = ComputeModSig(node, special);

                    if (known != null && known.ModSig != modSig)
                    {
                        this.hasUrgentFlush = true;
                        if (known.ModSig is not null ||
                            !sameBadges ||
                            !SameStrings(known.Effects, effects) ||
                            !SameStrings(known.ExpeditionStats, expStats))
                        {
                            renderedModChanges++;
                        }
                    }
                }
                else
                {
                    reward = node.PlayerHideout?.RewardName is { Length: > 0 } name ? name : known?.Reward ?? string.Empty;
                    badges = known != null && node.Badges.Count == 0
                        ? known.Badges
                        : node.Badges.Select(badge => new AtlasBadge(badge.Name, badge.Icon)).ToArray();
                    effects = MergeOffscreenStrings(known?.Effects, currentEffects);
                    recruitId = !string.IsNullOrEmpty(currentRecruitId) ? currentRecruitId : known?.RecruitId;
                    expStats = currentStats.Length > 0 ? currentStats : known?.ExpeditionStats;
                    modSig = node.ContentTokens.Count == 0 && (node.Badges.Count == 0 || sameBadges)
                        ? known?.ModSig
                        : (node.ContentTokens.Count > 0 ? ComputeModSig(node, special) : null);
                }

                if (known != null &&
                    known.DisplayName == node.DisplayName &&
                    known.Biome == node.BiomeId &&
                    known.State == state &&
                    known.Special == special &&
                    known.Reward == reward &&
                    known.Fog == fog &&
                    known.NoTransit == noTransit &&
                    known.ModSig == modSig &&
                    SameBadgeArrays(known.Badges, badges) &&
                    SameStrings(known.Effects, effects) &&
                    string.Equals(known.RecruitId, recruitId, StringComparison.OrdinalIgnoreCase) &&
                    SameStrings(known.ExpeditionStats, expStats))
                {
                    continue;
                }

                this.nodes[key] = new AtlasNode(
                    node.MapId, node.DisplayName, key.X, key.Y, node.BiomeId, state,
                    special, reward,
                    badges,
                    fog,
                    effects,
                    recruitId,
                    expStats,
                    noTransit,
                    modSig);
                this.Changed = true;
            }

            if (renderedThisPass.Count > 0 || renderedModChanges >= MassChangeThreshold)
            {
                lock (this.unverifiedGate)
                {
                    if (renderedThisPass.Count > 0)
                        this.unverifiedNodes.ExceptWith(renderedThisPass);

                    if (renderedModChanges >= MassChangeThreshold)
                    {
                        this.hasUrgentFlush = true;
                        foreach (var key in this.nodes.Keys)
                        {
                            if (!renderedThisPass.Contains(key))
                                this.unverifiedNodes.Add(key);
                        }
                    }
                }
            }

            if (this.orientation != null) return;
            this.orientation = MeasureOrientation(ui, screen);
            if (this.orientation != null) this.Changed = true;
        }

        private static bool? ReadFog(AtlasMapNode node) =>
            Core.Process.TryRead<UiElementBaseOffset>(node.Address, out var element) && element.Self == node.Address &&
            Core.Process.TryRead<AtlasNodeOffsets>(node.Address, out var current) &&
            current.GridPosition.X == node.GridPosition.X && current.GridPosition.Y == node.GridPosition.Y
                ? !UiElementBaseFuncs.IsVisibleChecker(element.Flags)
                : null;

        private static bool SameBadges(AtlasBadge[] known, IReadOnlyList<AtlasMapNodeBadge> current)
        {
            if (known.Length != current.Count) return false;
            for (var i = 0; i < known.Length; i++)
            {
                if (!string.Equals(known[i].Name, current[i].Name, StringComparison.Ordinal) ||
                    !string.Equals(known[i].Icon, current[i].Icon, StringComparison.Ordinal))
                    return false;
            }
            return true;
        }

        private static bool SameBadgeArrays(AtlasBadge[] a, AtlasBadge[] b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a.Length != b.Length) return false;
            for (var i = 0; i < a.Length; i++)
            {
                if (!string.Equals(a[i].Name, b[i].Name, StringComparison.Ordinal) ||
                    !string.Equals(a[i].Icon, b[i].Icon, StringComparison.Ordinal))
                    return false;
            }
            return true;
        }

        private static string[]? MergeOffscreenStrings(string[]? known, string[] current)
        {
            if (current.Length == 0) return known;
            if (known is not { Length: > 0 }) return current;

            List<string>? extra = null;
            for (var i = 0; i < current.Length; i++)
            {
                var item = current[i];
                var found = false;
                for (var j = 0; j < known.Length; j++)
                {
                    if (string.Equals(known[j], item, StringComparison.OrdinalIgnoreCase))
                    {
                        found = true;
                        break;
                    }
                }
                if (!found) (extra ??= new List<string>(2)).Add(item);
            }

            if (extra == null) return known;
            var merged = new string[known.Length + extra.Count];
            Array.Copy(known, merged, known.Length);
            for (var i = 0; i < extra.Count; i++) merged[known.Length + i] = extra[i];
            return merged;
        }

        private static ulong ComputeModSig(AtlasMapNode node, bool special)
        {
            const ulong offsetBasis = 14695981039346656037UL;
            const ulong prime = 1099511628211UL;

            static ulong MixByte(ulong h, byte b) => (h ^ b) * prime;
            static ulong MixUInt32(ulong h, uint v)
            {
                h = MixByte(h, (byte)v);
                h = MixByte(h, (byte)(v >> 8));
                h = MixByte(h, (byte)(v >> 16));
                return MixByte(h, (byte)(v >> 24));
            }

            var hash = offsetBasis;
            var displayName = node.DisplayName ?? string.Empty;
            hash = MixUInt32(hash, (uint)displayName.Length);
            for (var i = 0; i < displayName.Length; i++)
            {
                var ch = displayName[i];
                hash = MixByte(hash, (byte)ch);
                hash = MixByte(hash, (byte)(ch >> 8));
            }

            hash = MixByte(hash, special ? (byte)1 : (byte)0);

            var badgeIds = node.BadgeContentIds;
            hash = MixUInt32(hash, (uint)badgeIds.Count);
            for (var i = 0; i < badgeIds.Count; i++)
                hash = MixUInt32(hash, badgeIds[i]);

            var tokens = node.ContentTokens;
            hash = MixUInt32(hash, (uint)tokens.Count);
            for (var i = 0; i < tokens.Count; i++)
                hash = MixUInt32(hash, tokens[i]);

            return hash;
        }

        private static bool SameStrings(string[]? a, string[]? b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null || a.Length != b.Length) return false;
            for (var i = 0; i < a.Length; i++)
                if (!string.Equals(a[i], b[i], StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }

        private static bool ReadNodeGateLocked(IntPtr nodeAddr)
        {
            if (nodeAddr == IntPtr.Zero) return false;
            if (!Core.Process.TryRead<IntPtr>(nodeAddr + 0x10, out var a) || a == IntPtr.Zero) return false;
            if (!Core.Process.TryRead<IntPtr>(a + 0x20, out var b) || b == IntPtr.Zero) return false;
            return Core.Process.TryRead<byte>(b + UnlockedGateByteOffset, out var gateOpen) && gateOpen == 0;
        }

        private static string[] ReadEffects(AtlasMapNode node)
        {
            var seen = new List<string>(4);
            void Add(string? s)
            {
                if (string.IsNullOrWhiteSpace(s) || s[0] == '(') return;
                if (!seen.Contains(s, StringComparer.OrdinalIgnoreCase)) seen.Add(s);
            }

            foreach (var name in node.ContentNames) Add(name);
            foreach (var eff in node.Effects) Add(eff.Description);

            if (node.MapId.StartsWith("ExpeditionSubArea", StringComparison.OrdinalIgnoreCase))
                Add("Powerful Map Boss");
            else if (node.MapId.StartsWith("ExpeditionLogBook", StringComparison.OrdinalIgnoreCase))
                Add("Grand Expedition");
            else if (string.Equals(node.MapId, "PlayerAtlasHideout", StringComparison.OrdinalIgnoreCase))
                Add("Player Hideout");

            if (!node.MapId.StartsWith("Conquerors_Castle_", StringComparison.OrdinalIgnoreCase))
                Add(ReadPinDerivedContent(node.Address));

            return seen.Count == 0 ? Array.Empty<string>() : seen.ToArray();
        }

        private static string? ReadPinDerivedContent(IntPtr nodeAddr)
        {
            if (nodeAddr == IntPtr.Zero) return null;
            Core.Process.TryRead<IntPtr>(nodeAddr + NodeAtlasRowPtrOffset, out var atlasRow);
            var pinRow = IntPtr.Zero;
            if (atlasRow != IntPtr.Zero)
                Core.Process.TryRead<IntPtr>(atlasRow + AtlasRowPinOverrideOffset, out pinRow);
            if (pinRow == IntPtr.Zero &&
                Core.Process.TryRead<IntPtr>(nodeAddr + NodeDatRowPtrOffset, out var mapRow) && mapRow != IntPtr.Zero)
            {
                Core.Process.TryRead<IntPtr>(mapRow + MapRowPinOffset, out pinRow);
            }

            if (pinRow == IntPtr.Zero ||
                !Core.Process.TryRead<IntPtr>(pinRow, out var keyPtr) || keyPtr == IntPtr.Zero)
                return null;

            var pinKey = ReadWideString(keyPtr, 64);
            if (string.Equals(pinKey, "Conquerors_Defend", StringComparison.OrdinalIgnoreCase))
                return "Conquerors Defend (reset)";
            if (pinKey.StartsWith("Conquerors_Attack", StringComparison.OrdinalIgnoreCase))
                return "Conquerors Attack";
            return null;
        }

        private static string ReadWideString(IntPtr address, int maxChars)
        {
            if (address == IntPtr.Zero || maxChars <= 0)
                return string.Empty;

            Span<char> buf = stackalloc char[maxChars];
            int len = 0;
            for (; len < maxChars; len++)
            {
                if (!Core.Process.TryRead<ushort>(address + (len * sizeof(ushort)), out var code) || code == 0)
                    break;
                buf[len] = (char)code;
            }
            return len == 0 ? string.Empty : new string(buf[..len]);
        }

        private static string? ReadRecruitId(AtlasMapNode node, AtlasGroupsConfig groups)
        {
            if (!node.MapId.StartsWith("Conquerors", StringComparison.OrdinalIgnoreCase) ||
                !node.MapId.Contains("Recruit", StringComparison.OrdinalIgnoreCase) ||
                node.Address == IntPtr.Zero)
                return null;

            return Core.Process.TryRead<byte>(node.Address + RecruitRowByteOffset, out var row)
                ? groups.TryResolveRecruitId(row)
                : null;
        }

        private static string[] ReadExpeditionStats(AtlasMapNode node, AtlasGroupsConfig groups)
        {
            var tokens = node.ContentTokens;
            if (tokens.Count == 0) return Array.Empty<string>();

            var packed = false;
            foreach (var t in tokens)
            {
                if ((t >> 16) != 0)
                {
                    packed = true;
                    break;
                }
            }

            var list = new List<string>(4);
            if (packed)
            {
                foreach (var t in tokens)
                {
                    if (groups.TryResolveExpeditionStat(t & 0xFFFFu) is { } stat &&
                        !list.Contains(stat, StringComparer.OrdinalIgnoreCase))
                        list.Add(stat);
                }
            }
            else if ((tokens.Count & 1) == 0)
            {
                for (var i = 0; i < tokens.Count; i += 2)
                {
                    if (groups.TryResolveExpeditionStat(tokens[i] & 0xFFFFu) is { } stat &&
                        !list.Contains(stat, StringComparer.OrdinalIgnoreCase))
                        list.Add(stat);
                }
            }

            return list.Count == 0 ? Array.Empty<string>() : list.ToArray();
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
