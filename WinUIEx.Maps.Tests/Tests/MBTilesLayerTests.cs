using System.IO.Compression;
using Microsoft.Data.Sqlite;
using WinUIEx.Maps.Extras;
using WinUIEx.Maps.Tests.UITestHelpers;

namespace WinUIEx.Maps.Tests;

[TestClass]
public sealed class MBTilesLayerTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ReadsTmsRowAndReturnsEmptyForMissingTile(bool gzip)
    {
        byte[] data = new MapboxVectorTileBuilder().AddPoint("places", 2048, 1024).Build();
        if (gzip)
            data = Compress(data);
        string path = CreateDatabase(data);
        try
        {
            var tile = new TileRequest(new(3, 4, 2), 512, true, default);
            await MBTilesLayer.ReadTile(path, tile, default);
            var marker = Assert.ContainsSingle(tile.Features!.GetSourceLayer("places"));
            Assert.AreEqual(0.25, Assert.ContainsSingle(marker.Points).Y, 0.000001);
            var missing = new TileRequest(new(3, 4, 5), 512, true, default);
            await MBTilesLayer.ReadTile(path, missing, default);
            Assert.IsEmpty(missing.Features!.Features);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public void RejectsOversizedInflatedTileAndHonorsCancellation()
    {
        string path = CreateDatabase(Compress(new byte[4 * 1024 * 1024 + 1]));
        try
        {
            var tile = new TileRequest(new(3, 4, 2), 512, true, default);
            Assert.Throws<InvalidDataException>(() => MBTilesLayer.ReadTile(path, tile, default).GetAwaiter().GetResult());
            Assert.Throws<OperationCanceledException>(() => MBTilesLayer.ReadTile(path, tile, new(true)).GetAwaiter().GetResult());
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static byte[] Compress(byte[] data)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
            gzip.Write(data);
        return output.ToArray();
    }

    private static string CreateDatabase(byte[] data)
    {
        string path = Path.GetTempFileName();
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            CREATE TABLE tiles(zoom_level INTEGER, tile_column INTEGER, tile_row INTEGER, tile_data BLOB);
            INSERT INTO tiles VALUES (3, 4, 5, $data);
            """;
        command.Parameters.AddWithValue("$data", data);
        command.ExecuteNonQuery();
        return path;
    }
}
