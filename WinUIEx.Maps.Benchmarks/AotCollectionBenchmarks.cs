using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using WinUIEx.Maps.Rendering;

namespace WinUIEx.Maps.Benchmarks;

// The unsupported expressions are intentional pre-fix baselines, never passed to WinRT.
#pragma warning disable CsWinRT1032

[MemoryDiagnoser]
[RankColumn]
[CategoriesColumn]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
public class AotCollectionBenchmarks
{
    private long _sourceId = -1;
    private long _incidentId = -2;
    private TileId _tile = new(12, 654, 1582);
    private MapGeometryContour _contour = new([]);

    [Benchmark(Baseline = true)]
    [BenchmarkCategory("SingleSource")]
    public object OriginalSingleSource() => (IEnumerable<long>)[_sourceId];

    [Benchmark]
    [BenchmarkCategory("SingleSource")]
    public object ArraySingleSource() => new[] { _sourceId };

    [Benchmark(Baseline = true)]
    [BenchmarkCategory("TwoSources")]
    public object OriginalTwoSources() => (IEnumerable<long>)[_sourceId, _incidentId];

    [Benchmark]
    [BenchmarkCategory("TwoSources")]
    public object ArrayTwoSources() => new[] { _sourceId, _incidentId };

    [Benchmark(Baseline = true)]
    [BenchmarkCategory("SingleReference")]
    public object OriginalSingleReference() => (IReadOnlyList<MapGeometryContour>)[_contour];

    [Benchmark]
    [BenchmarkCategory("SingleReference")]
    public object ArraySingleReference() => new[] { _contour };

    [Benchmark(Baseline = true)]
    [BenchmarkCategory("SingleTile")]
    public object OriginalSingleTile() => (IEnumerable<TileId>)[_tile];

    [Benchmark]
    [BenchmarkCategory("SingleTile")]
    public object ArraySingleTile() => new[] { _tile };
}

[MemoryDiagnoser]
[RankColumn]
[BenchmarkCategory("CPU", "Tiles")]
public class AotTileLookupBenchmarks
{
    private const long SourceId = 1;
    private MapRenderer _renderer = null!;
    private TileId _tile;

    [GlobalSetup]
    public void Setup()
    {
        _renderer = new MapRenderer();
        MapScene scene = MapCamera.CreateScene(0, 0, 3, 3, 640, 480, 0, 0);
        _tile = scene.RequiredTiles[0];
        _renderer.ActivateRasterTileSet(SourceId, 1, 1, scene, static _ => true,
            RasterSourceKind.Custom, LayerRenderKind.RasterTiles, false);
        if (OriginalLookup() != 1 || ArrayLookup() != 1)
            throw new InvalidOperationException("Both lookup inputs must identify one missing tile.");
    }

    [Benchmark(Baseline = true)]
    public int OriginalLookup() =>
        _renderer.GetMissingRasterTiles(SourceId, 1, [_tile]).MissingTiles.Count;

    [Benchmark]
    public int ArrayLookup() =>
        _renderer.GetMissingRasterTiles(SourceId, 1, new[] { _tile }).MissingTiles.Count;

    [GlobalCleanup]
    public void Cleanup() => _renderer.Dispose();
}

[MemoryDiagnoser]
[RankColumn]
[BenchmarkCategory("CPU", "VectorTiles")]
public class AotStyleIssueMaterializationBenchmarks
{
    private Dictionary<(VectorStyleCompatibilityIssueKind Kind, string Construct), int>
        _counts = null!;

    [Params(0, 8, 32)]
    public int IssueCount { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _counts = new();
        for (int index = 0; index < IssueCount; index++)
            _counts.Add((VectorStyleCompatibilityIssueKind.UnsupportedPaintProperty,
                $"property-{index:D2}"), index + 1);
        if (!OriginalIssues().SequenceEqual(ArrayIssues()))
            throw new InvalidOperationException("Issue ordering and values must match.");
    }

    [Benchmark(Baseline = true)]
    public object OriginalMaterialization() => OriginalIssues();

    [Benchmark]
    public object ArrayMaterialization() => ArrayIssues();

    private IReadOnlyList<VectorStyleCompatibilityIssue> OriginalIssues() =>
    [
        .. _counts
            .OrderBy(pair => pair.Key.Kind)
            .ThenBy(pair => pair.Key.Construct, StringComparer.Ordinal)
            .Select(pair => new VectorStyleCompatibilityIssue(
                pair.Key.Kind, pair.Key.Construct, pair.Value)),
    ];

    private IReadOnlyList<VectorStyleCompatibilityIssue> ArrayIssues() =>
        _counts
            .OrderBy(pair => pair.Key.Kind)
            .ThenBy(pair => pair.Key.Construct, StringComparer.Ordinal)
            .Select(pair => new VectorStyleCompatibilityIssue(
                pair.Key.Kind, pair.Key.Construct, pair.Value))
            .ToArray();
}

#pragma warning restore CsWinRT1032
