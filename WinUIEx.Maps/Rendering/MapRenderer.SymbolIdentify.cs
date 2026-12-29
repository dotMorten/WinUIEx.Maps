using System.Numerics;
using System.Runtime.InteropServices;

namespace WinUIEx.Maps.Rendering;

internal sealed partial class MapRenderer
{
    internal sealed class NonTextFeatures
    {
        private readonly HashSet<VectorTileFeature> _features = new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<FeatureQueryKey> _keys = [];

        internal void Add(VectorTileFeature feature)
        {
            if (feature is KeyedVectorTileFeature keyed)
                _keys.Add(keyed.QueryKey);
            else
                _features.Add(feature);
        }

        internal bool Contains(VectorTileFeature feature) => feature is KeyedVectorTileFeature keyed
            ? _keys.Contains(keyed.QueryKey) : _features.Contains(feature);
    }

    private static void BuildIdentifySymbols(IdentifyFrame frame, IdentifyFrame labels, IdentifyLayer layer,
        MapScene scene, NonTextFeatures? drawn, List<LabelCollisionRectangle> higherLabels, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (layer.Textures.Count == 0 || !layer.Tiles.Any(t => t.Symbols.Symbols.Length != 0))
            return;

        VectorSymbolRenderWorkspace workspace = new();
        List<VectorTileFeature?> owners = [];
        long nextGroup = 0;
        foreach (IdentifyTile tile in layer.Tiles)
        {
            token.ThrowIfCancellationRequested();
            if (tile.Symbols.Symbols.Length == 0)
                continue;
            int start = workspace.Placements.Count;
            var symbols = IdentifySymbolOwners(tile.Symbols.Symbols, tile.Features.Features, owners, token);
            ProjectVectorSymbols(new VectorSymbolProjectionData(symbols), tile.Tile,
                scene.ViewportWidth, scene.ViewportHeight, scene.Heading, scene.Pitch,
                workspace.Placements, workspace.Projection);
            var projected = CollectionsMarshal.AsSpan(workspace.Placements)[start..];
            AssignSymbolCollisionGroups(projected, ref nextGroup, workspace);
            workspace.DrawTiles.Add(new(start, projected.Length, tile.Opacity));
        }
        token.ThrowIfCancellationRequested();
        FindIncompleteLabelGroups(workspace.Placements, layer.Textures.ContainsKey,
            workspace.IncompleteLabelGroups, out _);
        List<LabelCollisionRectangle> blockers = [];
        ResolveLabelCollisions(workspace.Placements, workspace.IncompleteLabelGroups, workspace, higherLabels, blockers);
        foreach (var tile in workspace.DrawTiles)
        {
            token.ThrowIfCancellationRequested();
            foreach (var placement in CollectionsMarshal.AsSpan(workspace.Placements).Slice(tile.StartIndex, tile.Count))
            {
                if (placement.CollisionGroup >= 0 && !workspace.AcceptedCollisionGroups.Contains(placement.CollisionGroup))
                    continue;
                var draw = placement with { Opacity = placement.Opacity * tile.Opacity };
                if (placement.Run.Glyphs is not { } glyphs)
                {
                    workspace.DrawablePlacements.Add(draw);
                    continue;
                }
                foreach (var glyph in glyphs)
                {
                    var bounds = placement.Run.Project(glyph);
                    workspace.DrawablePlacements.Add(draw with
                    {
                        TextureId = glyph.TextureId, Run = default,
                        Width = bounds.Width, Height = bounds.Height, Left = bounds.Left, Top = bounds.Top
                    });
                }
            }
        }
        if (drawn is not null)
            ExcludeAnnotationLabels(workspace.DrawablePlacements, owners, drawn, layer.Textures,
                layer.Surface, token);
        if (workspace.DrawablePlacements.Count == 0)
        {
            higherLabels.AddRange(blockers);
            return;
        }

        SymbolIdentifySource source = new(layer.Surface, layer.Samples);
        SymbolIdentifySource? text = null;
        foreach (var (placement, halo) in IdentifySymbolDrawOrder(workspace.DrawablePlacements, token))
        {
            token.ThrowIfCancellationRequested();
            long group = placement.SymbolGroupId;
            if (owners[(int)(group < 0 ? ~group : group)] is { } feature &&
                layer.Textures.TryGetValue(placement.TextureId, out var pixels))
            {
                var target = workspace.IsStandalone(placement)
                    ? text ??= new(layer.Surface, layer.Samples) : source;
                target.Add(feature, placement, pixels, halo);
            }
        }
        frame.Add(source);
        if (text is not null)
            labels.Add(text);
        higherLabels.AddRange(blockers);
    }

