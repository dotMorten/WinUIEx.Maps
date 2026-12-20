using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WinUIEx.Maps.Rendering.Diagnostics;
using System.Diagnostics;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Windows.Win32.Graphics.Direct3D;
using Windows.Win32.Graphics.Direct3D11;
using Windows.Win32.Graphics.Dxgi;
using Windows.Win32.Graphics.Dxgi.Common;
using static WinUIEx.Maps.Rendering.DirectXInterop;

namespace WinUIEx.Maps.Rendering;

internal enum PresentationSurfaceMode
{
    Opaque,
    PremultipliedAlpha,
}

/// <summary>
/// Owns the WinUI swap-chain attachment, D3D11 device lifecycle, synchronization, and
/// dedicated frame-rendering thread shared by concrete map renderers.
/// </summary>
/// <remarks>
/// <para>
/// Panel attachment, loaded/unloaded notifications, resize handling, and swap-chain
/// association originate on the UI thread. Resizes publish the latest panel dimensions
/// for the render thread to apply before drawing. Once initialized, <see cref="RequestRender"/>
/// wakes a background MTA render thread, which serializes clear, derived rendering, and
/// present operations.
/// </para>
/// <para>
/// <see cref="RenderLock"/> is the ownership boundary for device state. Device creation,
/// size-dependent resource replacement, renderer-specific resource creation/release, frame
/// drawing, and native pointer capture all occur while that lock prevents resize, device
/// teardown, and drawing from racing. Derived classes may publish CPU-only state through
/// their own locks, but must consume GPU state inside this lock.
/// </para>
/// <para>
/// Unloading stops and joins the render thread while retaining the swap chain and device
/// resources for a fast reload. Final root detachment or disposal additionally releases
/// derived and base COM resources in dependency order. Failures are reduced to fixed
/// operation text, exception type, and HRESULT before ETW emission; this lifecycle layer
/// never emits request URLs, credentials, attribution, or rendered pixels.
/// </para>
/// </remarks>
internal abstract class DirectXRenderer : IDisposable
{
    private static readonly float[] DefaultClearColor = [0.94f, 0.94f, 0.94f, 1];
    private static long _nextRendererId;
    private readonly long _rendererId = Interlocked.Increment(ref _nextRendererId);
    private long _frameId;
    private readonly object _renderLock = new();
    private readonly AutoResetEvent _renderRequested = new(false);
    private readonly ManualResetEvent _shutdownRequested = new(false);
    private readonly ManualResetEvent _renderThreadStopped = new(true);
    private readonly object _frameCaptureSync = new();
    private readonly ConcurrentQueue<FrameCaptureRequest> _frameCaptureRequests = [];
    private SwapChainPanel? _panel;
    private IntPtr _swapChainPointer;
    private IntPtr _devicePointer;
    private IntPtr _contextPointer;
    private IntPtr _renderTargetPointer;
    private IntPtr _offscreenTargetPointer;
    private IntPtr _offscreenMultisampleTargetPointer;
    private IntPtr _presentationMultisampleTargetPointer;
    private IntPtr _gpuCompletionQueryPointer;
    private long _swapChainMemoryPressure;
    private long _offscreenFrameCount;
    private Thread? _renderThread;
    private bool _initialized;
    private bool _initializing;
    private bool _threadRunning;
    private bool _disposed;
    private bool _attachmentReconciliationQueued;
    private readonly object _surfaceSizeSync = new();
    private RenderSurfaceSize? _pendingSurfaceSize;
    private volatile bool _needsRender;
    private PresentationSurfaceMode _presentationSurfaceMode;
    private float[] _clearColor = DefaultClearColor;
    private D3D11_VIEWPORT _viewport;
    private RenderSurfaceSize _surfaceSize = new(1, 1, 1, 1);
    protected object RenderLock => _renderLock;
    protected IntPtr DevicePointer => _devicePointer;
    protected IntPtr ContextPointer => _contextPointer;
    protected IntPtr RenderTargetPointer => _renderTargetPointer;
    protected RenderSurfaceSize SurfaceSize => _surfaceSize;
    // Draw constants stay in DIPs; only the native rasterizer and readback use pixels.
    protected D3D11_VIEWPORT Viewport => new()
    {
        Width = (float)_surfaceSize.LogicalWidth,
        Height = (float)_surfaceSize.LogicalHeight,
        MinDepth = 0,
        MaxDepth = 1,
    };
    protected bool IsInitialized => _initialized;
    protected long DiagnosticRendererId => _rendererId;
    protected long DiagnosticFrameId => _frameId;
    internal bool HasDeviceResources => _initialized;
    internal int RenderSampleCount { get; private set; } = 1;
    internal static bool IsPresentationAntialiasingEnabled =>
        !AppContext.TryGetSwitch("WinUIEx.Maps.DisableMultisampleAntialiasing", out bool disabled) || !disabled;

