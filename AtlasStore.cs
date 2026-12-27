namespace AtlasWorldMap
{
    using System.Numerics;
    using Newtonsoft.Json;

    internal static class AtlasStore
    {
        private const int CurrentVersion = 2;
        private const int MinSupportedVersion = 1;

        public static string PathFor(string pluginDirectory, string character)
        {
            var name = string.Concat(character.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
            return Path.Join(pluginDirectory, "config", $"atlas_{name}.json");
        }

        public static void Save(string path, SavedAtlas atlas)
        {
            var file = new FileData { Version = CurrentVersion, Nodes = atlas.Nodes };
            if (atlas.Orientation is { } o) file.Orientation = [o.X.X, o.X.Y, o.Y.X, o.Y.Y];
            file.Edges = new int[atlas.Edges.Length * 4];
            for (var i = 0; i < atlas.Edges.Length; i++)
            {
                var (a, b) = atlas.Edges[i];
                file.Edges[i * 4] = a.X;
                file.Edges[(i * 4) + 1] = a.Y;
                file.Edges[(i * 4) + 2] = b.X;
                file.Edges[(i * 4) + 3] = b.Y;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonConvert.SerializeObject(file));
            File.Move(temporary, path, overwrite: true);
        }

        public static SavedAtlas? Load(string path)
        {
            if (!File.Exists(path)) return null;
            var file = JsonConvert.DeserializeObject<FileData>(File.ReadAllText(path));
            if (file is not { Nodes: not null, Edges: not null } ||
                file.Version < MinSupportedVersion || file.Version > CurrentVersion ||
                Array.Exists(file.Nodes, node => node is not { MapId: not null, DisplayName: not null, Reward: not null, Badges: not null }))
                throw new InvalidDataException("The saved Atlas file is not valid.");

            var edges = new Edge[file.Edges.Length / 4];
            for (var i = 0; i < edges.Length; i++)
            {
                edges[i] = new Edge(
                    (file.Edges[i * 4], file.Edges[(i * 4) + 1]), (file.Edges[(i * 4) + 2], file.Edges[(i * 4) + 3]));
            }

            Orientation? orientation = file.Orientation is { Length: 4 } o
                ? new Orientation(new Vector2(o[0], o[1]), new Vector2(o[2], o[3]))
                : null;
            return new SavedAtlas(file.Nodes, edges, orientation);
        }

        private sealed class FileData
        {
            public int Version { get; set; }

            public float[]? Orientation { get; set; }

            public AtlasNode[]? Nodes { get; set; }

            public int[]? Edges { get; set; }
        }
    }
}
