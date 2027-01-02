using System.Buffers;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using WinUIEx.Maps.Rendering.Diagnostics;
using Windows.Win32.Graphics.Direct3D11;
using static WinUIEx.Maps.Rendering.DirectXInterop;

namespace WinUIEx.Maps.Rendering;

/// <summary>
/// Implements ordered polygon/polyline rendering and merges vector draws with icon draws at
/// their exact map-element collection positions.
/// </summary>
internal sealed partial class MapRenderer
{
    private const int GeometryVertexCapacity = 65_535;
    private static readonly ArrayPool<MapScreenPoint> MapScreenPointPool =
        ArrayPool<MapScreenPoint>.Create(
            maxArrayLength: GeometryVertexCapacity,
            maxArraysPerBucket: 2);
    private const double VectorGeometryCachePadding = 384;
    private const double VectorGeometryCachePanLimit = 320;
    private const double VectorBackgroundCachePadding = 640;
    private static readonly int GeometryStreamBytes = GeometryVertexCapacity * Marshal.SizeOf<GeometryVertex>();
    // Both position-only and covered triangles occupy a multiple of 12 bytes.
    private DynamicGeometryStreamCursor _geometryStreamCursor = new(GeometryStreamBytes, alignment: 12);
    private DynamicGeometryStreamCursor _patternStreamCursor =
        new(GeometryVertexCapacity * Marshal.SizeOf<TileVertex>(), alignment: 3 * Marshal.SizeOf<TileVertex>());

    private unsafe uint WriteGeometryVertices(
        IntPtr context,
        IntPtr resource,
        ref DynamicGeometryStreamCursor cursor,
        void* vertices,
        int byteCount,
        int capacity)
    {
        DynamicGeometryStreamRange range = cursor.Reserve(byteCount);
        long start = _traceGeometryUploads ? Stopwatch.GetTimestamp() : 0;
        try
        {
            WriteDynamicVertexBuffer(
                context,
                resource,
                vertices,
                (nuint)byteCount,
                (nuint)capacity,
                (nuint)range.StartVertex,
                range.Discard);
        }
        catch
        {
            // A failed wrap may leave the previous allocation live. Never append to it.
            cursor.Reset();
            throw;
        }
        if (_traceGeometryUploads)
        {
            _geometryUploadTicks += Stopwatch.GetTimestamp() - start;
            _geometryUploadCount++;
            _geometryDiscardCount += range.Discard ? 1 : 0;
            _geometryUploadBytes += (long)byteCount;
        }
        return (uint)range.StartVertex;
    }

    private unsafe void DrawMapElements(
        IntPtr context,
        int layerIndex,
        double layerOpacity)
    {
        GetVisibleMapElements(
            out ReadOnlySpan<MapIconSnapshot> icons,
            out MapGeometrySnapshot[] geometries);
        int iconIndex = FindFirstLayerIcon(icons, layerIndex);
        int geometryIndex = FindFirstLayerGeometry(geometries, layerIndex);
        IconDrawResult iconResult = default;
        MapGeometryCamera camera = new(
            _displayLongitude,
            _displayLatitude,
            _displayZoom,
            _displayHeading,
            _viewportWidth,
            _viewportHeight,
            _displayPitch);

        while (IsLayerIcon(icons, iconIndex, layerIndex) ||
            IsLayerGeometry(geometries, geometryIndex, layerIndex))
        {
            int iconOrder = IsLayerIcon(icons, iconIndex, layerIndex)
                ? icons[iconIndex].OrderIndex
                : int.MaxValue;
            int geometryOrder = IsLayerGeometry(geometries, geometryIndex, layerIndex)
                ? geometries[geometryIndex].OrderIndex
                : int.MaxValue;
            if (iconOrder < geometryOrder)
            {
                int runStart = iconIndex;
                do
                {
                    iconIndex++;
                }
                while (IsLayerIcon(icons, iconIndex, layerIndex) &&
                    icons[iconIndex].OrderIndex < geometryOrder);
                iconResult += DrawMapIconRun(
                    context,
                    icons,
                    runStart,
                    iconIndex - runStart,
                    layerOpacity);
            }
            else
            {
                DrawMapGeometry(
                    context,
                    geometries[geometryIndex],
                    camera,
                    layerOpacity);
                geometryIndex++;
            }
        }

        MapControlEventSource.Log.IconRenderBatch(
            iconResult.CandidateCount,
            iconResult.DrawableCount,
            iconResult.TextureBatchCount,
            iconResult.DrawCallCount);
    }

