using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using WinUIEx.Maps.Extras;
using WinUIEx.Maps.Rendering;

namespace WinUIEx.Maps.Tests;

[TestClass]
public sealed class GeoPackageIndexTests
{
    [TestMethod]
    [DataRow("\"building:levels\"=>\"2\",\"height\"=>\"45.8\"", 45.8)]
    [DataRow("\"roof:height\"=>\"1\",\"height\"=>\"10 ft\"", 3.048)]
    [DataRow("\"height\"=>\"unknown\",\"building:levels\"=>\"5\"", 15d)]
    [DataRow("\"min_height\"=>\"10\",\"height\"=>\"-1\"", 9d)]
    [DataRow("", 9d)]
    public void NewYorkBuildingHeightsUseMetersThenLevelsThenDefault(string tags, double expected)
    {
        string text = MapSample.Providers.NewYorkData.ExtractBuildingHeight(tags);
        Assert.AreEqual(expected, double.Parse(text, System.Globalization.CultureInfo.InvariantCulture), 0.000001);
    }

    [TestMethod]
    public async Task ComputedAttributesDriveExtrusionsAndStyleValuesWithoutChangingOriginalRecords()
    {
        string path = CreatePackage();
        string index = GeoPackageSource.GetIndexPath(path);
        try
        {
            var catalog = GeoPackageSource.Open(path);
            catalog.BuildIndex();
            var source = catalog.SelectTables([new("places", Attributes: ["fid"])
            {
                ComputedAttributes = [new("height", "kind", static value => value == "park" ? "45.8" : "9")],
            }]);
            Assert.AreSequenceEqual(new[] { "fid", "height" }, Assert.ContainsSingle(source.StyleLayers).Fields);
            Assert.AreSequenceEqual(new[] { "45.8", "9" }, source.GetUniqueValues("places", "height").Values);
            var mosaic = new VectorFeatureMosaic([source]);
            const string style = """
                {"version":8,"layers":[{"type":"fill-extrusion","source-layer":"places",
                 "paint":{"fill-extrusion-height":["to-number",["get","height"],9]}}]}
                """;
            var session = new HandlerTileAcquisitionSession(mosaic.ReadTile, style, mosaic.Bounds, 256, 0, 18, mosaic.ReadFeatures);
            var tile = await session.GetVectorTileAsync(new(1, 1, 1), default);
            var extrusion = Assert.ContainsSingle(tile.StyleAssets.ResolveExtrusions(tile.Features, 16).Extrusions);
            Assert.AreEqual(45.8, extrusion.Paint.Height);
            var polygon = tile.Features.Features.Single(f => f.Polygons.Length != 0);
            Assert.IsFalse(polygon.TryGetProperty("kind", out _));
            var original = await new MapIdentifyResult(null!, null, polygon).GetFeatureAsync();
            Assert.IsNotNull(original);
            Assert.AreEqual("park", original.Attributes["kind"]);
            Assert.IsFalse(original.Attributes.ContainsKey("height"));
        }
        finally
        {
            File.Delete(index);
            File.Delete(path);
        }
    }

    [TestMethod]
    public void LocalCrs84IdSupportsIndexedTileVisitorsAndFilteredValues()
    {
        string path = CreatePackage(100000);
        string index = GeoPackageSource.GetIndexPath(path);
        try
        {
            var catalog = GeoPackageSource.Open(path);
            Assert.IsFalse(catalog.HasIndex);
            catalog.BuildIndex();
            var source = catalog.SelectTables([new("places", Attributes: ["kind"]) { MinimumSize = 0.5 }]);
            Assert.IsEmpty(catalog.StyleLayers);
            var layer = Assert.ContainsSingle(source.StyleLayers);
            Assert.AreEqual("places", layer.Layer);
            Assert.AreEqual("kind", Assert.ContainsSingle(layer.Fields));
            List<string> hits = [];
            source.ReadTileFeatures(new TileRequest(new(1, 1, 1), 512, true, default),
                (table, id, blob, attributes) =>
                {
                    Assert.AreEqual("places", table);
                    Assert.AreEqual(2L, id);
                    Assert.IsTrue(blob.SequenceEqual(Geometry(true, 10, 100000)));
                    hits.Add(attributes[0].Value);
                });
            Assert.AreEqual("park", Assert.ContainsSingle(hits));
            var page = source.GetUniqueValues("places", "fid", "kind", value => value == "city");
            Assert.AreSequenceEqual(new[] { "1", "4" }, page.Values);
            Assert.IsNull(page.NextAfter);
            Assert.Throws<ArgumentException>(() => source.GetUniqueValues("places", "fid", "shape", _ => true));
        }
        finally
        {
            File.Delete(index);
            File.Delete(path);
        }
    }

