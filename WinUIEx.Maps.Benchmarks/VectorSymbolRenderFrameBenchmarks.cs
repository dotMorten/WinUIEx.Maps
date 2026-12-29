using BenchmarkDotNet.Attributes;
using WinUIEx.Maps.Rendering;

namespace WinUIEx.Maps.Benchmarks;

[MemoryDiagnoser]
[RankColumn]
[BenchmarkCategory("GPU", "Rendering", "Symbols", "VectorTiles")]
public class VectorSymbolRenderFrameBenchmarks
{
    private const int Width = 1024;
    private const int Height = 768;
    private const int TileZoom = 14;
    private const long SourceId = 3;
    private MapRenderer _renderer = null!;
    private long _preparedFrameBuildCount;
    private double _longitude;
    private double _latitude;
    private bool _cameraToggle;

    [Params(64, 256)]
    public int SymbolsPerTile { get; set; }

    [Params(0, 60)]
    public double Pitch { get; set; }

    [Params(false, true)]
    public bool LineLabels { get; set; }

    [GlobalSetup]
    public void Setup() => SetupLayers(1, false);

    internal void SetupLayers(int count, bool standalone)
    {
        VectorSymbolBenchmarkFixture fixture =
            VectorSymbolBenchmarkFixture.Create(SymbolsPerTile, LineLabels, standalone);
        TileId centerTile = new(TileZoom, 4823, 6160);
        double scale = Math.Pow(2, centerTile.Zoom);
        _longitude =
            MapCamera.WorldXToLongitude((centerTile.X + 0.5) / scale);
        _latitude =
            MapCamera.WorldYToLatitude((centerTile.Y + 0.5) / scale);
        MapScene scene = MapCamera.CreateScene(
            _longitude,
            _latitude,
            centerTile.Zoom,
            centerTile.Zoom,
            Width,
            Height,
            0,
            Pitch);

        _renderer = new MapRenderer();
        _renderer.InitializeOffscreenForBenchmark(Width, Height);
        _renderer.SetCameraTargetImmediately(
            _longitude,
            _latitude,
            centerTile.Zoom,
            Width,
            Height,
            targetHeading: 0,
            targetPitch: Pitch);
        LayerRenderSnapshot[] plan = new LayerRenderSnapshot[count];
        for (int index = 0; index < count; index++)
        {
            _renderer.ActivateRasterTileSet(
                SourceId + index, 1, 1, scene, static _ => true,
                RasterSourceKind.Custom, LayerRenderKind.VectorPoints, clearExistingTiles: false);
            plan[index] = new LayerRenderSnapshot(
                LayerRenderKind.VectorPoints,
                LayerIndex: index,
                RuntimeId: SourceId + index,
                IsVisible: true,
                Opacity: 1,
                FadeDuration: TimeSpan.Zero,
                MinZoom: 0,
                MaxZoom: 24,
                MinSourceZoom: 0,
                TileSize: 256,
                Style: (int)MapStyle.Road);
        }
        _renderer.SetLayerRenderPlan(plan);
        _renderer.AddVectorTexturesForBenchmark(fixture.Textures);
        foreach (var layer in plan)
        {
            foreach (TileId id in scene.RequiredTiles.Distinct())
            {
                _renderer.AddVectorTileForBenchmark(
                    new RasterTileKey(layer.RuntimeId, id),
                    fixture.Features,
                    fixture.StyleAssets);
            }
        }

        _renderer.RenderOffscreenFrameForBenchmark();
        _renderer.RenderOffscreenFrameForBenchmark();
        _preparedFrameBuildCount =
            _renderer.VectorSymbolFrameBuildCountForBenchmark;
    }

    [Benchmark]
    public long RenderGlyphsAndSpritesWithoutPresent()
    {
        long frame = _renderer.RenderOffscreenFrameForBenchmark();
        if (_renderer.VectorSymbolFrameBuildCountForBenchmark !=
            _preparedFrameBuildCount)
        {
            throw new InvalidOperationException(
                "The steady-state symbol frame was unexpectedly rebuilt.");
        }
        return frame;
    }

    [Benchmark]
    public long RenderGlyphsAndSpritesWithCameraChange() => Pan(false);

    internal long Pan(bool forceRebuild)
    {
        if (forceRebuild)
            _renderer.ClearSymbolFramesForBenchmark();
        _cameraToggle = !_cameraToggle;
        _renderer.SetCameraTargetImmediately(
            _longitude + (_cameraToggle ? 0.000001 : -0.000001),
            _latitude,
            TileZoom,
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
[BenchmarkCategory("GPU", "Rendering", "Symbols", "VectorTiles")]
public class StandaloneLabelBenchmarks
{
    private readonly VectorSymbolRenderFrameBenchmarks _frame = new() { SymbolsPerTile = 256 };

    [Params(1, 2)]
    public int Layers { get; set; }

    [GlobalSetup]
    public void Setup() => _frame.SetupLayers(Layers, true);

    [Benchmark]
    public long Cached() => _frame.RenderGlyphsAndSpritesWithoutPresent();

    [Benchmark]
    public long Pan() => _frame.Pan(false);

    [Benchmark]
    public long Rebuild() => _frame.Pan(true);

    [GlobalCleanup]
    public void Cleanup() => _frame.Cleanup();
}

[MemoryDiagnoser]
[RankColumn]
[BenchmarkCategory("GPU", "Rendering", "Symbols", "VectorTiles")]
public class PointSymbolPanBenchmarks
{
    private readonly VectorSymbolRenderFrameBenchmarks _frame = new() { SymbolsPerTile = 256 };

    [Params(false, true)]
    public bool ForceRebuild { get; set; }

    [GlobalSetup]
    public void Setup() => _frame.Setup();

    [Benchmark]
    public long RenderPan() => _frame.Pan(ForceRebuild);

    [GlobalCleanup]
    public void Cleanup() => _frame.Cleanup();
}