    private unsafe void DrawMapGeometry(
        IntPtr context,
        MapGeometrySnapshot snapshot,
        MapGeometryCamera camera,
        double layerOpacity)
    {
        if (snapshot.IsPolygon && snapshot.FillColor.A != 0)
        {
            DrawGeometryTriangles(
                context,
                MapGeometryOperations.BuildFillTriangles(snapshot.Geometry, camera),
                snapshot.FillColor.ToVector(layerOpacity));
        }
        if (snapshot.StrokeColor.A == 0 || snapshot.StrokeThickness <= 0)
        {
            return;
        }

        DrawGeometryTriangles(
            context,
            MapGeometryOperations.BuildStrokeTriangles(
                snapshot.Geometry,
                snapshot.IsPolygon,
                snapshot.StrokeThickness,
                snapshot.StrokeDashed,
                camera),
            snapshot.StrokeColor.ToVector(layerOpacity));
    }

    private unsafe void DrawGeometryTriangles(
        IntPtr context,
        ReadOnlySpan<MapScreenPoint> points,
        Vector4 color,
        bool premultiplied = false,
        double offsetX = 0,
        double offsetY = 0)
    {
        if (points.Length < 3 || color.W <= 0)
        {
            return;
        }

        PrepareGeometryDraw(
            context,
            color,
            premultiplied,
            offsetX,
            offsetY);
        GeometryVertex[] vertices = ArrayPool<GeometryVertex>.Shared.Rent(
            Math.Min(points.Length, GeometryVertexCapacity));
        try
        {
            StreamGeometryTriangles(context, points, vertices);
        }
        finally
        {
            ArrayPool<GeometryVertex>.Shared.Return(vertices);
        }
    }

    private unsafe void PrepareGeometryDraw(
        IntPtr context,
        Vector4 color,
        bool premultiplied,
        double offsetX,
        double offsetY) =>
        PrepareGeometryDraw(
            context,
            color,
            premultiplied,
            MapViewportProjectiveTransform.CreateTranslation(offsetX, offsetY));

    private unsafe void PrepareGeometryDraw(
        IntPtr context,
        Vector4 color,
        bool premultiplied,
        MapViewportProjectiveTransform projectiveTransform)
    {
        GeometryConstants constants = new(
            new Vector4(
                (float)(2 / Viewport.Width),
                (float)(-2 / Viewport.Height),
                (float)(Viewport.Width / 2),
                (float)(Viewport.Height / 2)),
            color,
            projectiveTransform.X,
            projectiveTransform.Y);
        UpdateSubresource(context, _constantBufferPointer, &constants);
        SetBlendState(
            context,
            premultiplied
                ? _premultipliedBlendStatePointer
                : _blendStatePointer);
        SetInputLayout(context, _geometryInputLayoutPointer);
        SetVertexShader(context, _geometryVertexShaderPointer, _constantBufferPointer);
        SetPixelShader(context, _geometryPixelShaderPointer, _constantBufferPointer);
    }

    private unsafe void StreamGeometryTriangles(
        IntPtr context,
        ReadOnlySpan<MapScreenPoint> points,
        GeometryVertex[] vertices)
    {
        int startIndex = 0;
        while (startIndex < points.Length)
        {
            int count = Math.Min(
                GeometryVertexCapacity,
                points.Length - startIndex);
            count -= count % 3;
            if (count == 0)
            {
                break;
            }
            for (int index = 0; index < count; index++)
            {
                vertices[index] = new GeometryVertex(points[startIndex + index]);
            }

            fixed (GeometryVertex* vertexPointer = vertices)
            {
                StreamGeometryChunk(context, vertexPointer, count, sizeof(GeometryVertex));
            }
            startIndex += count;
        }
    }

    private unsafe void StreamGeometryChunk(IntPtr context, void* vertices, int count, int stride)
    {
        uint offset = WriteGeometryVertices(context, _geometryVertexBufferPointer,
            ref _geometryStreamCursor, vertices, count * stride, GeometryStreamBytes);
        BindGeometryChunk(context, _geometryVertexBufferPointer, stride, offset);
        DrawVertices(context, (uint)count);
    }