    internal void SetPresentationSurface(
        PresentationSurfaceMode mode,
        float red,
        float green,
        float blue,
        float alpha)
    {
        float[] clearColor = [red, green, blue, alpha];
        lock (_renderLock)
        {
            bool modeChanged = _presentationSurfaceMode != mode;
            _presentationSurfaceMode = mode;
            _clearColor = clearColor;
            if (!modeChanged || !_initialized || _swapChainPointer == IntPtr.Zero)
            {
                RequestRender();
                return;
            }

            if (_panel is not null)
            {
                SetSwapChain(_panel, IntPtr.Zero);
            }
            UnsetRenderTarget(_contextPointer);
            ReleasePointer(ref _renderTargetPointer);
            ReleasePointer(ref _presentationMultisampleTargetPointer);
            ReleasePointer(ref _swapChainPointer);
            SetSwapChainMemoryPressure(0);
            CreateSwapChain();
            CreateSizeDependentResources(_surfaceSize);
            RequestRender();
        }
    }

    protected void WaitForGpuCompletion()
    {
        if (_contextPointer == IntPtr.Zero ||
            _gpuCompletionQueryPointer == IntPtr.Zero)
        {
            throw new InvalidOperationException(
                "GPU completion tracking is not initialized.");
        }
        WaitForGpu(_contextPointer, _gpuCompletionQueryPointer);
    }

    /// <summary>
    /// Creates renderer resources against an offscreen texture without a swap chain.
    /// </summary>
    internal unsafe void InitializeOffscreenForBenchmark(int width, int height, int sampleCount = 1)
    {
        if (sampleCount is not (1 or 4))
        {
            throw new ArgumentOutOfRangeException(nameof(sampleCount));
        }
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_initialized || _initializing)
        {
            throw new InvalidOperationException(
                "The renderer has already been initialized.");
        }

