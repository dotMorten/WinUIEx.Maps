using BenchmarkDotNet.Attributes;
using Microsoft.Data.Sqlite;
using WinUIEx.Maps.Extras;

namespace WinUIEx.Maps.Benchmarks;

[MemoryDiagnoser, RankColumn, BenchmarkCategory("VectorTiles", "GeoPackage")]
public class GeoPackagePolygonBenchmarks
{
    private string _path = null!;
    private VectorFeatureMosaic _source = null!;

    [Params(4, 8192)]
    public int Vertices { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _path = Path.GetTempFileName();
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _path, Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            CREATE TABLE gpkg_contents(table_name, data_type);
            INSERT INTO gpkg_contents VALUES ('land','features');
            CREATE TABLE gpkg_geometry_columns(table_name,column_name,srs_id,geometry_type_name);
            INSERT INTO gpkg_geometry_columns VALUES ('land','shape',4326,'POLYGON');
            CREATE TABLE land(shape BLOB);
            INSERT INTO land VALUES ($shape);
            """;
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("GP"u8);
        writer.Write((byte)0);
        writer.Write((byte)1);
        writer.Write(4326);
        writer.Write((byte)1);
        writer.Write(3);
        writer.Write(1);
        writer.Write(Vertices + 1);
        for (int i = 0; i <= Vertices; i++)
        {
            double angle = Math.Tau * (i % Vertices) / Vertices;
            double radius = Vertices == 4 ? 0.01 : 8 + Math.Sin(30 * angle) + 0.01 * Math.Sin(300 * angle);
            writer.Write(3 + radius * Math.Cos(angle));
            writer.Write(-3 + radius * Math.Sin(angle));
        }
        command.Parameters.AddWithValue("$shape", stream.ToArray());
        command.ExecuteNonQuery();
        _source = new([GeoPackageSource.Open(_path, layers: [new("land")])]);
    }

    [Benchmark(Baseline = true)]
    public int Original() => Build(false);

    [Benchmark]
    public int Optimized() => Build(true);

    private int Build(bool optimize)
    {
        var request = new TileRequest(new(6, 32, 32), 512, true, default);
        _source.ReadTile(request, default, optimize ? static (_, _) => GeoPackageLayer.PolygonAction.Prepare : null).GetAwaiter().GetResult();
        return request.Builder!.Build().Features.Single().Polygons.Single().Rings.Single().Points.Length;
    }

    [GlobalCleanup]
    public void Cleanup() => File.Delete(_path);
}