    private unsafe void BindGeometryChunk(IntPtr context, IntPtr buffer, int stride, uint offset)
    {
        // The shared quad starts with (0, 0). Repeat that zero for solid triangles
        // instead of storing a pair of zero half-floats on every vertex.
        if (stride == sizeof(Vector2))
            SetVertexBuffers(context, buffer, (uint)stride, _vertexBufferPointer, 0, 0, offset);
        else
            SetVertexBuffers(context, buffer, (uint)stride, buffer, (uint)stride, offset + 8, offset);
    }

    private unsafe void DrawGeometryBuffer(
        IntPtr context,
        NativeGeometryBuffer buffer,
        Vector4 color,
        bool premultiplied = false,
        double offsetX = 0,
        double offsetY = 0)
    {
        if (buffer.Count < 3 || color.W <= 0)
        {
            return;
        }

        PrepareGeometryDraw(
            context,
            color,
            premultiplied,
            offsetX,
            offsetY);
        try
        {
            foreach (GeometryBufferChunk chunk in buffer.Chunks)
            {
                int count = chunk.Count - chunk.Count % 3;
                if (count == 0)
                    continue;
                StreamGeometryChunk(context, chunk.Pointer, count, chunk.Stride);
            }
        }
        finally
        {
            GC.KeepAlive(buffer);
        }
    }

    private unsafe void DrawGpuGeometryBuffer(
        IntPtr context,
        GpuGeometryBuffer buffer,
        Vector4 color,
        bool premultiplied = false,
        double offsetX = 0,
        double offsetY = 0) =>
        DrawGpuGeometryBuffer(
            context,
            buffer,
            color,
            premultiplied,
            MapViewportProjectiveTransform.CreateTranslation(offsetX, offsetY));

    private unsafe void DrawGpuGeometryBuffer(
        IntPtr context,
        GpuGeometryBuffer buffer,
        Vector4 color,
        bool premultiplied,
        MapViewportProjectiveTransform projectiveTransform)
    {
        if (buffer.VertexCount < 3 || color.W <= 0)
        {
            return;
        }

        PrepareGeometryDraw(
            context,
            color,
            premultiplied,
            projectiveTransform);
        foreach (GpuGeometryChunk chunk in buffer.Chunks)
        {
            BindGeometryChunk(context, chunk.BufferPointer, chunk.Stride, 0);
            DrawVertices(context, (uint)chunk.VertexCount);
        }
    }

    private static unsafe GpuGeometryBuffer CreateGpuGeometryBuffer(
        IntPtr devicePointer,
        NativeGeometryBuffer source,
        CancellationToken cancellationToken = default)
    {
        List<GpuGeometryChunk> chunks = [];
        try
        {
            foreach (GeometryBufferChunk sourceChunk in source.Chunks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                D3D11_BUFFER_DESC description = new()
                {
                    ByteWidth = checked((uint)(sourceChunk.Count * sourceChunk.Stride)),
                    Usage = D3D11_USAGE.D3D11_USAGE_IMMUTABLE,
                    BindFlags = D3D11_BIND_FLAG.D3D11_BIND_VERTEX_BUFFER,
                };
                D3D11_SUBRESOURCE_DATA data = new() { pSysMem = sourceChunk.Pointer };
                IntPtr bufferPointer = CreateBuffer(
                    devicePointer,
                    &description,
                    &data,
                    "Failed to create a cached vector geometry buffer.");
                chunks.Add(new GpuGeometryChunk(bufferPointer, sourceChunk.Count, sourceChunk.Stride));
            }
            return new GpuGeometryBuffer(chunks);
        }
        catch
        {
            foreach (GpuGeometryChunk chunk in chunks)
            {
                chunk.Dispose();
            }
            throw;
        }
        finally
        {
            GC.KeepAlive(source);
        }
    }