    internal static void ExcludeAnnotationLabels(List<VectorSymbolPlacement> placements,
        List<VectorTileFeature?> owners, NonTextFeatures drawn, Dictionary<long, MapIconPixelData> textures,
        RenderSurfaceSize surface, CancellationToken token)
    {
        // Only accepted icons count. Collision layout also retains offscreen group members.
        foreach (ref readonly var placement in CollectionsMarshal.AsSpan(placements))
        {
            token.ThrowIfCancellationRequested();
            if (placement.Kind == VectorSymbolKind.Text ||
                placement.Opacity * (placement.IconPaint.Circle is { } circle
                    ? Math.Max(circle.Color.W, circle.StrokeColor.W) : placement.IconPaint.Color.W) <= 0 ||
                placement.Width <= 0 || placement.Height <= 0 || !textures.ContainsKey(placement.TextureId) ||
                Owner(placement.SymbolGroupId) is not { } feature)
                continue;
            GetVectorSymbolBounds(placement, out double left, out double top, out double right, out double bottom);
            if (right > 0 && bottom > 0 && left < surface.LogicalWidth && top < surface.LogicalHeight)
                drawn.Add(feature);
        }
        placements.RemoveAll(p => p.Kind == VectorSymbolKind.Text &&
            Owner(p.SymbolGroupId) is { } feature && drawn.Contains(feature));

        VectorTileFeature? Owner(long group) => owners[(int)(group < 0 ? ~group : group)];
    }

    internal static VectorTileSymbol[] IdentifySymbolOwners(VectorTileSymbol[] symbols,
        VectorTileFeature[] features, List<VectorTileFeature?> owners, CancellationToken token)
    {
        // Only worker copies carry frame-wide indices. Negative ids keep patterns out of collision.
        Dictionary<long, int> groups = [];
        HashSet<int> pointOrders = [];
        Dictionary<VectorTilePoint[], VectorTileFeature> paths = [];
        bool needPaths = false;
        foreach (var symbol in symbols)
        {
            if (symbol.LinePoints is not null)
                needPaths = true;
            else
                pointOrders.Add(symbol.StyleLayerOrder);
            if (symbol.SymbolGroupId >= 0 && groups.TryAdd(symbol.SymbolGroupId, owners.Count))
                owners.Add(null);
        }
        foreach (var feature in features)
        {
            token.ThrowIfCancellationRequested();
            if (needPaths)
                foreach (var path in feature.EnumerateLinePaths())
                    paths[path.Points] = feature;
            if (pointOrders.Count == 0)
                continue;
            int count = VectorStyleAssets.GetPointSymbolCount(feature);
            for (int index = 0; index < count; index++)
                foreach (int order in pointOrders)
                    if (groups.TryGetValue(VectorStyleAssets.CreateSymbolGroupId(order, feature, index), out int id))
                        owners[id] = feature;
        }

        var copies = new VectorTileSymbol[symbols.Length];
        for (int i = 0; i < symbols.Length; i++)
        {
            var symbol = symbols[i];
            var owner = symbol.LinePoints is { } path ? paths.GetValueOrDefault(path) : null;
            int id;
            if (symbol.SymbolGroupId < 0)
            {
                id = ~owners.Count;
                owners.Add(owner);
            }
            else
            {
                id = groups[symbol.SymbolGroupId];
                if (owner is not null)
                    owners[id] = owner;
            }
            copies[i] = symbol with { Layout = symbol.Layout with { SymbolGroupId = id } };
        }
        return copies;
    }

    internal static IEnumerable<(VectorSymbolPlacement Placement, bool Halo)> IdentifySymbolDrawOrder(
        List<VectorSymbolPlacement> placements, CancellationToken token)
    {
        // Mirror PrepareVectorBatches without creating GPU instances or retaining any render workspace.
        HashSet<int> sensitive = [];
        foreach (var placement in placements)
            if (placement.CollisionGroup < 0 || placement.AllowOverlap || placement.IgnorePlacement)
                sensitive.Add(placement.StyleLayerOrder);

        var safe = placements.Where(p => !sensitive.Contains(p.StyleLayerOrder))
            .GroupBy(p => new PreparedVectorBatchKey(p.StyleLayerOrder,
                new(p.TextureId, p.Kind, p.Paint, p.IconPaint, p.Opacity))).ToList();
        safe.Sort(static (a, b) =>
        {
            int order = a.Key.StyleLayerOrder.CompareTo(b.Key.StyleLayerOrder);
            return order != 0 ? order : a.Key.Batch.Kind.CompareTo(b.Key.Batch.Kind);
        });
        token.ThrowIfCancellationRequested();
        var ordered = BatchVectorSymbolsByTexture(
            placements.Where(p => sensitive.Contains(p.StyleLayerOrder)).ToArray());
        var draws = safe.SelectMany(group => group).Concat(ordered.SelectMany(b => b.Placements))
            .OrderBy(p => p.StyleLayerOrder).ToArray();
        for (int start = 0; start < draws.Length;)
        {
            token.ThrowIfCancellationRequested();
            var first = draws[start];
            int end = start + 1;
            if (first.Kind == VectorSymbolKind.Text)
            {
                bool separate = sensitive.Contains(first.StyleLayerOrder);
                while (end < draws.Length && draws[end].Kind == VectorSymbolKind.Text &&
                    draws[end].StyleLayerOrder == first.StyleLayerOrder &&
                    (!separate || GetTextDrawGroup(draws[end]) == GetTextDrawGroup(first)))
                    end++;
                for (int i = start; i < end; i++)
                    if (draws[i].Paint.HaloColor.W > 0)
                        yield return (draws[i], true);
            }
            for (int i = start; i < end; i++)
                yield return (draws[i], false);
            start = end;
        }
    }

