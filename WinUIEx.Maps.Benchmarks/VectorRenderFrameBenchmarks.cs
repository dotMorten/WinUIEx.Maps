using BenchmarkDotNet.Attributes;
using WinUIEx.Maps.Rendering;

namespace WinUIEx.Maps.Benchmarks;

[MemoryDiagnoser]
[RankColumn]
[BenchmarkCategory("GPU", "Rendering", "VectorTiles")]
public class VectorRenderFrameBenchmarks
{
    [Params(1024, 1920)]
    public int Width { get; set; }
    private int Height => Width == 1920 ? 1080 : 768;
    private const long SourceId = 2;
    private MapRenderer _renderer = null!;
    private double _longitude;
    private double _latitude;
    private int _zoom;
    private bool _cameraToggle;
    private bool _zoomToggle;
    private double _fractionalZoomLow;
    private double _fractionalZoomHigh;

    [Params(
        VectorTileFixture.NewYorkZ10,
        VectorTileFixture.NewYorkZ14,
        VectorTileFixture.TokyoZ16)]
    public VectorTileFixture Fixture { get; set; }

    [Params(0, 60)]
    public double Pitch { get; set; }

    [Params(1, 4)]
    public int Samples { get; set; }

    [GlobalSetup]
    public void Setup() => Setup(VectorTileBenchmarkFixture.Load(Fixture));

    internal void Setup(VectorTileBenchmarkFixture fixture)
    {
        _zoom = fixture.Id.Zoom;
        _cameraToggle = false;
        _zoomToggle = false;
        _fractionalZoomLow = _zoom + 0.25;
        _fractionalZoomHigh = _fractionalZoomLow + 1.0 / 64;
        double scale = Math.Pow(2, fixture.Id.Zoom);
        _longitude =
            MapCamera.WorldXToLongitude((fixture.Id.X + 0.5) / scale);
        _latitude =
            MapCamera.WorldYToLatitude((fixture.Id.Y + 0.5) / scale);
        MapScene scene = MapCamera.CreateScene(
            _longitude,
            _latitude,
            fixture.Id.Zoom,
            fixture.Id.Zoom,
            Width,
            Height,
            0,
            Pitch);

        _renderer = new MapRenderer();
        _renderer.InitializeOffscreenForBenchmark(Width, Height, Samples);
        if (_renderer.RenderSampleCount != Samples)
        {
            _renderer.Dispose();
            throw new NotSupportedException("The requested multisample target is not supported.");
        }
        _renderer.SetCameraTargetImmediately(
            _longitude,
            _latitude,
            fixture.Id.Zoom,
            Width,
            Height,
            targetHeading: 0,
            targetPitch: Pitch);
        _renderer.ActivateRasterTileSet(
            SourceId,
            generation: 1,
            sceneVersion: 1,
            scene,
            static _ => true,
            RasterSourceKind.Custom,
            LayerRenderKind.VectorPoints,
            clearExistingTiles: false);
        _renderer.SetLayerRenderPlan(
        [
            new LayerRenderSnapshot(
                LayerRenderKind.VectorPoints,
                LayerIndex: 0,
                RuntimeId: SourceId,
                IsVisible: true,
                Opacity: 1,
                FadeDuration: TimeSpan.Zero,
                MinZoom: 0,
                MaxZoom: 24,
                MinSourceZoom: 0,
                TileSize: 256,
                Style: (int)MapStyle.Road),
        ]);
        foreach (TileId id in scene.RequiredTiles.Distinct())
        {
            _renderer.AddVectorTileForBenchmark(
                new RasterTileKey(SourceId, id),
                fixture.Features,
                fixture.StyleAssets);
        }

        _renderer.RenderOffscreenFrameForBenchmark();
        if (fixture.StyleAssets.HasExtrusions && !SpinWait.SpinUntil(() =>
            {
                _renderer.RenderOffscreenFrameForBenchmark();
                return _renderer.ExtrusionMeshBytesForTest > 0;
            }, TimeSpan.FromSeconds(30)))
            throw new TimeoutException("Building meshes did not become drawable.");
        _renderer.RenderOffscreenFrameForBenchmark();
    }

    [Benchmark]
    public long RenderVectorFrameWithoutPresent() =>
        _renderer.RenderOffscreenFrameForBenchmark();

    [Benchmark]
    public long RenderVectorFrameWithCameraChangeWithoutPresent()
    {
        _cameraToggle = !_cameraToggle;
        _renderer.SetCameraTargetImmediately(
            _longitude + (_cameraToggle ? 0.000001 : -0.000001),
            _latitude,
            _zoom,
            Width,
            Height,
            targetHeading: 0,
            targetPitch: Pitch);
        return _renderer.RenderOffscreenFrameForBenchmark();
    }

    [Benchmark]
    public long RenderVectorFrameWithRotationWithoutPresent()
    {
        _cameraToggle = !_cameraToggle;
        _renderer.SetCameraTargetImmediately(
            _longitude, _latitude, _zoom, Width, Height,
            targetHeading: _cameraToggle ? 2 : 5, targetPitch: Pitch);
        return _renderer.RenderOffscreenFrameForBenchmark();
    }

    [Benchmark]
    [BenchmarkCategory("Zoom")]
    public long RenderVectorFrameWithFractionalZoomWithoutPresent()
    {
        // Alternate within one source level: each frame changes the exact style
        // and geometry cache keys without drifting outside the warmed tile set.
        _zoomToggle = !_zoomToggle;
        _renderer.SetCameraTargetImmediately(
            _longitude,
            _latitude,
            _zoomToggle ? _fractionalZoomLow : _fractionalZoomHigh,
            Width,
            Height,
            targetHeading: 0,
            targetPitch: Pitch);
        return _renderer.RenderOffscreenFrameForBenchmark();
    }

    [GlobalCleanup]
    public void Cleanup() => _renderer.Dispose();
}

[MemoryDiagnoser]
[RankColumn]
[BenchmarkCategory("GPU", "Rendering", "VectorTiles", "Zoom")]
public class SolidPolygonZoomBenchmarks
{
    private readonly VectorRenderFrameBenchmarks _frame = new() { Width = 1024, Samples = 1 };

    [Params(false, true)]
    public bool ForceRebuild { get; set; }

    [GlobalSetup]
    public void Setup() => _frame.Setup(VectorTileBenchmarkFixture.Load(VectorTileFixture.NewYorkZ14,
        solidFillsOnly: true, zoomDependentBackground: ForceRebuild));

    [Benchmark]
    public long RenderFractionalZoom() => _frame.RenderVectorFrameWithFractionalZoomWithoutPresent();

    [GlobalCleanup]
    public void Cleanup() => _frame.Cleanup();
}

[MemoryDiagnoser]
[RankColumn]
[BenchmarkCategory("GPU", "Rendering", "VectorTiles", "Extrusions")]
public class TiltedCityBenchmarks
{
    private readonly VectorRenderFrameBenchmarks _frame = new() { Width = 1024, Pitch = 60, Samples = 1 };

    [GlobalSetup]
    public void Setup() => _frame.Setup(VectorTileBenchmarkFixture.Load(VectorTileFixture.NewYorkZ14,
        buildings: true));

    [Benchmark]
    public long Rotate() => _frame.RenderVectorFrameWithRotationWithoutPresent();

    [Benchmark]
    public long Zoom() => _frame.RenderVectorFrameWithFractionalZoomWithoutPresent();

    [GlobalCleanup]
    public void Cleanup() => _frame.Cleanup();
}