    private static bool TryGetVectorPanOffset(
        double cachedLongitude,
        double cachedLatitude,
        double currentLongitude,
        double currentLatitude,
        double zoom,
        double heading,
        double viewportWidth,
        double viewportHeight,
        out double offsetX,
        out double offsetY)
    {
        if (!MapCamera.TryProjectLocation(
                cachedLongitude,
                cachedLatitude,
                currentLongitude,
                currentLatitude,
                zoom,
                viewportWidth,
                viewportHeight,
                heading,
                0,
                out MapViewportPoint point))
        {
            offsetX = 0;
            offsetY = 0;
            return false;
        }
        offsetX = point.X - (viewportWidth / 2);
        offsetY = point.Y - (viewportHeight / 2);
        return true;
    }

    private bool TryRotateVectorFrame(
        RasterLayerState state, long runtimeId, IReadOnlySet<VectorTileInstanceKey> includedTiles,
        double cachedHeading, double offsetX, double offsetY, out MapViewportProjectiveTransform transform)
    {
        transform = default;
        if (_displayPitch != 0 || state.FallbackTileZooms.Count != 0 ||
            !CanEnumerateRasterScene(_displayZoom, state.Scene!.TileZoom))
            return false;

        // Map the viewport back into the original frame, including the rotated pan offset.
        MapCamera.RotateViewportOffset(1, 0, _displayHeading - cachedHeading, out double c, out double s);
        double halfWidth = _viewportWidth / 2, halfHeight = _viewportHeight / 2;
        if (Math.Abs(c * offsetX + s * offsetY) + Math.Abs(c) * halfWidth + Math.Abs(s) * halfHeight >
                halfWidth + VectorGeometryCachePanLimit ||
            Math.Abs(c * offsetY - s * offsetX) + Math.Abs(s) * halfWidth + Math.Abs(c) * halfHeight >
                halfHeight + VectorGeometryCachePanLimit)
            return false;

        var tiles = CreateCurrentRasterScene(state.Scene.TileZoom).VisibleTiles;
        for (int i = 0; i < tiles.Count; i++)
        {
            var visible = tiles[i];
            RasterTileKey key = new(runtimeId, visible.Id);
            if (_vectorTiles.ContainsKey(key) && !includedTiles.Contains(new(key, visible.WorldX)))
                return false;
        }

        transform = new(new((float)c, (float)-s, (float)offsetX, 0),
            new((float)s, (float)c, (float)offsetY, 0));
        return true;
    }

    private static bool TryGetVectorPanTransform(
        double cachedLongitude,
        double cachedLatitude,
        double currentLongitude,
        double currentLatitude,
        double zoom,
        double heading,
        double pitch,
        double viewportWidth,
        double viewportHeight,
        out MapViewportProjectiveTransform transform,
        out double offsetX,
        out double offsetY)
    {
        if (!TryGetVectorPanOffset(
                cachedLongitude,
                cachedLatitude,
                currentLongitude,
                currentLatitude,
                zoom,
                heading,
                viewportWidth,
                viewportHeight,
                out offsetX,
                out offsetY))
        {
            transform = default;
            return false;
        }

        transform = MapViewportProjectiveTransform.CreatePan(
            offsetX,
            offsetY,
            pitch,
            viewportHeight);
        return transform.IsFinite;
    }

    private void OnVectorTilesChanged(bool disposeGeometryCaches = false, long? sourceId = null)
    {
        _vectorTileVersion++;
        ClearVectorSymbolFrameCaches();
        if (disposeGeometryCaches)
        {
            DisposeVectorGeometryCaches(sourceId);
        }
        else
        {
            PrunePendingGeometry(_vectorLineFrameCache?.Pending);
            PrunePendingGeometry(_vectorPolygonFrameCache?.Pending);
        }
    }

    private void DisposeVectorGeometryCaches(long? sourceId = null)
    {
        CancelVectorGeometryPreparation();
        ClearVectorSymbolFrameCaches();
        if (sourceId is null || _vectorLineFrameCache?.RuntimeId == sourceId)
        {
            _vectorLineFrameCache?.Dispose();
            _vectorLineFrameCache = null;
        }
        if (sourceId is null || _vectorPolygonFrameCache?.RuntimeId == sourceId)
        {
            _vectorPolygonFrameCache?.Dispose();
            _vectorPolygonFrameCache = null;
        }
    }

