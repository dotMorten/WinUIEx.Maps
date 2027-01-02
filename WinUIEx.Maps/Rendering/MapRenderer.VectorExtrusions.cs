using System.Diagnostics;
using System.Numerics;
using WinUIEx.Maps.Rendering.Diagnostics;
using static WinUIEx.Maps.Rendering.DirectXInterop;

namespace WinUIEx.Maps.Rendering;

internal sealed partial class MapRenderer
{
    private ExtrusionState? _extrusions;
    private bool _drawingExtrusions;
    private bool _extrusionCoverageInvalidated;
    private int _vectorOrderMinimum = int.MinValue, _vectorOrderMaximum = int.MaxValue;

    private bool IsVectorOrderVisible(int order) =>
        order >= _vectorOrderMinimum && order < _vectorOrderMaximum;

    internal MapScene CreateVectorRequestScene(long sourceId, MapScene scene)
    {
        lock (RenderLock)
        {
            return _rasterLayers.TryGetValue(sourceId, out var state) && state.VectorStyleAssets?.HasExtrusions == true
                ? CreateExtrusionScene(scene)
                : MapCamera.CreateLabelCollisionScene(scene);
        }
    }

    private static MapScene CreateExtrusionScene(MapScene scene, double margin = MapCamera.LabelCollisionMargin) => MapCamera.CreateScene(
        scene.Longitude, scene.Latitude, scene.Zoom, scene.TileZoom, scene.ViewportWidth,
        scene.ViewportHeight, scene.Heading, scene.Pitch, margin,
        includeElevatedGeometry: true);

    private MapCamera.TileBounds GetExtrusionMeshBounds(VectorStyleAssets assets, int tileZoom) =>
        MapCamera.GetTileBounds(_scene!, tileZoom, GetExtrusionMeshMargin(assets), true);

    private double GetExtrusionMeshMargin(VectorStyleAssets assets)
    {
        // Label overscan is not building coverage. Keep a small pan reserve and the
        // camera footprint for tall buildings. Translated styles retain the full request area.
        double zoom = assets.GetStyleZoom(_displayZoom);
        foreach (var layer in assets.ExtrusionLayers)
        {
            if (layer.EvaluateVisibility(zoom) == VectorStyleVisibilityResult.Visible &&
                layer.TryEvaluateLayer(zoom, out var paint) && (paint.TranslateX != 0 || paint.TranslateY != 0))
                return MapCamera.LabelCollisionMargin;
        }
        return 32;
    }

    internal long ExtrusionResourceBytesForTest => _extrusions?.Resources?.ByteSize ?? 0;
    internal long ExtrusionMeshBytesForTest =>
        _extrusions?.Frames.Values.Sum(frame => frame.Meshes.Values.Sum(
            mesh => mesh.Parts.Sum(part => part.Buffer.ByteSize))) ?? 0;

    private sealed class ExtrusionState : IDisposable
    {
        internal readonly Dictionary<long, ExtrusionFrame> Frames = [];
        internal ExtrusionResources? Resources;
        public void Dispose()
        {
            foreach (var frame in Frames.Values)
                frame.Dispose();
            Frames.Clear();
            Resources?.Dispose();
            Resources = null;
        }
    }

    private sealed record ExtrusionPart(int Order, long TextureId,
        double PatternWidth, double PatternHeight, ExtrusionMeshBuffer Buffer);

    private sealed record ExtrusionTileMesh(object Identity, ExtrusionPart[] Parts, int Failures) : IDisposable
    {
        public void Dispose()
        {
            foreach (var part in Parts)
                part.Buffer.Dispose();
        }
    }

    private readonly record struct ExtrusionBatch(
        VectorTileInstanceKey Instance, ExtrusionPart Part, ReliefRectangle Clip);

    private sealed record ExtrusionFrame(
        VectorGeometryPreparationKey Key, VectorStyleAssets Assets, int TileSize,
        Dictionary<TileId, ExtrusionTileMesh> Meshes, ExtrusionBatch[] Batches, int Failures) : IDisposable
    {
        public void Dispose()
        {
            foreach (var mesh in Meshes.Values)
                mesh.Dispose();
        }
    }