    // Built in draw order on the identify worker, then shared read-only.
    internal sealed class SymbolIdentifySource(RenderSurfaceSize surface, int samples = 1) : IIdentifySource
    {
        private const int CellSize = 48;
        private readonly int _columns = ((int)surface.PixelWidth + CellSize - 1) / CellSize;
        private readonly List<int>?[] _cells = new List<int>?[
            (((int)surface.PixelWidth + CellSize - 1) / CellSize) *
            (((int)surface.PixelHeight + CellSize - 1) / CellSize)];
        private readonly List<Entry> _entries = [];

        internal void Add(VectorTileFeature feature, VectorSymbolPlacement placement, MapIconPixelData pixels, bool halo)
        {
            var paint = placement.Paint;
            var circle = placement.IconPaint.Circle;
            float opacity = (float)placement.Opacity;
            bool text = placement.Kind == VectorSymbolKind.Text;
            float alpha = (circle?.Color.W ?? (text ? paint.Color.W : placement.IconPaint.Color.W)) * opacity;
            float haloAlpha = circle is not null ? circle.StrokeColor.W * opacity : halo ? paint.HaloColor.W * opacity : 0;
            if ((circle is not null ? Math.Max(alpha, haloAlpha) : halo ? haloAlpha : alpha) <= 0)
                return;

            // Match CreateIconInstance's float conversion before undoing IconVertex and the viewport.
            var (sin, cos) = Math.SinCos(placement.Rotation);
            float width = (float)surface.LogicalWidth, height = (float)surface.LogicalHeight;
            Vector4 transform = new(
                (float)(2 * placement.Width * cos / width),
                (float)(-2 * placement.Width * sin / height),
                (float)(-2 * placement.Height * sin / width),
                (float)(-2 * placement.Height * cos / height));
            Vector4 offset = new(
                (float)((2 * placement.Left + placement.Width) / width - 1),
                (float)(1 - (2 * placement.Top + placement.Height) / height), 0, 0);
            if (circle is not null)
                (transform, offset) = CreateCircleInstance(placement, width, height);
            float halfWidth = (float)(surface.LogicalWidth * surface.ScaleX) / 2;
            float halfHeight = (float)(surface.LogicalHeight * surface.ScaleY) / 2;
            Vector2 center = new((1 + offset.X) * halfWidth, (1 - offset.Y) * halfHeight);
            Vector2 horizontal = new(transform.X * halfWidth, -transform.Y * halfHeight);
            Vector2 vertical = new((transform.Z + offset.X * offset.W) * halfWidth,
                -(transform.W + offset.Y * offset.W) * halfHeight);
            float det = horizontal.X * vertical.Y - horizontal.Y * vertical.X;
            if (!float.IsFinite(det) || det == 0)
                return;
            Vector2 extent = (Vector2.Abs(horizontal) + Vector2.Abs(vertical)) / Math.Max(1e-7f, 2 - offset.W);
            Vector2 min = Vector2.Max(center - extent, Vector2.Zero);
            Vector2 max = Vector2.Min(center + extent, new(surface.PixelWidth, surface.PixelHeight));
            if (min.X >= max.X || min.Y >= max.Y)
                return;

            int index = _entries.Count;
            _entries.Add(new(feature, pixels, center,
                new Vector2(vertical.Y, -horizontal.Y) / det,
                new Vector2(-vertical.X, horizontal.X) / det,
                text, alpha, haloAlpha, (float)paint.HaloOffset, (float)paint.HaloBlur, circle, offset.W));
            for (int row = (int)min.Y / CellSize; row * CellSize < max.Y; row++)
            {
                for (int col = (int)min.X / CellSize; col * CellSize < max.X; col++)
                    (_cells[row * _columns + col] ??= []).Add(index);
            }
        }

