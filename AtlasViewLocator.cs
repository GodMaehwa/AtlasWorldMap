namespace AtlasWorldMap
{
    using System.Numerics;
    using GameHelper.RemoteObjects.States.InGameStateObjects;

    internal sealed class AtlasViewLocator
    {
        private const int Radius = 6;
        private const int CoarseSamples = 300;
        private const int MaxSteps = 6;
        private readonly Dictionary<(int X, int Y), AtlasMapNode> index = new();
        private Vector2? last;

        public void Reset()
        {
            this.index.Clear();
            this.last = null;
        }

        public void UpdateIndex(ImportantUiElements ui)
        {
            this.index.Clear();
            foreach (var node in ui.AtlasMaps) this.index[(node.GridPosition.X, node.GridPosition.Y)] = node;
        }

        public Vector2? Locate(ImportantUiElements ui, Vector2 screen)
        {
            if (this.index.Count == 0 || screen.X <= 0f || screen.Y <= 0f) return null;
            var center = screen * 0.5f;
            var found = this.last is { } start ? this.Refine(ui, screen, center, start) : null;
            if (found == null && this.NearestSample(ui, center) is { } sample) found = this.Refine(ui, screen, center, sample);
            this.last = found;
            return found;
        }

        private Vector2? Refine(ImportantUiElements ui, Vector2 screen, Vector2 center, Vector2 guess)
        {
            var samples = new List<(Vector2 Grid, Vector2 Screen)>();
            for (var step = 0; step < MaxSteps; step++)
            {
                samples.Clear();
                var middleX = (int)MathF.Round(guess.X);
                var middleY = (int)MathF.Round(guess.Y);
                for (var x = middleX - Radius; x <= middleX + Radius; x++)
                for (var y = middleY - Radius; y <= middleY + Radius; y++)
                {
                    if (this.index.TryGetValue((x, y), out var node) && ScreenCenter(ui, node) is { } position)
                        samples.Add((new Vector2(x, y), position));
                }

                if (Fit(samples, center) is not { } next || !float.IsFinite(next.X) || !float.IsFinite(next.Y)) return null;
                if (Vector2.Distance(next, guess) < 1f)
                {
                    return samples.Any(sample => sample.Screen.X >= 0f && sample.Screen.Y >= 0f &&
                        sample.Screen.X <= screen.X && sample.Screen.Y <= screen.Y) ? next : null;
                }

                var move = next - guess;
                guess += move.Length() > 60f ? Vector2.Normalize(move) * 60f : move;
            }

            return null;
        }

        private Vector2? NearestSample(ImportantUiElements ui, Vector2 center)
        {
            Vector2? best = null;
            var bestDistance = float.MaxValue;
            var stride = Math.Max(1, this.index.Count / CoarseSamples);
            var i = 0;
            foreach (var (key, node) in this.index)
            {
                if (i++ % stride != 0 || ScreenCenter(ui, node) is not { } position) continue;
                var distance = Vector2.DistanceSquared(position, center);
                if (distance >= bestDistance) continue;
                bestDistance = distance;
                best = new Vector2(key.X, key.Y);
            }

            return best;
        }

        private static Vector2? ScreenCenter(ImportantUiElements ui, AtlasMapNode node)
        {
            if (ui.Atlas[node.Index] is not { } element || element.Address != node.Address) return null;
            return element.Position + (element.Size * 0.5f);
        }

        private static Vector2? Fit(List<(Vector2 Grid, Vector2 Screen)> samples, Vector2 target)
        {
            if (samples.Count < 3) return null;
            float Weight(Vector2 position) => 1f / (1f + (Vector2.DistanceSquared(position, target) / 40_000f));

            var total = 0f;
            var gridMean = Vector2.Zero;
            var screenMean = Vector2.Zero;
            foreach (var (grid, position) in samples)
            {
                var weight = Weight(position);
                total += weight;
                gridMean += grid * weight;
                screenMean += position * weight;
            }

            gridMean /= total;
            screenMean /= total;

            float sxx = 0f, sxy = 0f, syy = 0f;
            var gx = Vector2.Zero;
            var gy = Vector2.Zero;
            foreach (var (grid, position) in samples)
            {
                var weight = Weight(position);
                var s = position - screenMean;
                var g = (grid - gridMean) * weight;
                sxx += weight * s.X * s.X;
                sxy += weight * s.X * s.Y;
                syy += weight * s.Y * s.Y;
                gx += g * s.X;
                gy += g * s.Y;
            }

            var spread = (sxx * syy) - (sxy * sxy);
            if (spread <= 0.001f * sxx * syy) return null;
            var offset = target - screenMean;
            var columnX = ((gx * syy) - (gy * sxy)) / spread;
            var columnY = ((gy * sxx) - (gx * sxy)) / spread;
            return gridMean + (columnX * offset.X) + (columnY * offset.Y);
        }
    }
}