    private static Dictionary<TileId, ExtrusionTileMesh> BuildExtrusionMeshes(
        VectorGeometryPreparationInput input, CancellationToken cancellationToken)
    {
        Dictionary<TileId, ExtrusionTileMesh> result = [];
        try
        {
            foreach (var tile in input.ExtrusionTiles!)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Dictionary<(int Order, long Texture, double Width, double Height), ExtrusionMeshBuffer> buffers = [];
                try
                {
                    foreach (var extrusion in tile.Resolution.Extrusions)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var key = (extrusion.Order, extrusion.Paint.TextureId,
                            extrusion.Paint.PatternWidth, extrusion.Paint.PatternHeight);
                        if (!buffers.TryGetValue(key, out var buffer))
                            buffers.Add(key, buffer = new());
                        VectorExtrusionGeometry.Append(tile.Id, extrusion, buffer, cancellationToken, input.Layer.TileSize);
                    }
                    foreach (var pair in buffers)
                    {
                        pair.Value.Upload(input.DevicePointer, pair.Key.Texture != 0, cancellationToken);
                    }
                    var parts = buffers.Select(pair => new ExtrusionPart(pair.Key.Order, pair.Key.Texture,
                        pair.Key.Width, pair.Key.Height, pair.Value)).ToArray();
                    result.Add(tile.Id, new(tile.Identity, parts, tile.Resolution.EvaluationFailures));
                    buffers.Clear();
                }
                finally
                {
                    foreach (var buffer in buffers.Values)
                        buffer.Dispose();
                }
            }
            return result;
        }
        catch
        {
            foreach (var mesh in result.Values)
                mesh.Dispose();
            throw;
        }
    }

    private ExtrusionFrame? GetReusableExtrusionFrame(LayerRenderSnapshot layer, RasterLayerState state) =>
        _extrusions is not null && _extrusions.Frames.TryGetValue(layer.RuntimeId, out var frame) &&
        frame.Key.Generation == state.Generation && frame.Key.DeviceEpoch == _deviceEpoch &&
        frame.TileSize == layer.TileSize && frame.Assets == state.VectorStyleAssets &&
        frame.Assets.CanReuseExtrusions(frame.Key.Zoom, _displayZoom) ? frame : null;

    private bool AcceptExtrusionFrame(LayerRenderSnapshot layer, RasterLayerState state, PreparedVectorGeometryFrame prepared)
    {
        if (prepared.ExtrusionMeshes is not { } built)
            return false;
        var reusable = GetReusableExtrusionFrame(layer, state);
        Dictionary<TileId, ExtrusionTileMesh> meshes = new(prepared.IncludedTiles.Count);
        List<ExtrusionBatch> batches = new(prepared.IncludedTiles.Count);
        int failures = 0;
        // The worker owns only newly uploaded meshes. Borrow previous buffers only here,
        // under the render lock, after checking that their tile content is still current.
        HashSet<VectorTileInstanceKey> included = [];
        foreach (var instance in prepared.IncludedTiles)
        {
            TileId id = instance.Tile.Id;
            if (!prepared.Key.ExtrusionBounds.Contains(instance.WorldX, id.Y))
                continue;
            included.Add(instance);
            if (!built.TryGetValue(id, out var mesh) &&
                (reusable is null || !reusable.Meshes.TryGetValue(id, out mesh)))
                return false;
            if (!_vectorTiles.TryGetValue(instance.Tile, out var tile) || mesh.Identity != tile.ExtrusionIdentity)
                return false;
            meshes.TryAdd(id, mesh);
            failures += mesh.Failures;
            foreach (var part in mesh.Parts)
                batches.Add(new(instance, part, new(0, 0, 1, 1)));
        }
        int reusedCount = meshes.Count - built.Count;
        int activeBatches = batches.Count;
        if (reusable is not null)
            RetainExtrusionFallback(reusable, included, meshes, batches);

        _extrusions ??= new();
        _extrusions.Frames.TryGetValue(layer.RuntimeId, out var previous);
        _extrusions.Frames[layer.RuntimeId] = new(prepared.Key, state.VectorStyleAssets!, layer.TileSize,
            meshes, batches.ToArray(), failures);
        prepared.ExtrusionMeshes = null;
        if (previous is not null)
        {
            foreach (var (id, mesh) in previous.Meshes)
                if (!meshes.TryGetValue(id, out var current) || !ReferenceEquals(current, mesh))
                    mesh.Dispose();
        }
        MapControlEventSource.Log.VectorExtrusionMeshReuse(built.Count, reusedCount, batches.Count - activeBatches);
        if (!_extrusions.Frames.Values.Any(frame => frame.Batches.Any(batch => batch.Part.Buffer.Count != 0)))
        {
            _extrusions.Resources?.Dispose();
            _extrusions.Resources = null;
        }
        if (failures != 0)
            MapControlEventSource.Log.VectorExtrusionRenderBatch(0, 0, failures, 0, 0);
        return true;
    }

    private void RetainExtrusionFallback(ExtrusionFrame previous, HashSet<VectorTileInstanceKey> included,
        Dictionary<TileId, ExtrusionTileMesh> meshes, List<ExtrusionBatch> batches)
    {
        // All incoming instances belong to one source level. Same-level and ancestor
        // replacements are exact lookups; only a partially covered parent needs clipping.
        int zoom = included.Count == 0 ? -1 : included.First().Tile.Id.Zoom;
        Dictionary<int, MapCamera.TileBounds> bounds = [];
        Dictionary<int, Dictionary<(int X, int Y), List<ReliefRectangle>>> descendants = [];
        List<ReliefRectangle> uncovered = [], next = [];
        foreach (var batch in previous.Batches)
        {
            var instance = batch.Instance;
            TileId id = instance.Tile.Id;
            if (included.Contains(instance))
                continue;
            if (!bounds.TryGetValue(id.Zoom, out var visible))
            {
                visible = GetExtrusionMeshBounds(previous.Assets, id.Zoom);
                bounds.Add(id.Zoom, visible);
            }
            if (!visible.Contains(instance.WorldX, id.Y) ||
                !_vectorTiles.TryGetValue(instance.Tile, out var tile) ||
                previous.Meshes[id].Identity != tile.ExtrusionIdentity)
                continue;

            uncovered.Clear();
            uncovered.Add(batch.Clip);
            if (zoom >= 0 && id.Zoom > zoom)
            {
                int shift = id.Zoom - zoom;
                TileId parent = new(zoom, id.X >> shift, id.Y >> shift);
                if (included.Contains(new(new(instance.Tile.SourceId, parent), instance.WorldX >> shift)))
                    continue;
            }
            else if (id.Zoom < zoom)
            {
                if (!descendants.TryGetValue(id.Zoom, out var byParent))
                {
                    byParent = [];
                    descendants.Add(id.Zoom, byParent);
                    int shift = zoom - id.Zoom;
                    double size = 1d / (1 << shift);
                    foreach (var child in included)
                    {
                        int x = child.WorldX >> shift, y = child.Tile.Id.Y >> shift;
                        if (!byParent.TryGetValue((x, y), out var regions))
                            byParent.Add((x, y), regions = []);
                        double left = child.WorldX * size - x, top = child.Tile.Id.Y * size - y;
                        regions.Add(new(left, top, left + size, top + size));
                    }
                }
                if (byParent.TryGetValue((instance.WorldX, id.Y), out var replacements))
                {
                    foreach (var replacement in replacements)
                    {
                        next.Clear();
                        foreach (var region in uncovered)
                            region.Subtract(replacement, next);
                        (uncovered, next) = (next, uncovered);
                        if (uncovered.Count == 0)
                            break;
                    }
                }
            }
            foreach (var region in uncovered)
            {
                meshes.TryAdd(id, previous.Meshes[id]);
                batches.Add(batch with { Clip = region });
            }
        }
    }

    private bool NeedsExtrusionFrame(LayerRenderSnapshot layer, RasterLayerState state) =>
        GetReusableExtrusionFrame(layer, state) is not { } frame ||
        frame.Key.VectorTileVersion != _vectorTileVersion || frame.Key.SceneVersion != state.SceneVersion ||
        frame.Key.ExtrusionBounds != GetExtrusionMeshBounds(frame.Assets, state.Scene!.TileZoom);

    private bool DrawVectorExtrudedLayer(IntPtr context, LayerRenderSnapshot layer, RasterLayerState state)
    {
        var assets = state.VectorStyleAssets!;
        double zoom = assets.GetStyleZoom(_displayZoom);
        bool eligible = false;
        int layerFailures = 0;
        foreach (var style in assets.ExtrusionLayers)
        {
            var visibility = style.EvaluateVisibility(zoom);
            if (visibility == VectorStyleVisibilityResult.EvaluationFailure)
                layerFailures++;
            else if (visibility == VectorStyleVisibilityResult.Visible)
            {
                if (!style.TryEvaluateLayer(zoom, out var paint))
                    layerFailures++;
                else
                    eligible |= paint.Opacity > 0;
            }
        }
        if (layerFailures != 0)
            MapControlEventSource.Log.VectorExtrusionRenderBatch(0, 0, layerFailures, 0, 0);
        ApplyCompletedVectorGeometryPreparation(layer, state);
        ExtrusionFrame? frame = null;
        _extrusions?.Frames.TryGetValue(layer.RuntimeId, out frame);
        if (eligible && NeedsExtrusionFrame(layer, state))
            DeferVectorGeometryRebuild(layer, state, GetFallbackZoomMask(state));
        if (!eligible || frame is null || frame.Batches.Length == 0 ||
            frame.Key.Generation != state.Generation || !assets.CanReuseExtrusionMembership(frame.Key.Zoom, _displayZoom))
            return DrawVectorPolygonLayer(context, layer) | DrawVectorLineLayer(context, layer);

        bool fading = false;
        _drawingExtrusions = true;
        try
        {
            foreach (var style in assets.ExtrusionLayers)
            {
                if (style.EvaluateVisibility(zoom) != VectorStyleVisibilityResult.Visible ||
                    !style.TryEvaluateLayer(zoom, out var paint) || paint.Opacity == 0)
                    continue;
                _vectorOrderMaximum = style.Order;
                fading |= DrawVectorPolygonLayer(context, layer);
                fading |= DrawVectorLineLayer(context, layer);
                DrawExtrusionStyle(context, layer, frame, style, paint);
                _vectorOrderMinimum = style.Order + 1;
            }
            _vectorOrderMaximum = int.MaxValue;
            fading |= DrawVectorPolygonLayer(context, layer);
            fading |= DrawVectorLineLayer(context, layer);
        }
        finally
        {
            _drawingExtrusions = false;
            _vectorOrderMinimum = int.MinValue;
            _vectorOrderMaximum = int.MaxValue;
        }
        return fading;
    }

    private unsafe void DrawExtrusionStyle(IntPtr context, LayerRenderSnapshot layer,
        ExtrusionFrame frame, VectorExtrusionStyleLayer style, VectorExtrusionLayerPaint paint)
    {
        if (!frame.Batches.Any(batch => batch.Part.Order == style.Order && batch.Part.Buffer.Count != 0 &&
            (batch.Part.TextureId == 0 || _iconTextures.ContainsKey(batch.Part.TextureId))))
            return;
        if (frame.Assets.ExtrusionLight is not { } light ||
            !light.TryEvaluate(frame.Assets.GetStyleZoom(_displayZoom), _displayHeading, out var direction, out var tint))
            throw new InvalidDataException("Extrusion lighting could not be evaluated.");
        var resources = _extrusions!.Resources ??= new(DevicePointer);
        resources.EnsureSurface(DevicePointer, SurfaceSize.PixelWidth, SurfaceSize.PixelHeight, RenderSampleCount);
        double worldSize = MapCamera.TileSize * Math.Pow(2, _displayZoom);
        double centerX = MapCamera.LongitudeToWorldX(_displayLongitude) * worldSize;
        double centerY = MapCamera.LatitudeToWorldY(_displayLatitude) * worldSize;
        double heading = _displayHeading * Math.PI / 180, pitch = _displayPitch * Math.PI / 180;
        double tx = paint.TranslateX, ty = paint.TranslateY;
        int triangles = 0, draws = 0;
        var (sinHeading, cosHeading) = Math.SinCos(heading);
        var (sinPitch, cosPitch) = Math.SinCos(pitch);
        Vector4 orientation = new((float)cosHeading, (float)sinHeading, (float)cosPitch, (float)sinPitch);
        if (paint.ViewportTranslation)
        {
            tx = paint.TranslateX * cosHeading - paint.TranslateY * sinHeading;
            ty = paint.TranslateX * sinHeading + paint.TranslateY * cosHeading;
        }
        try
        {
            SetPixelShader(context, resources.PixelShader, IntPtr.Zero, _patternSamplerPointer, resources.Constants);
            SetDepthRenderTarget(context, resources.Target, resources.DepthView);
            Clear(context, resources.Target, TransparentLineCompositeColor);
            ClearDepth(context, resources.DepthView);
            SetDepthState(context, resources.DepthState);
            SetBlendState(context, resources.BlendState);
            SetInputLayout(context, resources.Layout);
            SetVertexShader(context, resources.VertexShader, resources.Constants);
            foreach (var (instance, batch, clip) in frame.Batches)
            {
                if (batch.Order != style.Order || batch.Buffer.Count == 0)
                    continue;
                IntPtr view = IntPtr.Zero;
                if (batch.TextureId != 0)
                {
                    if (!_iconTextures.TryGetValue(batch.TextureId, out var texture))
                        continue;
                    texture.MarkUsed();
                    view = texture.ViewPointer;
                }
                double size = worldSize / (1 << instance.Tile.Id.Zoom);
                ExtrusionConstants constants = new(
                    new((float)(instance.WorldX * size - centerX + tx),
                        (float)(instance.Tile.Id.Y * size - centerY + ty), (float)size, 0),
                    new((float)(2 / _viewportWidth), (float)(-2 / _viewportHeight),
                        (float)MapCamera.GetPerspectiveDistance(_viewportHeight), 0),
                    orientation,
                    direction, tint, new(batch.TextureId != 0 ? 1 : 0, paint.VerticalGradient ? 1 : 0, 0, 0),
                    new((float)clip.Left, (float)clip.Top, (float)clip.Right, (float)clip.Bottom),
                    new((float)(size / layer.TileSize),
                        batch.PatternWidth > 0 ? (float)(instance.WorldX * size % batch.PatternWidth / batch.PatternWidth) : 0,
                        batch.PatternHeight > 0 ? (float)(instance.Tile.Id.Y * size % batch.PatternHeight / batch.PatternHeight) : 0, 0));
                UpdateSubresource(context, resources.Constants, &constants);
                SetVertexBuffers(context, batch.Buffer.Pointer, batch.Buffer.VertexStride,
                    batch.Buffer.Pointer, batch.Buffer.PaintStride, batch.Buffer.PaintOffset);
                SetPixelShader(context, resources.PixelShader, view, _patternSamplerPointer, resources.Constants);
                DrawVertices(context, (uint)batch.Buffer.Count);
                triangles += batch.Buffer.Count / 3;
                draws++;
            }
        }
        finally
        {
            SetVertexBuffers(context, _vertexBufferPointer, (uint)sizeof(TileVertex), IntPtr.Zero, 0);
            SetDepthState(context, IntPtr.Zero);
            SetRenderTarget(context, RenderTargetPointer);
            SetPixelShader(context, _iconPixelShaderPointer, IntPtr.Zero, _samplerPointer, _constantBufferPointer);
        }
        CompositeDepthSurface(context, resources, (float)(paint.Opacity * layer.Opacity));
        if (MapControlEventSource.Log.IsEnabled(System.Diagnostics.Tracing.EventLevel.Verbose,
            MapControlEventSource.Keywords.VectorTiles | MapControlEventSource.Keywords.Device))
            MapControlEventSource.Log.VectorExtrusionRenderBatch(
                triangles, draws + 1, frame.Failures, ExtrusionMeshBytesForTest, resources.ByteSize);
    }

    private unsafe void CompositeDepthSurface(IntPtr context, ExtrusionResources resources, float opacity)
    {
        if (resources.MultisampleColor != IntPtr.Zero)
            ResolveColorTarget(context, resources.Color, resources.MultisampleColor);
        TileConstants composite = CreateQuadConstants(0, 0, _viewportWidth, _viewportHeight,
            opacity) with { TextureTransform = new(1, 1, 0, 0) };
        UpdateSubresource(context, _constantBufferPointer, &composite);
        SetBlendState(context, _premultipliedBlendStatePointer);
        SetInputLayout(context, _inputLayoutPointer);
        SetIndexBuffer(context, _indexBufferPointer);
        SetVertexShader(context, _vertexShaderPointer, _constantBufferPointer);
        SetPixelShader(context, _iconPixelShaderPointer, resources.View, _samplerPointer, _constantBufferPointer);
        DrawIndexed(context);
        SetPixelShader(context, _iconPixelShaderPointer, IntPtr.Zero, _samplerPointer, _constantBufferPointer);
    }

    private void TrimExtrusions()
    {
        if (_extrusions is null)
            return;
        foreach (var id in _extrusions.Frames.Keys.ToArray())
        {
            if (!_rasterLayers.TryGetValue(id, out var state) ||
                state.VectorStyleAssets?.HasExtrusions != true ||
                _extrusions.Frames[id].Key.Generation != state.Generation ||
                !_layerRenderPlan.Any(layer => layer.RuntimeId == id && layer.IsVisible && layer.Opacity > 0 &&
                    _displayZoom >= layer.MinZoom && _displayZoom < layer.MaxZoom) ||
                !state.VectorStyleAssets.ExtrusionLayers.Any(style =>
                    style.EvaluateVisibility(state.VectorStyleAssets.GetStyleZoom(_displayZoom)) == VectorStyleVisibilityResult.Visible &&
                    style.TryEvaluateLayer(state.VectorStyleAssets.GetStyleZoom(_displayZoom), out var paint) && paint.Opacity > 0))
            {
                _extrusions.Frames[id].Dispose();
                _extrusions.Frames.Remove(id);
            }
        }
        if (_extrusions.Frames.Count == 0)
            ReleaseExtrusions();
    }

    private void ReleaseExtrusions()
    {
        _extrusions?.Dispose();
        _extrusions = null;
    }
}
