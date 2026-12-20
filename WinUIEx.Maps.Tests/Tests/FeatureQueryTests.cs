using MapSample.Providers;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Windows.Devices.Geolocation;
using WinUIEx.Maps.Rendering;

namespace WinUIEx.Maps.Tests;

[TestClass]
public sealed class FeatureQueryTests
{
    private const string Style = """
        {"version":8,"layers":[{"id":"road","type":"line","source-layer":"roads","paint":{"line-width":2}}]}
        """;

    [TestMethod]
    public async Task SeparateTileFragmentsIdentifyOnceWithoutFetchingTheRecord()
    {
        var session = new HandlerTileAcquisitionSession((request, _) =>
        {
            var builder = request.CreateVectorTileBuilder();
            builder.AddPolygon("land", [new BasicGeoposition[]
            {
                new() { Longitude = -10, Latitude = -10 }, new() { Longitude = 10, Latitude = -10 },
                new() { Longitude = 10, Latitude = 10 }, new() { Longitude = -10, Latitude = 10 }
            }], new(9));
            return ValueTask.CompletedTask;
        }, Style, TileLayerBounds.World, 256, 0, 18, (_, _) => throw new AssertFailedException("Unexpected lookup."));
        var west = await session.GetVectorTileAsync(new(1, 0, 1), default);
        var east = await session.GetVectorTileAsync(new(1, 1, 1), default);
        var first = Assert.ContainsSingle(west.Features.Features);
        var second = Assert.ContainsSingle(east.Features.Features);
        IdentifyQuery query = new(false) { DistanceSquared = 4 };
        query.Hit(first);
        query.DistanceSquared = 1;
        query.Hit(second);
        query.Finish();
        Assert.AreSame(second, Assert.ContainsSingle(query.Hits!).Feature);
        _ = new MapIdentifyResult(null!, null, second);
    }

    [TestMethod]
    public async Task GetFeatureRequestsOnlyTheSelectedRecordAndDistinguishesMissingRows()
    {
        var requests = new List<FeatureRequest>();
        ValueTask Query(FeatureRequest request, CancellationToken token)
        {
            requests.Add(request);
            foreach (long id in request.Ids.Reverse())
                request.SetFeature(id, id == 2 ? null : new(null,
                    new Dictionary<string, object?> { ["source"] = request.Source }));
            return ValueTask.CompletedTask;
        }
        static ValueTask Tile(TileRequest request, CancellationToken token)
        {
            var builder = request.CreateVectorTileBuilder();
            builder.AddPoint("places", default, new(0));
            builder.AddPoint("places", default, new(2));
            builder.AddPoint("places", default);
            builder.AddLine("roads", [new() { Longitude = -10 }, new() { Longitude = 10 }],
                [new("name", "Main")], new(0));
            return ValueTask.CompletedTask;
        }
        async Task<VectorTileFeature[]> Load(Func<FeatureRequest, CancellationToken, ValueTask>? query)
        {
            var session = new HandlerTileAcquisitionSession(Tile, Style, TileLayerBounds.World, 256, 0, 18, query);
            var tile = await session.GetVectorTileAsync(default, default);
            return tile.Features.Features.ToArray();
        }
        var hits = (await Load(Query)).Select(f => new MapIdentifyResult(null!, null, f)).ToArray();
        var unsupported = await Load(null);
        var road = unsupported.Single(f => f.SourceLayer == "roads");
        var local = await new MapIdentifyResult(null!, null, road).GetFeatureAsync();
        Assert.IsNotNull(local);
        Assert.IsNull(local.Geometry);
        Assert.AreEqual("Main", local.Attributes["name"]);
        Assert.IsEmpty(requests);
        var feature = await hits[2].GetFeatureAsync();
        Assert.IsNotNull(feature);
        Assert.IsNull(feature.Geometry);
        Assert.AreEqual("roads", feature.Attributes["source"]);
        Assert.AreEqual(0L, Assert.ContainsSingle(Assert.ContainsSingle(requests).Ids));
        Assert.IsNull(await hits[1].GetFeatureAsync());
        Assert.IsNotNull(await hits[3].GetFeatureAsync());
        await Assert.ThrowsAsync<OperationCanceledException>(() => hits[0].GetFeatureAsync(new(true)).AsTask());
        Assert.HasCount(2, requests);
    }

    [TestMethod]
    public async Task GeoPackageReadsOnlyStyleColumnsUntilFullUnclippedBatchIsRequested()
    {
        string path = Path.GetTempFileName();
        try
        {
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
            {
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = """
                    CREATE TABLE gpkg_geometry_columns(table_name, column_name, srs_id, geometry_type_name);
                    INSERT INTO gpkg_geometry_columns VALUES ('roads','shape',4326,'LINESTRING');
                    CREATE TABLE roads(fid INTEGER PRIMARY KEY, shape BLOB, name TEXT, lanes INTEGER, note TEXT);
                    INSERT INTO roads VALUES (10,$shape,'Main',4,NULL),(11,$shape,'Side',2,'local');
                    """;
                using var bytes = new MemoryStream();
                using var writer = new BinaryWriter(bytes);
                writer.Write("GP"u8);
                writer.Write((byte)0);
                writer.Write((byte)1);
                writer.Write(4326);
                writer.Write((byte)1);
                writer.Write(2);
                writer.Write(3);
                foreach (double x in new[] { -30d, 1, 30 })
                {
                    writer.Write(x);
                    writer.Write(-10d);
                }
                command.Parameters.AddWithValue("$shape", bytes.ToArray());
                command.ExecuteNonQuery();
            }
            var package = GeoPackage.Open(path, TileLayerBounds.World, [new("roads", LineAttributes: ["name"])], default);
            var session = new HandlerTileAcquisitionSession((request, token) =>
            {
                package.ReadTile(request, request.CreateVectorTileBuilder(), token);
                return ValueTask.CompletedTask;
            }, Style, TileLayerBounds.World, 256, 0, 18, package.ReadFeatures);
            var tile = await session.GetVectorTileAsync(new(1, 1, 1), default);
            Assert.HasCount(2, tile.Features.Features);
            Assert.AreEqual(0d, tile.Features.Features[0].Lines[0].Points[0].X);
            var keys = tile.Features.Features.Cast<KeyedVectorTileFeature>().Select(f => f.QueryKey).ToArray();
            var request = new FeatureRequest(keys[0].Source, keys.Select(key => key.Id));
            await session.QueryFeaturesAsync(request, default);
            for (int i = 0; i < keys.Length; i++)
            {
                var feature = request.Results[keys[i].Id]!;
                var property = Assert.ContainsSingle(tile.Features.Features[i].Properties);
                Assert.AreEqual("name", property.Name);
                Assert.AreEqual(property.Value.StringValue, feature.Attributes["name"]);
                Assert.IsFalse(feature.Attributes.ContainsKey("shape"));
                Assert.AreEqual(property.Value.StringValue == "Main" ? 4L : 2L, feature.Attributes["lanes"]);
                var positions = Assert.ContainsSingle(((MapPolylineGeometry)feature.Geometry!).Paths).Positions;
                Assert.HasCount(3, positions);
                Assert.AreEqual(-30d, positions[0].Longitude);
                Assert.AreEqual(30d, positions[2].Longitude);
            }
        }
        finally
        {
            File.Delete(path);
        }
    }
}