    private static int FindFirstLayerIcon(ReadOnlySpan<MapIconSnapshot> icons, int layerIndex)
    {
        int index = 0;
        while (index < icons.Length && icons[index].LayerIndex < layerIndex)
        {
            index++;
        }
        return index;
    }

    private static int FindFirstLayerGeometry(
        MapGeometrySnapshot[] geometries,
        int layerIndex)
    {
        int index = 0;
        while (index < geometries.Length && geometries[index].LayerIndex < layerIndex)
        {
            index++;
        }
        return index;
    }

    private static bool IsLayerIcon(
        ReadOnlySpan<MapIconSnapshot> icons,
        int index,
        int layerIndex) =>
        (uint)index < (uint)icons.Length && icons[index].LayerIndex == layerIndex;

    private static bool IsLayerGeometry(
        MapGeometrySnapshot[] geometries,
        int index,
        int layerIndex) =>
        (uint)index < (uint)geometries.Length &&
        geometries[index].LayerIndex == layerIndex;

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct GeometryVertex(Vector2 Position, Half Distance, Half HasCoverage)
    {
        // Tessellation stays in double precision. Only finished vertices enter the D3D stream.
        internal GeometryVertex(MapScreenPoint point)
            : this(new((float)point.X, (float)point.Y), (Half)point.Coverage.X, (Half)point.Coverage.Y)
        {
        }
    }

    internal sealed class NativeGeometryBuffer : IDisposable
    {
        private const int InitialVertexCapacity = 1023;
        private readonly List<GeometryBufferChunk> _chunks = [];
        private bool _disposed;

        internal static long AllocatedBytes;
        internal static long ReleasedBytes;

        internal IReadOnlyList<GeometryBufferChunk> Chunks => _chunks;

        internal int Count { get; private set; }

        internal long ByteSize => _chunks.Sum(chunk => chunk.ByteSize);
        internal long UploadBytes => _chunks.Sum(chunk => (long)chunk.Count * chunk.Stride);

        ~NativeGeometryBuffer() => Dispose();

        internal void Add(MapScreenPoint point)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            GeometryBufferChunk chunk = EnsureWritableChunk(1);
            chunk.Append(point);
            Count++;
            GC.KeepAlive(this);
        }

