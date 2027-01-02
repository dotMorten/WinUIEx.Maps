using System.Numerics;
using System.Runtime.InteropServices;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Direct3D11;
using Windows.Win32.Graphics.Dxgi.Common;
using static WinUIEx.Maps.Rendering.DirectXInterop;

namespace WinUIEx.Maps.Rendering;

/// <summary>Covariance in viewport X, Y and relative depth, plus straight RGBA.</summary>
[StructLayout(LayoutKind.Sequential)]
internal readonly record struct SplatInstance(Vector2 Center, Vector4 Screen, Vector4 Color, Vector4 Depth);

internal sealed partial class MapRenderer
{
    private SplatResources? _splatResources;

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct SplatConstants(Matrix4x4 Reprojection, Vector4 ClipScale);

    private unsafe void DrawSplats(IntPtr context, SplatFrame frame, float opacity, Matrix4x4 reprojection)
    {
        if (frame.Count == 0 || opacity <= 0 || _viewportWidth <= 0 || _viewportHeight <= 0)
            return;

        SplatResources resources = _splatResources ??= new(DevicePointer);
        resources.EnsureSurface(DevicePointer, SurfaceSize.PixelWidth, SurfaceSize.PixelHeight);
        resources.EnsureBuffer(DevicePointer, frame.Count);
        // SplatConstants occupies the same five registers as the shared TileConstants buffer.
        float maxRadius = (float)(0.2 * Math.Min(_viewportWidth, _viewportHeight));
        SplatConstants constants = new(reprojection,
            new((float)(2 / _viewportWidth), (float)(-2 / _viewportHeight), maxRadius * maxRadius, 0));
        UpdateSubresource(context, _constantBufferPointer, &constants);
        try
        {
            SetBlendState(context, _premultipliedBlendStatePointer);
            SetIndexBuffer(context, _indexBufferPointer);
            try
            {
                SetRenderTarget(context, resources.Target);
                Clear(context, resources.Target, TransparentLineCompositeColor);
                SetInputLayout(context, resources.Layout);
                SetVertexBuffers(context, _vertexBufferPointer, (uint)sizeof(TileVertex),
                    resources.Buffer, (uint)sizeof(SplatInstance));
                SetVertexShader(context, resources.VertexShader, _constantBufferPointer);
                SetPixelShader(context, resources.PixelShader, IntPtr.Zero, _samplerPointer, _constantBufferPointer);
                resources.DrawInstances(context, frame);
            }
            finally
            {
                SetRenderTarget(context, RenderTargetPointer);
                SetInputLayout(context, _inputLayoutPointer);
                SetVertexBuffers(context, _vertexBufferPointer, (uint)sizeof(TileVertex), IntPtr.Zero, 0);
                SetVertexShader(context, _vertexShaderPointer, _constantBufferPointer);
            }

            TileConstants composite = CreateQuadConstants(0, 0, Viewport.Width, Viewport.Height, opacity) with
            {
                Opacity = new(opacity, frame.LinearColor ? 1 : 0, frame.Contrast, 0),
            };
            UpdateSubresource(context, _constantBufferPointer, &composite);
            SetPixelShader(context, resources.CompositeShader, resources.View, _samplerPointer, _constantBufferPointer);
            DrawIndexed(context);
        }
        finally
        {
            SetPixelShader(context, _pixelShaderPointer, IntPtr.Zero, _samplerPointer, _constantBufferPointer);
            SetBlendState(context, _blendStatePointer);
        }
    }

    private void ReleaseSplatResources()
    {
        _splatResources?.Dispose();
        _splatResources = null;
    }

    private sealed unsafe class SplatResources : IDisposable
    {
        private const int MaxBufferInstances = SplatCamera.MaxPoints;
        private long _uploadedFrameId;
        private int _capacity;
        private uint _width, _height;
        internal IntPtr VertexShader, PixelShader, CompositeShader, Layout, Buffer, Target, View;