        public void Query(double x, double y, ref IdentifyQuery query)
        {
            if (!(x >= 0 && y >= 0 && x < surface.LogicalWidth && y < surface.LogicalHeight))
                return;
            int px = (int)(x * surface.ScaleX), py = (int)(y * surface.ScaleY);
            var cell = _cells[(py / CellSize) * _columns + px / CellSize];
            if (cell is null)
                return;
            var entries = CollectionsMarshal.AsSpan(_entries);
            for (int i = cell.Count - 1; i >= 0; i--)
            {
                ref readonly Entry entry = ref entries[cell[i]];
                if (entry.Painted(px, py, samples) && query.Hit(entry.Feature, cell[i]))
                    return;
            }
        }

        private readonly record struct Entry(VectorTileFeature Feature, MapIconPixelData Pixels,
            Vector2 Center, Vector2 Dx, Vector2 Dy, bool Text, float Alpha, float HaloAlpha,
            float HaloOffset, float HaloBlur, VectorCirclePaint? Circle, float Perspective)
        {
            private Vector2 ProjectUv(Vector2 uv)
            {
                if (Perspective == 0)
                    return uv;
                var local = uv - new Vector2(0.5f);
                return new Vector2(0.5f) + local / Math.Max(1e-7f, 1 + Perspective * local.Y);
            }

            internal bool Painted(int x, int y, int samples)
            {
                Vector2 delta = new Vector2(x + 0.5f, y + 0.5f) - Center;
                Vector2 uv = new Vector2(0.5f) + delta.X * Dx + delta.Y * Dy;
                if (samples == 4)
                {
                    // Standard 4x coverage locations; the pixel shader still samples at center.
                    Vector2 a = (Dx + 3 * Dy) / 8, b = (3 * Dx - Dy) / 8;
                    if (!Inside(ProjectUv(uv - a)) && !Inside(ProjectUv(uv + a)) &&
                        !Inside(ProjectUv(uv - b)) && !Inside(ProjectUv(uv + b)))
                        return false;
                }
                else if (!Inside(ProjectUv(uv)))
                    return false;

                if (Circle is { } circle)
                {
                    float d = Vector2.Distance(ProjectUv(uv), new Vector2(0.5f));
                    float ddx = Vector2.Distance(ProjectUv(uv + ((x & 1) == 0 ? Dx : -Dx)), new Vector2(0.5f)) - d;
                    float ddy = Vector2.Distance(ProjectUv(uv + ((y & 1) == 0 ? Dy : -Dy)), new Vector2(0.5f)) - d;
                    float width = Math.Max(0.000001f, Math.Max(
                        (Math.Abs(ddx) + Math.Abs(ddy)) * 0.5f,
                        (float)(circle.Blur * circle.Radius / circle.Diameter)));
                    float inner = circle.Radius <= 0 ? 0 :
                        1 - Coverage(d, (float)(circle.Radius / circle.Diameter), width);
                    float outer = 1 - Coverage(d, (float)((circle.Radius + circle.StrokeWidth) / circle.Diameter), width);
                    return inner * Alpha + Math.Max(outer - inner, 0) * HaloAlpha > 0;
                }
                if (!Text)
                    return Sample(uv, 3) * Alpha > 0;

                // GlyphPixel uses fwidth over a 2x2 physical pixel quad, not adjacent texels.
                float distance = Sample(uv, 2);
                float dx = Sample((x & 1) == 0 ? uv + Dx : uv - Dx, 2) - distance;
                float dy = Sample((y & 1) == 0 ? uv + Dy : uv - Dy, 2) - distance;
                float smoothing = Math.Max((Math.Abs(dx) + Math.Abs(dy)) * 0.5f, 1f / 64);
                float fill = Coverage(distance, 0.75f, smoothing);
                if (HaloAlpha == 0)
                    return fill * Alpha > 0;
                float halo = Coverage(distance, 0.75f - HaloOffset, smoothing + HaloBlur);
                return halo * (1 - fill) * HaloAlpha / Math.Max(1 - fill * Alpha, 0.000001f) > 0;
            }

            private float Sample(Vector2 uv, int channel) =>
                IdentifyTexture.Sample(Pixels.Pixels, Pixels.Width, Pixels.Height, uv.X, uv.Y, channel);

            private static bool Inside(Vector2 uv) =>
                uv.X >= 0 && uv.X < 1 && uv.Y >= 0 && uv.Y < 1;

            private static float Coverage(float value, float threshold, float smoothing)
            {
                float t = Math.Clamp((value - (threshold - smoothing)) / (2 * smoothing), 0, 1);
                return t * t * (3 - 2 * t);
            }
        }
    }
}