    [TestMethod]
    public async Task SidecarFiltersMixedGeometryAndPreservesStyleAttributes()
    {
        string path = CreatePackage();
        string index = GeoPackageSource.GetIndexPath(path);
        try
        {
            var catalog = GeoPackageSource.Open(path);
            var table = new GeoPackageTable("places", Attributes: ["kind"]);
            Assert.IsFalse(catalog.HasIndex);
            Assert.Throws<InvalidDataException>(() => catalog.SelectTables([table]));
            var original = File.ReadAllBytes(path);
            catalog.BuildIndex();
            Assert.IsTrue(catalog.HasIndex);
            CollectionAssert.AreEqual(original, File.ReadAllBytes(path));
            var source = GeoPackageSource.Open(path, layers: [table]);
            var mosaic = new VectorFeatureMosaic([source]);
            const string style = """
                {"version":8,"layers":[{"id":"parks","type":"fill","source-layer":"places","paint":{"fill-color":"#00ff00"}},
                {"id":"cities","type":"circle","source-layer":"places","paint":{"circle-radius":3}}]}
                """;
            var session = new HandlerTileAcquisitionSession(mosaic.ReadTile, style, mosaic.Bounds, 256, 0, 18, mosaic.ReadFeatures);
            var tile = await session.GetVectorTileAsync(new(1, 1, 1), default);
            var features = tile.Features.Features;
            Assert.HasCount(2, features);
            var city = features.Single(f => f.Points.Length != 0);
            var park = features.Single(f => f.Polygons.Length != 0);
            Assert.AreEqual("city", Assert.ContainsSingle(city.Properties).Value.StringValue);
            Assert.AreEqual("park", Assert.ContainsSingle(park.Properties).Value.StringValue);
            File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddMinutes(1));
            Assert.IsFalse(catalog.HasIndex);
            Assert.Throws<InvalidDataException>(() => catalog.SelectTables([table]));
        }
        finally
        {
            File.Delete(index);
            File.Delete(path);
        }
    }

    [TestMethod]
    public void CanceledBuildDoesNotPublishAnIndex()
    {
        string path = CreatePackage();
        string index = GeoPackageSource.GetIndexPath(path);
        try
        {
            var source = GeoPackageSource.Open(path);
            using var cancel = new CancellationTokenSource();
            Assert.Throws<OperationCanceledException>(() => source.BuildIndex(new CancelOnProgress(cancel), cancel.Token));
            Assert.IsFalse(source.HasIndex);
            Assert.IsFalse(File.Exists(index));
        }
        finally
        {
            File.Delete(index);
            File.Delete(path);
        }
    }

    private sealed class CancelOnProgress(CancellationTokenSource cancellation) : IProgress<string>
    {
        public void Report(string value) => cancellation.Cancel();
    }

    [TestMethod]
    public void UniqueValuesUseStyleStringsAndPageWithoutDuplicates()
    {
        string path = CreatePackage();
        try
        {
            IVectorStyleSource source = GeoPackageSource.Open(path);
            var first = source.GetUniqueValues("places", "kind");
            Assert.HasCount(200, first.Values);
            Assert.AreEqual("", first.Values[0]);
            Assert.AreEqual(first.Values[^1], first.NextAfter);
            var last = source.GetUniqueValues("places", "kind", first.NextAfter);
            Assert.IsNull(last.NextAfter);
            CollectionAssert.AreEqual(new[] { "200", "city", "park" }, last.Values.ToArray());
            Assert.Throws<ArgumentException>(() => source.GetUniqueValues("places", "shape"));
            Assert.Throws<ArgumentException>(() => source.GetUniqueValues("places", "missing"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    internal static string CreatePackage() => CreatePackage(4326);

    private static string CreatePackage(int srs)
    {
        string path = Path.GetTempFileName();
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            CREATE TABLE gpkg_contents(table_name, data_type);
            INSERT INTO gpkg_contents VALUES ('places','features');
            CREATE TABLE gpkg_geometry_columns(table_name,column_name,srs_id,geometry_type_name);
            INSERT INTO gpkg_geometry_columns VALUES ('places','shape',$srs,'GEOMETRY');
            CREATE TABLE gpkg_spatial_ref_sys(srs_id,definition);
            INSERT INTO gpkg_spatial_ref_sys VALUES (100000,'GEOGCS["WGS 84 (CRS84)",AUTHORITY["OGC","CRS84"]]');
            CREATE TABLE places(fid INTEGER PRIMARY KEY, shape BLOB, kind TEXT);
            INSERT INTO places(shape,kind) VALUES ($point,' city '),($polygon,'park'),(NULL,NULL),(NULL,'city');
            WITH RECURSIVE n(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM n WHERE i<200)
            INSERT INTO places(shape,kind) SELECT $outside,printf('%03d',i) FROM n;
            """;
        command.Parameters.AddWithValue("$srs", srs);
        command.Parameters.AddWithValue("$point", Geometry(false, 15, srs));
        command.Parameters.AddWithValue("$polygon", Geometry(true, 10, srs));
        command.Parameters.AddWithValue("$outside", Geometry(false, -15, srs));
        command.ExecuteNonQuery();
        return path;
    }

    private static byte[] Geometry(bool polygon, double x, int srs)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("GP"u8);
        writer.Write((byte)0);
        writer.Write((byte)(polygon ? 3 : 1));
        writer.Write(srs);
        if (polygon)
        {
            writer.Write(x);
            writer.Write(x + 5);
            writer.Write(-10d);
            writer.Write(-5d);
        }
        writer.Write((byte)1);
        writer.Write(polygon ? 3 : 1);
        if (polygon)
        {
            writer.Write(1);
            writer.Write(5);
            foreach (var (lon, lat) in new[] { (x,-10d), (x+5,-10d), (x+5,-5d), (x,-5d), (x,-10d) })
            {
                writer.Write(lon);
                writer.Write(lat);
            }
        }
        else
        {
            writer.Write(x);
            writer.Write(-10d);
        }
        return stream.ToArray();
    }
}