        internal SplatResources(IntPtr device)
        {
            IntPtr vertex = IntPtr.Zero, pixel = IntPtr.Zero, composite = IntPtr.Zero;
            try
            {
                vertex = CompileShader(MapSplatShaders.Vertex, "main", "vs_4_0");
                pixel = CompileShader(MapSplatShaders.Pixel, "main", "ps_4_0");
                composite = CompileShader(MapSplatShaders.Composite, "main", "ps_4_0");
                VertexShader = CreateShader(device, (void*)GetBlobBufferPointer(vertex), GetBlobBufferSize(vertex),
                    12, "Failed to create the splat vertex shader.");
                PixelShader = CreateShader(device, (void*)GetBlobBufferPointer(pixel), GetBlobBufferSize(pixel),
                    15, "Failed to create the splat pixel shader.");
                CompositeShader = CreateShader(device, (void*)GetBlobBufferPointer(composite), GetBlobBufferSize(composite),
                    15, "Failed to create the splat composite shader.");
                fixed (byte* position = "POSITION\0"u8, texCoord = "TEXCOORD\0"u8, color = "COLOR\0"u8)
                {
                    D3D11_INPUT_ELEMENT_DESC* elements = stackalloc D3D11_INPUT_ELEMENT_DESC[5];
                    elements[0] = new() { SemanticName = (PCSTR)position, Format = DXGI_FORMAT.DXGI_FORMAT_R32G32_FLOAT };
                    elements[1] = new()
                    {
                        SemanticName = (PCSTR)texCoord, Format = DXGI_FORMAT.DXGI_FORMAT_R32G32_FLOAT,
                        InputSlot = 1, InputSlotClass = D3D11_INPUT_CLASSIFICATION.D3D11_INPUT_PER_INSTANCE_DATA,
                        InstanceDataStepRate = 1,
                    };
                    elements[2] = elements[1];
                    elements[2].SemanticIndex = 1;
                    elements[2].Format = DXGI_FORMAT.DXGI_FORMAT_R32G32B32A32_FLOAT;
                    elements[2].AlignedByteOffset = 8;
                    elements[3] = elements[1];
                    elements[3].SemanticName = (PCSTR)color;
                    elements[3].Format = DXGI_FORMAT.DXGI_FORMAT_R32G32B32A32_FLOAT;
                    elements[3].AlignedByteOffset = 24;
                    elements[4] = elements[1];
                    elements[4].SemanticIndex = 2;
                    elements[4].Format = DXGI_FORMAT.DXGI_FORMAT_R32G32B32A32_FLOAT;
                    elements[4].AlignedByteOffset = 40;
                    Layout = CreateInputLayout(device, elements, 5, (void*)GetBlobBufferPointer(vertex), GetBlobBufferSize(vertex));
                }
            }
            catch
            {
                Dispose();
                throw;
            }
            finally
            {
                ReleasePointer(ref composite);
                ReleasePointer(ref pixel);
                ReleasePointer(ref vertex);
            }
        }

        internal void EnsureBuffer(IntPtr device, int count)
        {
            count = Math.Min(count, MaxBufferInstances);
            if (count <= _capacity)
                return;
            ReleaseBuffer();
            int capacity = Math.Min(MaxBufferInstances, (int)BitOperations.RoundUpToPowerOf2((uint)count));
            D3D11_BUFFER_DESC description = new()
            {
                ByteWidth = (uint)(capacity * sizeof(SplatInstance)),
                Usage = D3D11_USAGE.D3D11_USAGE_DYNAMIC,
                BindFlags = D3D11_BIND_FLAG.D3D11_BIND_VERTEX_BUFFER,
                CPUAccessFlags = D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_WRITE,
            };
            Buffer = CreateBuffer(device, &description, "Failed to create the splat instance buffer.");
            _capacity = capacity;
            GC.AddMemoryPressure(description.ByteWidth);
        }

        internal void DrawInstances(IntPtr context, SplatFrame frame)
        {
            if (_uploadedFrameId == frame.Id)
            {
                DrawIndexedInstanced(context, (uint)frame.Count);
                return;
            }
            _uploadedFrameId = 0;
            for (int offset = 0; offset < frame.Count;)
            {
                int count = Math.Min(_capacity, frame.Count - offset);
                fixed (SplatInstance* data = &frame.Instances[offset])
                    WriteDiscardBuffer(context, Buffer, data, (nuint)(count * sizeof(SplatInstance)));
                DrawIndexedInstanced(context, (uint)count);
                offset += count;
            }
            if (frame.Count <= _capacity)
                _uploadedFrameId = frame.Id;
        }

        internal void EnsureSurface(IntPtr device, uint width, uint height)
        {
            if (Target != IntPtr.Zero && width == _width && height == _height)
                return;
            ReleaseSurface();
            D3D11_TEXTURE2D_DESC description = new()
            {
                Width = width, Height = height, MipLevels = 1, ArraySize = 1,
                Format = DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_FLOAT,
                SampleDesc = new() { Count = 1 }, Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
                BindFlags = D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET | D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE,
            };
            IntPtr texture = CreateTexture(device, &description, null, "Failed to create the splat color surface.");
            try
            {
                View = CreateView(device, texture, 7, "Failed to create the splat shader view.");
                Target = CreateView(device, texture, 9, "Failed to create the splat render target.");
                _width = width;
                _height = height;
                GC.AddMemoryPressure((long)width * height * 8);
            }
            catch
            {
                ReleaseSurface();
                throw;
            }
            finally
            {
                ReleasePointer(ref texture);
            }
        }

        private void ReleaseBuffer()
        {
            ReleasePointer(ref Buffer);
            _uploadedFrameId = 0;
            if (_capacity != 0)
                GC.RemoveMemoryPressure(_capacity * sizeof(SplatInstance));
            _capacity = 0;
        }

        private void ReleaseSurface()
        {
            ReleasePointer(ref Target);
            ReleasePointer(ref View);
            if (_width != 0)
                GC.RemoveMemoryPressure((long)_width * _height * 8);
            _width = _height = 0;
        }

        public void Dispose()
        {
            ReleaseSurface();
            ReleaseBuffer();
            ReleasePointer(ref Layout);
            ReleasePointer(ref CompositeShader);
            ReleasePointer(ref PixelShader);
            ReleasePointer(ref VertexShader);
        }
    }
}