        _initializing = true;
        try
        {
            CreateDeviceResources();
            lock (_renderLock)
            {
                _surfaceSize = new(width, height, 1, 1);
                D3D11_TEXTURE2D_DESC description = new()
                {
                    Width = checked((uint)width),
                    Height = checked((uint)height),
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
                    SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
                    Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
                    BindFlags = D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET,
                };
                _offscreenTargetPointer = CreateTexture(
                    _devicePointer,
                    &description,
                    null,
                    "Failed to create the offscreen benchmark target.");
                RenderSampleCount = sampleCount == 4 && SupportsFourSampleTarget(_devicePointer) ? 4 : 1;
                if (RenderSampleCount == 4)
                {
                    description.SampleDesc.Count = 4;
                    _offscreenMultisampleTargetPointer = CreateTexture(
                        _devicePointer, &description, null,
                        "Failed to create the offscreen multisample benchmark target.");
                }
                _renderTargetPointer = CreateView(
                    _devicePointer,
                    _offscreenMultisampleTargetPointer != IntPtr.Zero
                        ? _offscreenMultisampleTargetPointer : _offscreenTargetPointer,
                    9,
                    "Failed to create the offscreen benchmark render target.");
                _gpuCompletionQueryPointer = CreateEventQuery(_devicePointer);
                _viewport = new D3D11_VIEWPORT
                {
                    Width = width,
                    Height = height,
                    MinDepth = 0,
                    MaxDepth = 1,
                };
                CreateRendererResources();
                long targetBytes = checked((long)width * height * 4 * (RenderSampleCount == 4 ? 5 : 1));
                SetSwapChainMemoryPressure(targetBytes);
                MapControlEventSource.Log.RenderSurfaceChanged(
                    _rendererId, width, height, 1, 1, width, height, targetBytes, RenderSampleCount);
                _initialized = true;
            }
        }
        catch
        {
            ReleaseDeviceResources(detachSwapChain: false);
            throw;
        }
        finally
        {
            _initializing = false;
        }
    }

    /// <summary>
    /// Renders and completes one offscreen frame without presenting or waiting for vsync.
    /// </summary>
    internal long RenderOffscreenFrameForBenchmark()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_renderLock)
        {
            if (!_initialized ||
                _swapChainPointer != IntPtr.Zero ||
                _contextPointer == IntPtr.Zero ||
                _renderTargetPointer == IntPtr.Zero ||
                _gpuCompletionQueryPointer == IntPtr.Zero ||
                !HasRendererResources())
            {
                throw new InvalidOperationException(
                    "The renderer has not been initialized for offscreen benchmarking.");
            }

            Clear(
                _contextPointer,
                _renderTargetPointer,
                _clearColor);
            SetRenderTarget(_contextPointer, _renderTargetPointer);
            SetViewport(_contextPointer, _viewport);
            _frameId++;
            RenderFrame();
            if (_offscreenMultisampleTargetPointer != IntPtr.Zero)
            {
                UnsetRenderTarget(_contextPointer);
                ResolveColorTarget(_contextPointer, _offscreenTargetPointer, _offscreenMultisampleTargetPointer);
            }
            WaitForGpu(_contextPointer, _gpuCompletionQueryPointer);
            return ++_offscreenFrameCount;
        }
    }

    /// <summary>
    /// Reads the resolved offscreen target for deterministic quality comparisons.
    /// </summary>
    internal unsafe MapRenderFrame CaptureOffscreenFrameForBenchmark()
    {
        lock (_renderLock)
        {
            RenderOffscreenFrameForBenchmark();
            uint width = _surfaceSize.PixelWidth;
            uint height = _surfaceSize.PixelHeight;
            D3D11_TEXTURE2D_DESC description = new()
            {
                Width = width,
                Height = height,
                MipLevels = 1,
                ArraySize = 1,
                Format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
                SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
                Usage = D3D11_USAGE.D3D11_USAGE_STAGING,
                CPUAccessFlags = D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ,
            };
            IntPtr staging = CreateTexture(_devicePointer, &description, null,
                "Failed to create the offscreen readback texture.");
            try
            {
                return new MapRenderFrame(
                    ReadTextureBgra(_contextPointer, _offscreenTargetPointer, staging, (int)width, (int)height),
                    (int)width, (int)height);
            }
            finally
            {
                ReleasePointer(ref staging);
            }
        }
    }

    /// <summary>
    /// Completes with a top-down BGRA copy of the next render frame after derived
    /// asynchronous work reports that it is ready.
    /// </summary>
    internal Task<MapRenderFrame> CaptureFrameAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_frameCaptureSync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var request = new FrameCaptureRequest(cancellationToken);
            _frameCaptureRequests.Enqueue(request);
            RequestRender();
            return request.Task;
        }
    }

    ~DirectXRenderer()
    {
        ReleaseResources(detachSwapChain: false);
    }

    /// <summary>
    /// Attaches the renderer to a swap-chain panel, transfers event ownership from any
    /// previous panel, and starts rendering when the surface is ready.
    /// </summary>
    public void Attach(SwapChainPanel panel)
    {
        if (_panel == panel)
        {
            if (panel.XamlRoot is not null)
            {
                Resume();
            }
            return;
        }

        if (_panel is not null && _swapChainPointer != IntPtr.Zero)
        {
            SetSwapChain(_panel, IntPtr.Zero);
        }
        DetachPanelEvents();
        _panel = panel;
        if (_swapChainPointer != IntPtr.Zero)
        {
            SetSwapChain(panel, _swapChainPointer);
        }
        panel.Loaded += OnPanelLoaded;
        panel.Unloaded += OnPanelUnloaded;
        panel.SizeChanged += OnPanelSizeChanged;
        panel.CompositionScaleChanged += OnPanelCompositionScaleChanged;
        if (panel.XamlRoot is not null)
        {
            Resume();
        }
    }

    /// <summary>
    /// Marks the frame dirty and wakes the dedicated render thread.
    /// </summary>
    public void RequestRender()
    {
        _needsRender = true;
        _renderRequested.Set();
    }

    /// <summary>
    /// Stops background rendering, detaches panel events, releases all native resources, and
    /// disposes synchronization handles owned by the renderer.
    /// </summary>
    public virtual void Dispose()
    {
        lock (_frameCaptureSync)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
        }

        Suspend();
        ReleaseResources();
        DetachPanelEvents();
        FailFrameCaptures(new ObjectDisposedException(GetType().Name));
        _renderRequested.Dispose();
        _shutdownRequested.Dispose();
        _renderThreadStopped.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Creates renderer-specific device resources while the render lock is held.
    /// </summary>
    protected abstract void CreateRendererResources();

    /// <summary>
    /// Determines whether renderer-specific resources are complete enough to draw a frame.
    /// </summary>
    protected abstract bool HasRendererResources();

    /// <summary>
    /// Records renderer-specific draw work on the dedicated render thread while the render
    /// lock is held.
    /// </summary>
    protected abstract void RenderFrame();

    /// <summary>
    /// Gives derived resource publishers a chance to acquire the render lock after a frame
    /// releases it, preventing continuous animation frames from starving bounded uploads.
    /// </summary>
    protected virtual void OnRenderPassCompleted()
    {
    }

    /// <summary>
    /// Determines whether asynchronous renderer work required by a capture has reached the
    /// render thread.
    /// </summary>
    protected virtual bool CanCompleteFrameCaptures() => true;

    /// <summary>
    /// Releases renderer-specific device resources while the render lock is held.
    /// </summary>
    protected abstract void ReleaseRendererResources();

    /// <summary>
    /// Reconciles panel attachment after WinUI lifecycle notifications settle.
    /// </summary>
    private void OnPanelLoaded(object sender, RoutedEventArgs e) =>
        QueueAttachmentReconciliation();

    /// <summary>
    /// Reconciles panel attachment after WinUI lifecycle notifications settle.
    /// </summary>
    private void OnPanelUnloaded(object sender, RoutedEventArgs e) =>
        QueueAttachmentReconciliation();

    private void QueueAttachmentReconciliation()
    {
        if (_attachmentReconciliationQueued || _panel is null)
        {
            return;
        }

        // Loaded and Unloaded can arrive out of order while an element is reparented.
        // https://github.com/microsoft/microsoft-ui-xaml/issues/1900
        _attachmentReconciliationQueued = _panel.DispatcherQueue.TryEnqueue(() =>
        {
            _attachmentReconciliationQueued = false;
            if (IsPanelAttachedToXamlRootVisualTree())
            {
                Resume();
            }
            else
            {
                Suspend();
            }
        });
    }

    private bool IsPanelAttachedToXamlRootVisualTree()
    {
        if (_panel?.XamlRoot?.Content is not DependencyObject rootContent)
        {
            return false;
        }

        DependencyObject? current = _panel;
        while (current is not null)
        {
            if (ReferenceEquals(current, rootContent))
            {
                return true;
            }
            current = VisualTreeHelper.GetParent(current);
        }
        return false;
    }

    /// <summary>
    /// Publishes the resized panel dimensions or starts initialization if
    /// the renderer is not yet ready.
    /// </summary>
    private void OnPanelSizeChanged(object sender, SizeChangedEventArgs e)
        => UpdatePanelSurface();

    private void OnPanelCompositionScaleChanged(SwapChainPanel sender, object args)
        => UpdatePanelSurface();

    private void UpdatePanelSurface()
    {
        if (_disposed || _panel is null)
        {
            return;
        }

        if (!_initialized)
        {
            Resume();
            return;
        }

        // Waiting for a frame during XAML layout can pump messages and reenter layout.
        RenderSurfaceSize size = CaptureSurfaceSize(_panel);
        lock (_surfaceSizeSync)
        {
            _pendingSurfaceSize = size;
        }
        RequestRender();
    }

    private void ApplyPendingSurfaceSize()
    {
        RenderSurfaceSize? pending;
        lock (_surfaceSizeSync)
        {
            pending = _pendingSurfaceSize;
            _pendingSurfaceSize = null;
        }

        if (pending.HasValue || _renderTargetPointer == IntPtr.Zero)
        {
            CreateSizeDependentResources(pending ?? _surfaceSize);
        }
    }

    /// <summary>
    /// Starts rendering and recreates device resources when the attached surface is ready.
    /// </summary>
    internal virtual void Resume() => Start();

    /// <summary>
    /// Stops rendering while retaining device resources for a fast visual-tree reload.
    /// </summary>
    internal virtual void Suspend() => StopRenderThread();

    /// <summary>
    /// Stops rendering and releases device resources after the owning XAML root is unloaded.
    /// </summary>
    protected void ReleaseResources(bool detachSwapChain = true)
    {
        StopRenderThread();
        ReleaseDeviceResources(detachSwapChain);
    }

    /// <summary>
    /// Releases dormant device resources and removes native panel event subscriptions.
    /// A later <see cref="Attach"/> call can reconnect the renderer.
    /// </summary>
    protected void ReleaseResourcesAndDetachPanel()
    {
        ReleaseResources();
        DetachPanelEvents();
    }

    /// <summary>
    /// Starts the render thread and device lifecycle once a nonempty XAML surface is
    /// available.
    /// </summary>
    private void Start()
    {
        if (_disposed || _panel?.XamlRoot is null || _panel.ActualWidth <= 0 || _panel.ActualHeight <= 0)
        {
            return;
        }

        if (_initialized)
        {
            UpdatePanelSurface();
        }
        else
        {
            EnsureInitialized(_panel);
        }
        if (_initialized)
        {
            EnsureRenderThread();
        }
    }

    /// <summary>
    /// Creates the single background MTA thread that services render requests.
    /// </summary>
    private void EnsureRenderThread()
    {
        if (_threadRunning)
        {
            return;
        }

        _shutdownRequested.Reset();
        _renderThreadStopped.Reset();
        _renderThread = new Thread(RenderLoop)
        {
            IsBackground = true,
            Name = $"{GetType().Name} render thread",
        };
        _renderThread.SetApartmentState(ApartmentState.MTA);
        _threadRunning = true;
        _renderThread.Start();
    }

    /// <summary>
    /// Creates device, swap-chain, renderer, and size-dependent resources as one guarded
    /// initialization attempt.
    /// </summary>
    /// <remarks>
    /// Called from the UI thread because swap-chain attachment touches the
    /// <see cref="SwapChainPanel"/>; drawing subsequently occurs on the render thread.
    /// </remarks>
    private void EnsureInitialized(SwapChainPanel panel)
    {
        if (_initialized || _initializing || _disposed)
        {
            return;
        }

        _initializing = true;
        _surfaceSize = CaptureSurfaceSize(panel);
        long startTimestamp = Stopwatch.GetTimestamp();
        bool succeeded = false;
        MapControlEventSource.Log.DeviceResourcesCreateStart(
            GetType().Name,
            (int)GetPixelWidth(),
            (int)GetPixelHeight());
        try
        {
            CreateDeviceResources();
            CreateSwapChain();
            lock (_renderLock)
            {
                // Rasterizer creation depends on the selected target sample count.
                CreateSizeDependentResources(_surfaceSize);
                CreateRendererResources();
            }
            _initialized = true;
            succeeded = true;
            RequestRender();
        }
        catch (Exception exception)
        {
            ReleaseDeviceResources();
            RaiseRendererFailed("The native map renderer could not be initialized.", exception);
        }
        finally
        {
            MapControlEventSource.Log.DeviceResourcesCreateStop(
                GetType().Name,
                Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds,
                succeeded);
            _initializing = false;
        }
    }

    /// <summary>
    /// Creates the hardware D3D11 device and immediate context and captures owned native
    /// pointers for render-thread calls.
    /// </summary>
    private unsafe void CreateDeviceResources()
    {
        lock (_renderLock)
        {
            D3D_FEATURE_LEVEL[] levels =
            [
                D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_11_0,
                D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_10_1,
                D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_10_0,
                D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_9_3,
            ];

            CreateDevice(levels, out _devicePointer, out _contextPointer);
        }
    }

    /// <summary>
    /// Creates a flip-sequential composition swap chain and attaches it to the XAML panel.
    /// </summary>
    private unsafe void CreateSwapChain()
    {
        lock (_renderLock)
        {
            if (_panel is null || _devicePointer == IntPtr.Zero)
            {
                return;
            }

            DXGI_SWAP_CHAIN_DESC1 description = new()
            {
                Width = GetPixelWidth(),
                Height = GetPixelHeight(),
                Format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
                Stereo = false,
                SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
                BufferUsage = DXGI_USAGE.DXGI_USAGE_RENDER_TARGET_OUTPUT,
                BufferCount = 2,
                Scaling = DXGI_SCALING.DXGI_SCALING_STRETCH,
                SwapEffect = DXGI_SWAP_EFFECT.DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL,
                AlphaMode = _presentationSurfaceMode == PresentationSurfaceMode.Opaque
                    ? DXGI_ALPHA_MODE.DXGI_ALPHA_MODE_IGNORE
                    : DXGI_ALPHA_MODE.DXGI_ALPHA_MODE_PREMULTIPLIED,
            };

            _swapChainPointer = CreateSwapChainForComposition(_devicePointer, &description);
            SetSwapChain(_panel, _swapChainPointer);
            SetSwapChainMemoryPressure(
                checked((long)description.Width * description.Height * 4 * description.BufferCount));
        }
    }

    /// <summary>
    /// Resizes swap-chain buffers and rebuilds the render-target view and viewport for the
    /// panel's current pixel dimensions.
    /// </summary>
    private unsafe void CreateSizeDependentResources(RenderSurfaceSize size)
    {
        lock (_renderLock)
        {
            if (_swapChainPointer == IntPtr.Zero || _devicePointer == IntPtr.Zero)
            {
                return;
            }

            if (_renderTargetPointer != IntPtr.Zero && size == _surfaceSize)
            {
                return;
            }
            _surfaceSize = size;

            if (_contextPointer != IntPtr.Zero)
            {
                UnsetRenderTarget(_contextPointer);
            }
            ReleasePointer(ref _renderTargetPointer);
            ReleasePointer(ref _presentationMultisampleTargetPointer);
            uint width = GetPixelWidth();
            uint height = GetPixelHeight();
            ResizeBuffers(
                _swapChainPointer,
                2,
                width,
                height,
                DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM);
            RenderSampleCount = IsPresentationAntialiasingEnabled && SupportsFourSampleTarget(_devicePointer) ? 4 : 1;
            long targetBytes = checked((long)width * height * 4 * (2 + (RenderSampleCount == 4 ? 4 : 0)));
            SetSwapChainMemoryPressure(targetBytes);
            SetSwapChainScale(_swapChainPointer, _surfaceSize.ScaleX, _surfaceSize.ScaleY);

            IntPtr bufferPointer = GetBackBuffer(_swapChainPointer);
            try
            {
                if (RenderSampleCount == 4)
                {
                    D3D11_TEXTURE2D_DESC description = new()
                    {
                        Width = width,
                        Height = height,
                        MipLevels = 1,
                        ArraySize = 1,
                        Format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
                        SampleDesc = new DXGI_SAMPLE_DESC { Count = 4 },
                        Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
                        BindFlags = D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET,
                    };
                    _presentationMultisampleTargetPointer = CreateTexture(
                        _devicePointer, &description, null,
                        "Failed to create the map multisample render target.");
                }
                _renderTargetPointer = CreateView(
                    _devicePointer,
                    _presentationMultisampleTargetPointer != IntPtr.Zero
                        ? _presentationMultisampleTargetPointer : bufferPointer,
                    9,
                    "Failed to create the map render target.");
            }
            finally
            {
                ReleasePointer(ref bufferPointer);
            }

            _viewport = new D3D11_VIEWPORT
            {
                Width = (float)(_surfaceSize.LogicalWidth * _surfaceSize.ScaleX),
                Height = (float)(_surfaceSize.LogicalHeight * _surfaceSize.ScaleY),
                MinDepth = 0,
                MaxDepth = 1,
            };
            MapControlEventSource.Log.RenderSurfaceChanged(
                _rendererId, _surfaceSize.LogicalWidth, _surfaceSize.LogicalHeight,
                _surfaceSize.ScaleX, _surfaceSize.ScaleY, (int)width, (int)height,
                targetBytes, RenderSampleCount);
        }
    }

    private static RenderSurfaceSize CaptureSurfaceSize(SwapChainPanel panel) =>
        new(Math.Max(1, panel.ActualWidth), Math.Max(1, panel.ActualHeight),
            panel.CompositionScaleX, panel.CompositionScaleY);

    /// <summary>
    /// Gets a nonzero integral swap-chain width from the attached panel.
    /// </summary>
    private uint GetPixelWidth() => _surfaceSize.PixelWidth;

    /// <summary>
    /// Gets a nonzero integral swap-chain height from the attached panel.
    /// </summary>
    private uint GetPixelHeight() => _surfaceSize.PixelHeight;

    /// <summary>
    /// Waits on render and shutdown signals and dispatches requested frames on the dedicated
    /// render thread.
    /// </summary>
    private void RenderLoop()
    {
        // Animated frames can keep requesting another pass. Shutdown must win when both are signaled.
        WaitHandle[] handles = [_shutdownRequested, _renderRequested];
        try
        {
            while (WaitHandle.WaitAny(handles) == 1)
            {
                TryRender();
            }
        }
        finally
        {
            _renderThreadStopped.Set();
        }
    }

    /// <summary>
    /// Draws and presents one dirty frame when device and renderer resources are valid.
    /// </summary>
    /// <remarks>
    /// The full clear, draw, and present sequence is serialized by the render lock so UI
    /// resize and teardown cannot mutate resources concurrently.
    /// </remarks>
    private void TryRender()
    {
        if (!_needsRender || !_initialized || _disposed)
        {
            return;
        }

        try
        {
            bool rendered = false;
            bool traceFrame = MapControlEventSource.Log.IsEnabled(
                System.Diagnostics.Tracing.EventLevel.Verbose,
                MapControlEventSource.Keywords.Frames);
            long start = traceFrame ? Stopwatch.GetTimestamp() : 0;
            long acquired = 0;
            long drawn = 0;
            long captured = 0;
            long presented = 0;
            lock (_renderLock)
            {
                if (_contextPointer == IntPtr.Zero ||
                    _swapChainPointer == IntPtr.Zero ||
                    !HasRendererResources())
                {
                    return;
                }

                _needsRender = false;
                acquired = traceFrame ? Stopwatch.GetTimestamp() : 0;
                ApplyPendingSurfaceSize();
                _frameId++;
                Clear(_contextPointer, _renderTargetPointer, _clearColor);
                SetRenderTarget(_contextPointer, _renderTargetPointer);
                SetViewport(_contextPointer, _viewport);
                RenderFrame();
                if (_presentationMultisampleTargetPointer != IntPtr.Zero)
                {
                    UnsetRenderTarget(_contextPointer);
                    IntPtr backBuffer = GetBackBuffer(_swapChainPointer);
                    try
                    {
                        ResolveColorTarget(_contextPointer, backBuffer, _presentationMultisampleTargetPointer);
                    }
                    finally
                    {
                        ReleasePointer(ref backBuffer);
                    }
                }
                drawn = traceFrame ? Stopwatch.GetTimestamp() : 0;
                if (!_frameCaptureRequests.IsEmpty &&
                    CanCompleteFrameCaptures())
                {
                    CompleteFrameCaptures();
                }
                captured = traceFrame ? Stopwatch.GetTimestamp() : 0;
                Present(_swapChainPointer);
                presented = traceFrame ? Stopwatch.GetTimestamp() : 0;
                rendered = true;
            }
            if (rendered)
            {
                OnRenderPassCompleted();
                if (traceFrame)
                {
                    long completed = Stopwatch.GetTimestamp();
                    MapControlEventSource.Log.RenderFrameTiming(
                        _rendererId,
                        _frameId,
                        Stopwatch.GetElapsedTime(start, acquired).TotalMilliseconds,
                        Stopwatch.GetElapsedTime(acquired, drawn).TotalMilliseconds,
                        Stopwatch.GetElapsedTime(drawn, captured).TotalMilliseconds,
                        Stopwatch.GetElapsedTime(captured, presented).TotalMilliseconds,
                        Stopwatch.GetElapsedTime(presented, completed).TotalMilliseconds,
                        Stopwatch.GetElapsedTime(start, completed).TotalMilliseconds);
                }
            }
        }
        catch (Exception exception)
        {
            FailFrameCaptures(exception);
            RaiseRendererFailed("The native map renderer failed while drawing a frame.", exception);
        }
    }

    private unsafe void CompleteFrameCaptures()
    {
        List<FrameCaptureRequest> requests = [];
        lock (_frameCaptureSync)
        {
            // A capture requested after a resize must not receive the previous frame.
            lock (_surfaceSizeSync)
            {
                if (_pendingSurfaceSize.HasValue)
                {
                    return;
                }
            }
            while (_frameCaptureRequests.TryDequeue(out FrameCaptureRequest? request))
            {
                if (request.IsCompleted)
                {
                    request.DisposeCancellationRegistration();
                }
                else
                {
                    requests.Add(request);
                }
            }
        }
        if (requests.Count == 0)
        {
            return;
        }

        int width = checked((int)_surfaceSize.PixelWidth);
        int height = checked((int)_surfaceSize.PixelHeight);
        IntPtr backBuffer = GetBackBuffer(_swapChainPointer);
        IntPtr staging = IntPtr.Zero;
        try
        {
            D3D11_TEXTURE2D_DESC description = new()
            {
                Width = (uint)width,
                Height = (uint)height,
                MipLevels = 1,
                ArraySize = 1,
                Format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
                SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
                Usage = D3D11_USAGE.D3D11_USAGE_STAGING,
                BindFlags = 0,
                CPUAccessFlags = D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ,
                MiscFlags = 0,
            };
            staging = CreateTexture(
                _devicePointer,
                &description,
                null,
                "Failed to create the map-frame readback texture.");
            byte[] pixels = ReadTextureBgra(
                _contextPointer,
                backBuffer,
                staging,
                width,
                height);
            var frame = new MapRenderFrame(pixels, width, height);
            foreach (FrameCaptureRequest request in requests)
            {
                request.TrySetResult(frame);
            }
        }
        catch (Exception exception)
        {
            foreach (FrameCaptureRequest request in requests)
            {
                request.TrySetException(exception);
            }
            throw;
        }
        finally
        {
            ReleasePointer(ref staging);
            ReleasePointer(ref backBuffer);
        }
    }

    private void FailFrameCaptures(Exception exception)
    {
        while (_frameCaptureRequests.TryDequeue(out FrameCaptureRequest? request))
        {
            request.TrySetException(exception);
        }
    }

    /// <summary>
    /// Signals render-thread shutdown and waits for completion unless called by that thread.
    /// </summary>
    private void StopRenderThread()
    {
        if (!_threadRunning)
        {
            return;
        }

        _threadRunning = false;
        _shutdownRequested.Set();
        if (_renderThread is not null && _renderThread != Thread.CurrentThread)
        {
            _renderThreadStopped.WaitOne();
        }
        _renderThread = null;
        FailFrameCaptures(new InvalidOperationException(
            "The map renderer stopped before the requested frame was captured."));
    }

    /// <summary>
    /// Detaches the swap chain and releases renderer and D3D resources in dependency order
    /// under the render lock.
    /// </summary>
    private void ReleaseDeviceResources(bool detachSwapChain = true)
    {
        lock (_renderLock)
        {
            lock (_surfaceSizeSync)
            {
                _pendingSurfaceSize = null;
            }
            if (detachSwapChain && _panel is not null && _swapChainPointer != IntPtr.Zero)
            {
                SetSwapChain(_panel, IntPtr.Zero);
            }

            ReleaseRendererResources();
            ReleasePointer(ref _renderTargetPointer);
            ReleasePointer(ref _gpuCompletionQueryPointer);
            ReleasePointer(ref _offscreenTargetPointer);
            ReleasePointer(ref _offscreenMultisampleTargetPointer);
            ReleasePointer(ref _presentationMultisampleTargetPointer);
            RenderSampleCount = 1;
            ReleasePointer(ref _swapChainPointer);
            ReleasePointer(ref _contextPointer);
            TrimDevice(_devicePointer);
            ReleasePointer(ref _devicePointer);
            SetSwapChainMemoryPressure(0);
            _initialized = false;
        }
    }

    private void SetSwapChainMemoryPressure(long bytes)
    {
        long previous = Interlocked.Exchange(ref _swapChainMemoryPressure, bytes);
        if (previous > 0)
        {
            GC.RemoveMemoryPressure(previous);
        }
        if (bytes > 0)
        {
            GC.AddMemoryPressure(bytes);
        }
    }

    /// <summary>
    /// Removes lifecycle event handlers from the attached panel and clears the association.
    /// </summary>
    private void DetachPanelEvents()
    {
        if (_panel is null)
        {
            return;
        }

        _panel.Loaded -= OnPanelLoaded;
        _panel.Unloaded -= OnPanelUnloaded;
        _panel.SizeChanged -= OnPanelSizeChanged;
        _panel.CompositionScaleChanged -= OnPanelCompositionScaleChanged;
        _panel = null;
        lock (_surfaceSizeSync)
        {
            _pendingSurfaceSize = null;
        }
    }

    /// <summary>
    /// Emits sanitized renderer-failure metadata without logging map content, URLs, or
    /// credentials.
    /// </summary>
    private void RaiseRendererFailed(string message, Exception exception)
    {
        MapControlEventSource.Log.RendererFailure(
            message,
            exception.GetType().FullName ?? exception.GetType().Name,
            exception.HResult);
    }

    private sealed class FrameCaptureRequest
    {
        private readonly TaskCompletionSource<MapRenderFrame> _completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenRegistration _registration;
        private readonly CancellationToken _cancellationToken;

        internal FrameCaptureRequest(CancellationToken cancellationToken)
        {
            _cancellationToken = cancellationToken;
            if (cancellationToken.CanBeCanceled)
            {
                _registration = cancellationToken.Register(
                    static state =>
                        ((FrameCaptureRequest)state!).TrySetCanceled(),
                    this);
            }
        }

        internal Task<MapRenderFrame> Task => _completion.Task;

        internal bool IsCompleted => _completion.Task.IsCompleted;

        internal void TrySetResult(MapRenderFrame frame)
        {
            _completion.TrySetResult(frame);
            _registration.Dispose();
        }

        internal void TrySetException(Exception exception)
        {
            _completion.TrySetException(exception);
            _registration.Dispose();
        }

        internal void DisposeCancellationRegistration() =>
            _registration.Dispose();

        private void TrySetCanceled()
        {
            _completion.TrySetCanceled(_cancellationToken);
        }
    }

}

internal sealed record MapRenderFrame(
    ReadOnlyMemory<byte> Pixels,
    int Width,
    int Height);
