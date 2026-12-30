using WinUIEx.Maps.Extras;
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
    public void ExtrasExposesSourcesAndLayersButNotDecodersOrRequestHandlers()
    {
        Assert.AreNotSame(typeof(TileLayerBase).Assembly, typeof(GeoPackageLayer).Assembly);
        Assert.IsTrue(typeof(ArcGISTileLayer).IsPublic);
        Assert.IsTrue(typeof(GeoPackageLayer).IsPublic);
        Assert.IsTrue(typeof(MBTilesLayer).IsPublic);
        Assert.IsNotNull(typeof(MBTilesLayer).GetConstructor([typeof(string), typeof(string)]));
        Assert.IsTrue(typeof(GeoPackageSource).IsPublic);
        Assert.IsFalse(typeof(GeoPackageRasterTable).IsPublic);
        Assert.IsTrue(typeof(ShapefileLayer).IsPublic);
        Assert.IsTrue(typeof(VectorStyleBuilder).IsPublic);
        Assert.IsFalse(typeof(FeatureGeometryWriter).IsPublic);
        Assert.IsFalse(typeof(ShapefileIndex).IsPublic);
        Assert.IsFalse(typeof(IVectorFeatureSource).IsPublic);
        Assert.IsTrue(typeof(IVectorStyleSource).IsPublic);
        Assert.IsTrue(typeof(IVectorStyleSource).IsAssignableFrom(typeof(GeoPackageSource)));
        Assert.IsTrue(typeof(IVectorStyleSource).IsAssignableFrom(typeof(ShapefileSource)));
        Assert.IsNotNull(typeof(GeoPackageSource).GetMethod("GetIndexPath", [typeof(string)]));
        Assert.IsNotNull(typeof(MBTilesLayer).GetMethod("SetStyle", [typeof(string)]));
        foreach (var style in new[] { typeof(MBTilesLayer).GetProperty("StyleJson"),
            typeof(GeoPackageLayer).GetProperty("StyleJson"), typeof(ShapefileLayer).GetProperty("StyleJson") })
        {
            Assert.IsNotNull(style);
            Assert.AreEqual(typeof(string), style.PropertyType);
            Assert.IsFalse(style.CanWrite);
        }
        Assert.IsNotNull(typeof(ShapefileLayer).GetConstructor(
            [typeof(System.Collections.Immutable.ImmutableArray<ShapefileSource>), typeof(string)]));
        Assert.IsNull(typeof(GeoPackageSource).GetMethod("ReadTile"));
        Assert.IsNotNull(typeof(GeoPackageSource).GetMethod("BuildIndex"));
        Assert.IsNotNull(typeof(GeoPackageSource).GetProperty("HasIndex"));
        Assert.IsNotNull(typeof(GeoPackageSource).GetMethod("GetUniqueValues",
            [typeof(string), typeof(string), typeof(string), typeof(CancellationToken)]));
        Assert.IsNotNull(typeof(GeoPackageSource).GetMethod("GetUniqueValues",
            [typeof(string), typeof(string), typeof(string), typeof(Func<string, bool>), typeof(string), typeof(CancellationToken)]));
        Assert.IsNotNull(typeof(GeoPackageSource).GetMethod("ReadTileFeatures"));
        Assert.IsNotNull(typeof(GeoPackageTable).GetProperty("MinimumSize"));
        Assert.IsNotNull(typeof(ShapefileSource).GetMethod("GetUniqueValues"));
        Assert.IsTrue(typeof(ShapefileSource).GetMethod("HasIndex", [typeof(string)])?.IsStatic);
        Assert.IsTrue(typeof(ShapefileSource).GetMethod("BuildIndex",
            [typeof(string), typeof(IProgress<string>), typeof(CancellationToken)])?.IsStatic);
        Assert.IsNotNull(typeof(GeoPackageLayer).GetMethod("SetStyle"));
        Assert.IsNotNull(typeof(ShapefileLayer).GetMethod("SetStyle"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task GeoPackageSourceReadsImageryWithOrWithoutFeatures(bool mixed)
    {
        string path = Path.GetTempFileName();
        try
        {
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
            {
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = """
                    CREATE TABLE gpkg_contents(table_name, data_type);
                    INSERT INTO gpkg_contents VALUES ('imagery','tiles'),('roads','features'),('notes','attributes'),('other','tiles');
                    CREATE TABLE gpkg_tile_matrix_set(table_name,srs_id,min_x,min_y,max_x,max_y);
                    INSERT INTO gpkg_tile_matrix_set VALUES ('imagery',3857,0,-20037508.342789244,20037508.342789244,0);
                    CREATE TABLE gpkg_tile_matrix(table_name,zoom_level,matrix_width,matrix_height,tile_width,tile_height,pixel_x_size,pixel_y_size);
                    INSERT INTO gpkg_tile_matrix VALUES ('imagery',1,1,1,256,256,78271.51696402,78271.51696402);
                    CREATE TABLE imagery(zoom_level,tile_column,tile_row,tile_data);
                    INSERT INTO imagery VALUES (1,0,0,X'010203');
                    CREATE TABLE gpkg_geometry_columns(table_name,column_name,srs_id,geometry_type_name);
                    INSERT INTO gpkg_geometry_columns VALUES ('roads','shape',4326,'LINESTRING');
                    CREATE TABLE roads(fid INTEGER PRIMARY KEY, shape BLOB);
                    INSERT INTO roads VALUES (1,NULL);
                    """;
                command.ExecuteNonQuery();
            }
            var catalog = GeoPackageSource.Open(path);
            Assert.AreEqual("roads", Assert.ContainsSingle(catalog.FeatureTables));
            CollectionAssert.AreEqual(new[] { "imagery", "other" }, catalog.RasterTables.ToArray());
            Assert.IsNull(catalog.Raster);
            var source = catalog.SelectTables(layers: mixed ? [new(catalog.FeatureTables[0])] : default,
                rasterTable: catalog.RasterTables[0]);
            Assert.IsNull(catalog.Raster);
            var request = new TileRequest(new(1, 1, 1), 256, false, default);
            await source.Raster!.ReadTile(request, default);
            using var image = request.Image;
            Assert.IsNotNull(image);
            CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, image.Memory.ToArray());
            if (mixed)
            {
                var sources = new System.Collections.Concurrent.ConcurrentDictionary<string, IVectorFeatureSource>();
                IVectorFeatureSource vector = source;
                vector.RegisterSources(sources);
                var key = Assert.ContainsSingle(sources.Keys);
                var features = new FeatureRequest(key, new[] { 1L });
                await vector.ReadFeatures(features, default);
                Assert.AreEqual(1L, features.Results[1]!.Attributes["fid"]);
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task GeoPackageReadsOnlyStyleColumnsUntilFullUnclippedBatchIsRequested(bool indexed)
    {
        string path = Path.GetTempFileName();
        try
        {
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
            {
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = """
                    CREATE TABLE gpkg_contents(table_name, data_type);
                    INSERT INTO gpkg_contents VALUES ('roads','features');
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
                if (indexed)
                {
                    command.CommandText = """
                        CREATE VIRTUAL TABLE rtree_roads_shape USING rtree(id,minx,maxx,miny,maxy);
                        INSERT INTO rtree_roads_shape VALUES (10,-30,30,-10,-10),(11,-30,30,-10,-10),(12,-120,-110,20,30);
                        INSERT INTO roads VALUES (12,X'00','Outside',1,NULL);
                        """;
                    command.ExecuteNonQuery();
                }
            }
            var package = GeoPackageSource.Open(path, TileLayerBounds.World, [new("roads", MinZoom: 1, Attributes: ["name"])]);
            Assert.AreEqual(indexed, package.HasIndex);
            var mosaic = new VectorFeatureMosaic([package]);
            var session = new HandlerTileAcquisitionSession(mosaic.ReadTile, Style, mosaic.Bounds, 256, 0, 18, mosaic.ReadFeatures);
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
            // Below the first visible source zoom even opening the file is unnecessary.
            File.Delete(path);
            var overview = await session.GetVectorTileAsync(new(0, 0, 0), default);
            Assert.IsEmpty(overview.Features.Features);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
