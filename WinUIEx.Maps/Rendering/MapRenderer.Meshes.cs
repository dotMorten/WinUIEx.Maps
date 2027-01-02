using System.Numerics;
using System.Runtime.InteropServices;
using Windows.Win32.Graphics.Direct3D11;
using Windows.Win32.Graphics.Dxgi.Common;
using static WinUIEx.Maps.Rendering.DirectXInterop;

namespace WinUIEx.Maps.Rendering;

internal sealed partial class MapRenderer
{
    private readonly Dictionary<long, MeshFrame> _meshFrames = [];
    private ExtrusionResources? _meshResources;
    internal event Action<long, string>? MeshAttributionChanged;

    private sealed record MeshFrame(Dictionary<MeshSurface, MeshBuffers> Parts, double Ground, string Credits,
        MeshSurface[] DrawOrder, HashSet<int>? DepthResets);

    private sealed unsafe class MeshBuffers : IDisposable
    {
        internal IntPtr Vertices, Indices;
        internal readonly TileTexture Texture;

        internal MeshBuffers(IntPtr device, MeshSurface surface)
        {
            try
            {
                Vertices = Upload(device, surface.Vertices, D3D11_BIND_FLAG.D3D11_BIND_VERTEX_BUFFER);
                Indices = Upload(device, surface.Indices, D3D11_BIND_FLAG.D3D11_BIND_INDEX_BUFFER);
                Texture = CreateTileTexture(device, surface.Pixels, surface.PixelWidth, surface.PixelHeight,
                    "Failed to create a mesh texture.");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private static IntPtr Upload<T>(IntPtr device, T[] values, D3D11_BIND_FLAG bind) where T : unmanaged
        {
            D3D11_BUFFER_DESC description = new()
            {
                ByteWidth = checked((uint)(values.Length * sizeof(T))),
                Usage = D3D11_USAGE.D3D11_USAGE_IMMUTABLE,
                BindFlags = bind,
            };
            fixed (T* pointer = values)
            {
                D3D11_SUBRESOURCE_DATA data = new() { pSysMem = pointer };
                return CreateBuffer(device, &description, &data, "Failed to upload mesh geometry.");
            }
        }

        public void Dispose()
        {
            ReleasePointer(ref Vertices);
            ReleasePointer(ref Indices);
            Texture?.Dispose();
        }
    }

    internal async Task PublishMeshesAsync(long id, MapScene scene, Ogc3DMesh[] meshes, double ground,
        CancellationToken token, int[]? passes = null)
    {
        string credits = Ogc3DMesh.Credits(meshes);
        await _pendingRasterUploadCapacity.WaitAsync(token);
        IntPtr device = IntPtr.Zero;
        Dictionary<MeshSurface, MeshBuffers> added = [];
        try
        {
            int epoch;
            MeshFrame? previous;
            lock (RenderLock)
            {
                if (DevicePointer == IntPtr.Zero || !SplatCamera.CanPublishMesh(_scene, scene))
                    return;
                epoch = _deviceEpoch;
                device = DevicePointer;
                Marshal.AddRef(device);
                previous = _meshFrames.GetValueOrDefault(id);
            }

            // Build immutable resources on the worker. Only borrow old buffers at commit.
            var drawOrder = meshes.SelectMany(m => m.Surfaces).ToArray();
            HashSet<int>? depthResets = null;
            if (passes != null)
            {
                depthResets = [];
                int index = 0;
                for (int i = 1; i < meshes.Length; i++)
                {
                    index += meshes[i - 1].Surfaces.Length;
                    if (passes[i] != passes[i - 1])
                        depthResets.Add(index);
                }
            }
            HashSet<MeshSurface> wanted = new(drawOrder, ReferenceEqualityComparer.Instance);
            foreach (var surface in wanted)
            {
                token.ThrowIfCancellationRequested();
                if (previous?.Parts.ContainsKey(surface) != true)
                    added.Add(surface, new(device, surface));
            }
            lock (RenderLock)
            {
                if (token.IsCancellationRequested || epoch != _deviceEpoch || !SplatCamera.CanPublishMesh(_scene, scene) ||
                    !ReferenceEquals(previous, _meshFrames.GetValueOrDefault(id)) ||
                    !_layerRenderPlan.Any(l => l.RuntimeId == id && l.IsVisible && l.Opacity > 0))
                    return;
                Dictionary<MeshSurface, MeshBuffers> parts = new(added, ReferenceEqualityComparer.Instance);
                if (previous != null)
                    foreach (var (surface, buffers) in previous.Parts)
                        if (wanted.Contains(surface))
                            parts.Add(surface, buffers);
                        else
                            buffers.Dispose();
                _meshFrames[id] = new(parts, ground, credits, drawOrder, depthResets);
                if (!SplatCamera.SameView(_scene, scene))
                    Diagnostics.MapControlEventSource.Log.Ogc3DMeshPanCommit(meshes.Length, added.Count);
                added.Clear();
                _splatFrames.Remove(id);
                UpdatePickFrames();
                if (credits != previous?.Credits)
                    MeshAttributionChanged?.Invoke(id, credits);
            }
            RequestRender();
        }
        finally
        {
            foreach (var buffers in added.Values)
                buffers.Dispose();
            ReleasePointer(ref device);
            _pendingRasterUploadCapacity.Release();
        }
    }

    private void RemoveMeshes(long id, bool notifyAttribution = true)
    {
        if (!_meshFrames.Remove(id, out var frame))
            return;
        UpdatePickFrames();
        foreach (var buffers in frame.Parts.Values)
            buffers.Dispose();
        if (_meshFrames.Count == 0)
        {
            _meshResources?.Dispose();
            _meshResources = null;
        }
        if (notifyAttribution && frame.Credits.Length > 0)
            MeshAttributionChanged?.Invoke(id, string.Empty);
    }

    private unsafe void DrawMeshes(IntPtr context, MeshFrame frame, MapScene scene, float opacity)
    {
        if (frame.Parts.Count == 0)
            return;
        var resources = _meshResources ??= new(DevicePointer, texturedMesh: true);
        resources.EnsureSurface(DevicePointer, SurfaceSize.PixelWidth, SurfaceSize.PixelHeight, RenderSampleCount);
        double world = MapCamera.TileSize * Math.Pow(2, scene.Zoom);
        double x = MapCamera.LongitudeToWorldX(scene.Longitude), y = MapCamera.LatitudeToWorldY(scene.Latitude);
        var (sh, ch) = Math.SinCos(scene.Heading * Math.PI / 180);
        var (sp, cp) = Math.SinCos(scene.Pitch * Math.PI / 180);
        Vector4 rotation = new((float)ch, (float)sh, (float)cp, (float)sp);
        MapCamera.GetMapPlaneViewportBounds(_viewportWidth, _viewportHeight, scene.Heading, scene.Pitch,
            out double left, out _, out double right, out _);
        // At world scale the coarse globe's radial skirts are not terrain.
        // Fade relief back in as the camera approaches regional detail.
        Vector4 viewport = new((float)(2 / _viewportWidth), (float)(-2 / _viewportHeight),
            (float)MapCamera.GetPerspectiveDistance(_viewportHeight), (float)NavigationAnchor.Relief(scene.Zoom));
        try
        {
            SetDepthRenderTarget(context, resources.Target, resources.DepthView);
            Clear(context, resources.Target, TransparentLineCompositeColor);
            ClearDepth(context, resources.DepthView);
            SetDepthState(context, resources.DepthState);
            SetBlendState(context, resources.BlendState);
            SetInputLayout(context, resources.Layout);
            SetVertexShader(context, resources.VertexShader, resources.Constants);
            for (int i = 0; i < frame.DrawOrder.Length; i++)
            {
                // Preserve fallback color only where finer geometry leaves gaps.
                if (frame.DepthResets?.Contains(i) == true)
                    ClearDepth(context, resources.DepthView);
                var part = frame.DrawOrder[i];
                var buffers = frame.Parts[part];
                double dx = part.X - x;
                SetVertexBuffers(context, buffers.Vertices, (uint)sizeof(MeshVertex), IntPtr.Zero, 0);
                SetIndexBuffer(context, buffers.Indices, DXGI_FORMAT.DXGI_FORMAT_R32_UINT);
                SetPixelShader(context, resources.PixelShader, buffers.Texture.ViewPointer, _samplerPointer, resources.Constants);
                // Local X offsets are in [-0.5, 0.5]. Cover every intersecting
                // world copy instead of wrapping each tile independently.
                int first = (int)Math.Ceiling(left / world - dx - .5);
                int last = (int)Math.Floor(right / world - dx + .5);
                for (int wrap = first; wrap <= last; wrap++)
                {
                    Vector4 origin = new((float)((dx + wrap) * world), (float)((part.Y - y) * world),
                        (float)world, (float)((part.Height - frame.Ground) * world / part.MetersPerWorld));
                    ExtrusionConstants constants = new(origin, viewport, rotation, default, default, default, default, default);
                    UpdateSubresource(context, resources.Constants, &constants);
                    DrawIndexed(context, (uint)part.Indices.Length);
                }
            }
        }
        finally
        {
            SetVertexBuffers(context, _vertexBufferPointer, (uint)sizeof(TileVertex), IntPtr.Zero, 0);
            SetDepthState(context, IntPtr.Zero);
            SetRenderTarget(context, RenderTargetPointer);
            SetPixelShader(context, _pixelShaderPointer, IntPtr.Zero, _samplerPointer, _constantBufferPointer);
        }
        CompositeDepthSurface(context, resources, opacity);
        SetPixelShader(context, _pixelShaderPointer, IntPtr.Zero, _samplerPointer, _constantBufferPointer);
        SetBlendState(context, _blendStatePointer);
    }
}