        internal MapScreenPoint[] ToArray()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            MapScreenPoint[] result = new MapScreenPoint[Count];
            int offset = 0;
            foreach (GeometryBufferChunk chunk in _chunks)
            {
                chunk.CopyTo(result.AsSpan(offset, chunk.Count));
                offset += chunk.Count;
            }
            GC.KeepAlive(this);
            return result;
        }

        public void Dispose()
        {
            foreach (GeometryBufferChunk chunk in _chunks)
            {
                chunk.Dispose();
            }
            _chunks.Clear();
            Count = 0;
            _disposed = true;
            GC.SuppressFinalize(this);
        }

        private GeometryBufferChunk EnsureWritableChunk(int requestedCount)
        {
            if (_chunks.Count == 0)
            {
                GeometryBufferChunk initial = CreateChunk(
                    Math.Min(
                        GeometryVertexCapacity,
                        Math.Max(InitialVertexCapacity, requestedCount)));
                return initial;
            }

            GeometryBufferChunk current = _chunks[^1];
            if (current.Capacity - current.Count >= requestedCount)
            {
                return current;
            }
            if (current.Capacity < GeometryVertexCapacity &&
                current.Count + requestedCount <= GeometryVertexCapacity)
            {
                int capacity = current.Capacity;
                while (capacity < current.Count + requestedCount)
                {
                    capacity = Math.Min(
                        GeometryVertexCapacity,
                        capacity * 2);
                }
                current.Grow(capacity);
                return current;
            }
            if (current.Count < current.Capacity)
            {
                return current;
            }

            GeometryBufferChunk next = CreateChunk(
                Math.Min(
                    GeometryVertexCapacity,
                    Math.Max(InitialVertexCapacity, requestedCount)));
            return next;
        }

        private GeometryBufferChunk CreateChunk(int minimumCapacity)
        {
            GeometryBufferChunk chunk = new();
            // Attach ownership before allocating, including on allocation failure.
            _chunks.Add(chunk);
            try
            {
                chunk.Grow(minimumCapacity);
            }
            catch
            {
                _chunks.RemoveAt(_chunks.Count - 1);
                chunk.Dispose();
                throw;
            }
            return chunk;
        }
    }

    internal sealed unsafe class GeometryBufferChunk : IDisposable
    {
        private void* _buffer;

        internal void* Pointer => _buffer;
        internal int Stride { get; private set; } = sizeof(Vector2);

        internal int Capacity { get; private set; }

        internal int Count { get; private set; }

        internal long ByteSize => (long)Capacity * Stride;

        internal void Append(MapScreenPoint point)
        {
            if (Stride == sizeof(Vector2))
            {
                if (point.Coverage == Vector2.Zero)
                {
                    Span<Vector2> positions = new(_buffer, Capacity);
                    positions[Count++] = new((float)point.X, (float)point.Y);
                    return;
                }
                // A coverage fringe may follow a solid interior in the same chunk.
                Resize(Capacity, sizeof(GeometryVertex));
                for (int i = Count - 1; i >= 0; i--)
                    ((GeometryVertex*)_buffer)[i] = new(((Vector2*)_buffer)[i], default, default);
            }
            Span<GeometryVertex> vertices = new(_buffer, Capacity);
            vertices[Count++] = new GeometryVertex(point);
        }

        internal Vector2 Position(int index) => Stride == sizeof(Vector2)
            ? ((Vector2*)_buffer)[index]
            : ((GeometryVertex*)_buffer)[index].Position;

        internal void CopyTo(Span<MapScreenPoint> points)
        {
            for (int i = 0; i < Count; i++)
            {
                var vertex = Stride == sizeof(Vector2)
                    ? new GeometryVertex(((Vector2*)_buffer)[i], default, default)
                    : ((GeometryVertex*)_buffer)[i];
                points[i] = new MapScreenPoint(vertex.Position.X, vertex.Position.Y)
                {
                    Coverage = new((float)vertex.Distance, (float)vertex.HasCoverage),
                };
            }
        }

        internal void Grow(int capacity) => Resize(capacity, Stride);

        private void Resize(int capacity, int stride)
        {
            long bytes = checked((long)capacity * stride);
            void* allocation = NativeMemory.Realloc(_buffer, checked((nuint)bytes));
            if (allocation is null)
                throw new OutOfMemoryException($"Could not allocate {bytes} bytes for the map geometry buffer.");
            Interlocked.Add(ref NativeGeometryBuffer.AllocatedBytes, bytes);
            Interlocked.Add(ref NativeGeometryBuffer.ReleasedBytes, ByteSize);
            _buffer = allocation;
            Stride = stride;
            Capacity = capacity;
        }

        public void Dispose()
        {
            NativeMemory.Free(_buffer);
            _buffer = null;
            Interlocked.Add(ref NativeGeometryBuffer.ReleasedBytes, ByteSize);
            Capacity = 0;
            Count = 0;
        }
    }

    private sealed class GpuGeometryBuffer(
        List<GpuGeometryChunk> chunks) : IDisposable
    {
        internal IReadOnlyList<GpuGeometryChunk> Chunks { get; } = chunks;

        internal int VertexCount { get; } =
            chunks.Sum(chunk => chunk.VertexCount);

        internal long ByteSize { get; } =
            chunks.Sum(chunk => chunk.ByteSize);

        public void Dispose()
        {
            foreach (GpuGeometryChunk chunk in Chunks)
            {
                chunk.Dispose();
            }
        }
    }

    private sealed class GpuGeometryChunk(
        IntPtr bufferPointer,
        int vertexCount,
        int stride) : IDisposable
    {
        internal IntPtr BufferPointer { get; private set; } = bufferPointer;

        internal int VertexCount { get; } = vertexCount;

        internal int Stride { get; } = stride;
        internal long ByteSize { get; } = (long)vertexCount * stride;

        public void Dispose()
        {
            IntPtr pointer = BufferPointer;
            ReleasePointer(ref pointer);
            BufferPointer = IntPtr.Zero;
        }
    }

    private readonly record struct VectorTileInstanceKey(
        RasterTileKey Tile,
        int WorldX);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct GeometryConstants(
        Vector4 Transform,
        Vector4 Color,
        Vector4 ProjectiveX,
        Vector4 ProjectiveY);

}
