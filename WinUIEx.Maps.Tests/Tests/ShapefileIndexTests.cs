using WinUIEx.Maps.Extras;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using WinUIEx.Maps.Rendering;
using static System.Buffers.Binary.BinaryPrimitives;

namespace WinUIEx.Maps.Tests;

[TestClass]
public sealed class ShapefileIndexTests
{
    [TestMethod]
    public void BuildIndexPreservesNullOrdinalsAndSplitsLargeBins()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            string path = Path.Combine(folder.FullName, "points.shp");
            string sbn = Path.ChangeExtension(path, ".sbn"), sbx = Path.ChangeExtension(path, ".sbx");
            var (shp, shx) = WritePoints(path);
            File.WriteAllText(Path.ChangeExtension(path, ".prj"), "GEOGCS[\"GCS_WGS_1984\"");
            File.WriteAllBytes(sbn, [42]);
            Assert.IsFalse(ShapefileSource.HasIndex(path));
            StringAssert.Contains(Assert.Throws<InvalidDataException>(() => new ShapefileSource(path)).Message,
                nameof(ShapefileSource.BuildIndex));
            ShapefileSource.BuildIndex(path);
            Assert.IsTrue(ShapefileSource.HasIndex(path));
            var index = new ShapefileIndex(shx, File.ReadAllBytes(sbn), File.ReadAllBytes(sbx), shp.Length, default);
            Assert.AreEqual(202, index.Query(TileLayerBounds.World, default).Count);
            Assert.AreEqual(202, Assert.ContainsSingle(index.Query(new(9, -1, 11, 1), default)).Ordinal);
            Assert.HasCount(201, index.Query(new(-11, -1, -9, 1), default));
            Assert.IsEmpty(index.Query(new(-1, -1, 1, 1), default));
            CollectionAssert.AreEqual(shp, File.ReadAllBytes(path));
            CollectionAssert.AreEqual(shx, File.ReadAllBytes(Path.ChangeExtension(path, ".shx")));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void RebuildPreservesBothFilesOnCancellationAndSecondRenameFailure()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            string path = Path.Combine(folder.FullName, "points.shp");
            string sbn = Path.ChangeExtension(path, ".sbn"), sbx = Path.ChangeExtension(path, ".sbx");
            WritePoints(path);
            File.WriteAllBytes(sbn, [1]);
            File.WriteAllBytes(sbx, [2]);
            using var cancel = new CancellationTokenSource();
            Assert.Throws<OperationCanceledException>(() =>
                ShapefileSource.BuildIndex(path, new CancelOnProgress(cancel), cancel.Token));
            CollectionAssert.AreEqual(new byte[] { 1 }, File.ReadAllBytes(sbn));
            CollectionAssert.AreEqual(new byte[] { 2 }, File.ReadAllBytes(sbx));
            using (File.OpenRead(sbx))
                Assert.Throws<UnauthorizedAccessException>(() => ShapefileSource.BuildIndex(path));
            CollectionAssert.AreEqual(new byte[] { 1 }, File.ReadAllBytes(sbn));
            CollectionAssert.AreEqual(new byte[] { 2 }, File.ReadAllBytes(sbx));
            Assert.HasCount(4, folder.GetFiles());
            ShapefileSource.BuildIndex(path);
            Assert.IsGreaterThan(100L, new FileInfo(sbn).Length);
            Assert.IsGreaterThan(100L, new FileInfo(sbx).Length);
            Assert.HasCount(4, folder.GetFiles());
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    private sealed class CancelOnProgress(CancellationTokenSource cancel) : IProgress<string>
    {
        public void Report(string value) => cancel.Cancel();
    }

    private static (byte[] Shp, byte[] Shx) WritePoints(string path)
    {
        byte[] shp = new byte[100 + 12 + 202 * 28], shx = new byte[100 + 203 * 8];
        foreach (byte[] file in new[] { shp, shx })
        {
            WriteInt32BigEndian(file, 9994);
            WriteInt32BigEndian(file.AsSpan(24), file.Length / 2);
            WriteInt32LittleEndian(file.AsSpan(28), 1000);
            WriteInt32LittleEndian(file.AsSpan(32), 1);
            WriteDoubleLittleEndian(file.AsSpan(36), -10);
            WriteDoubleLittleEndian(file.AsSpan(52), 10);
        }
        int offset = 100;
        for (int i = 0; i < 203; i++)
        {
            int words = i == 0 ? 2 : 10;
            WriteInt32BigEndian(shx.AsSpan(100 + 8 * i), offset / 2);
            WriteInt32BigEndian(shx.AsSpan(104 + 8 * i), words);
            WriteInt32BigEndian(shp.AsSpan(offset), i + 1);
            WriteInt32BigEndian(shp.AsSpan(offset + 4), words);
            if (i != 0)
            {
                WriteInt32LittleEndian(shp.AsSpan(offset + 8), 1);
                WriteDoubleLittleEndian(shp.AsSpan(offset + 12), i == 202 ? 10 : -10);
            }
            offset += 8 + 2 * words;
        }
        File.WriteAllBytes(path, shp);
        File.WriteAllBytes(Path.ChangeExtension(path, ".shx"), shx);
        return (shp, shx);
    }

    [TestMethod]
    public async Task QueryReadsOriginalShapeAndMatchingDbfRowByOrdinal()
    {
        var folder = Directory.CreateTempSubdirectory();
        string FileName(string extension) => Path.Combine(folder.FullName, "roads." + extension);
        try
        {
            var (shx, _, _) = CreateIndexes();
            WriteInt32BigEndian(shx.AsSpan(112), 40);
            File.WriteAllBytes(FileName("shx"), shx);
            File.WriteAllText(FileName("prj"), "GEOGCS[\"GCS_WGS_1984\"");
            byte[] shp = new byte[276];
            WriteInt32BigEndian(shp, 9994);
            WriteInt32BigEndian(shp.AsSpan(24), shp.Length / 2);
            WriteInt32LittleEndian(shp.AsSpan(32), 3);
            WriteDoubleLittleEndian(shp.AsSpan(36), -11);
            WriteDoubleLittleEndian(shp.AsSpan(52), 11);
            for (int i = 0; i < 2; i++)
            {
                int start = 100 + i * 88;
                WriteInt32BigEndian(shp.AsSpan(start), i + 1);
                WriteInt32BigEndian(shp.AsSpan(start + 4), 40);
                WriteInt32LittleEndian(shp.AsSpan(start + 8), 3);
                WriteDoubleLittleEndian(shp.AsSpan(start + 12), -10d - i);
                WriteDoubleLittleEndian(shp.AsSpan(start + 28), 10d + i);
                WriteInt32LittleEndian(shp.AsSpan(start + 44), 1);
                WriteInt32LittleEndian(shp.AsSpan(start + 48), 2);
                WriteDoubleLittleEndian(shp.AsSpan(start + 56), -10d - i);
                WriteDoubleLittleEndian(shp.AsSpan(start + 72), 10d + i);
            }
            File.WriteAllBytes(FileName("shp"), shp);
            byte[] dbf = new byte[113];
            WriteInt32LittleEndian(dbf.AsSpan(4), 2);
            WriteUInt16LittleEndian(dbf.AsSpan(8), 97);
            WriteUInt16LittleEndian(dbf.AsSpan(10), 8);
            "CLASS"u8.CopyTo(dbf.AsSpan(32));
            dbf[43] = (byte)'N';
            dbf[48] = 2;
            "NAME"u8.CopyTo(dbf.AsSpan(64));
            dbf[75] = (byte)'C';
            dbf[80] = 5;
            dbf[96] = 13;
            "  1First  2Other"u8.CopyTo(dbf.AsSpan(97));
            File.WriteAllBytes(FileName("dbf"), dbf);

            ShapefileSource.BuildIndex(FileName("shp"));
            var roads = new ShapefileSource(FileName("shp"), "CLASS");
            IVectorStyleSource provider = roads;
            var style = Assert.ContainsSingle(provider.StyleLayers);
            Assert.AreEqual("roads", style.Layer);
            Assert.AreEqual("CLASS", Assert.ContainsSingle(style.Fields));
            CollectionAssert.AreEqual(new[] { "1", "2" }, provider.GetUniqueValues("roads", "CLASS").Values.ToArray());
            Assert.AreEqual("Other", Assert.ContainsSingle(provider.GetUniqueValues("roads", "NAME", "First").Values));
            var source = new VectorFeatureMosaic([roads]);
            var session = new HandlerTileAcquisitionSession(source.ReadTile,
                """{"version":8,"layers":[{"id":"road","type":"line","source-layer":"roads","paint":{"line-width":2}}]}""",
                TileLayerBounds.World, 256, 0, 18, source.ReadFeatures);
            var tile = await session.GetVectorTileAsync(default, default);
            Assert.HasCount(2, tile.Features.Features);
            var selected = tile.Features.Features.Single(f => Assert.ContainsSingle(f.Properties).Value.StringValue == "2");
            Assert.AreEqual("CLASS", selected.Properties[0].Name);
            var hit = new MapIdentifyResult(null!, null, selected);
            var full = await hit.GetFeatureAsync();
            Assert.IsNotNull(full);
            Assert.AreEqual("Other", full.Attributes["NAME"]);
            Assert.AreEqual(2L, full.Attributes["CLASS"]);
            Assert.AreEqual(-11d, Assert.ContainsSingle(((MapPolylineGeometry)full.Geometry!).Paths).Positions[0].Longitude);

            // The same layer name and ordinal in a second file must resolve to its own DBF row.
            var adjacent = folder.CreateSubdirectory("adjacent");
            foreach (var file in folder.GetFiles())
                file.CopyTo(Path.Combine(adjacent.FullName, file.Name));
            "South"u8.CopyTo(dbf.AsSpan(108));
            File.WriteAllBytes(Path.Combine(adjacent.FullName, "roads.dbf"), dbf);
            var mosaic = new VectorFeatureMosaic([
                new ShapefileSource(FileName("shp"), "CLASS"),
                new ShapefileSource(Path.Combine(adjacent.FullName, "roads.shp"), "CLASS")
            ]);
            var combined = new HandlerTileAcquisitionSession(mosaic.ReadTile,
                """{"version":8,"layers":[{"id":"road","type":"line","source-layer":"roads","paint":{"line-width":2}}]}""",
                TileLayerBounds.World, 256, 0, 18, mosaic.ReadFeatures);
            var result = await combined.GetVectorTileAsync(default, default);
            var names = new List<string>();
            foreach (var feature in result.Features.Features.Where(f => f.Properties[0].Value.StringValue == "2"))
            {
                var record = await new MapIdentifyResult(null!, null, feature).GetFeatureAsync();
                names.Add((string)record!.Attributes["NAME"]!);
            }
            CollectionAssert.AreEquivalent(new[] { "Other", "South" }, names);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void SpatialBinsResolveOneBasedIdsThroughShxInWordUnits()
    {
        var (shx, sbn, sbx) = CreateIndexes();
        var index = new ShapefileIndex(shx, sbn, sbx, 288, default);
        Assert.AreEqual(new ShapefileIndex.Record(1, 188, 92), index.Query(new(-9, -8, -7, -6), default).Single());
        Assert.AreEqual(new ShapefileIndex.Record(0, 100, 80), index.Query(new(7, 6, 9, 8), default).Single());
        Assert.AreEqual(0, index.Query(new(-1, -1, 1, 1), default).Count);
        Assert.AreEqual(2, index.Query(TileLayerBounds.World, default).Count);
    }

    [TestMethod]
    public void RejectsMismatchedBinAndOutOfFileShapeOffsets()
    {
        var (shx, sbn, sbx) = CreateIndexes();
        WriteInt32BigEndian(sbx.AsSpan(108), 74);
        Assert.Throws<InvalidDataException>(() => new ShapefileIndex(shx, sbn, sbx, 288, default));
        WriteInt32BigEndian(sbx.AsSpan(108), 66);
        Assert.Throws<InvalidDataException>(() => new ShapefileIndex(shx, sbn, sbx, 287, default));
    }

    [TestMethod]
    public void UnindexedNullPreservesPointOrdinalAndDegenerateExtent()
    {
        var (shx, sbn, sbx) = CreateIndexes();
        WriteInt32LittleEndian(shx.AsSpan(32), 1);
        WriteInt32BigEndian(shx.AsSpan(104), 2);
        WriteInt32BigEndian(shx.AsSpan(108), 56);
        WriteInt32BigEndian(shx.AsSpan(112), 10);
        foreach (var file in new[] { sbn, sbx })
        {
            WriteInt32BigEndian(file.AsSpan(28), 1);
            file.AsSpan(32, 32).Clear();
        }
        sbn.AsSpan(124, 8).Clear();
        var index = new ShapefileIndex(shx, sbn, sbx, 140, default);
        Assert.AreEqual(2, index.Count);
        Assert.AreEqual(new ShapefileIndex.Record(1, 112, 20), index.Query(new(-1, -1, 1, 1), default).Single());
    }

    [TestMethod]
    public void NullOnlyFileNeedsNoSpatialBinsButMultiPatchIsRejected()
    {
        var (shx, _, _) = CreateIndexes();
        WriteInt32LittleEndian(shx.AsSpan(32), 0);
        WriteInt32BigEndian(shx.AsSpan(104), 2);
        WriteInt32BigEndian(shx.AsSpan(112), 2);
        Assert.IsEmpty(new ShapefileIndex(shx, [], [], 200, default).Query(TileLayerBounds.World, default));
        WriteInt32LittleEndian(shx.AsSpan(32), 31);
        Assert.Throws<InvalidDataException>(() => new ShapefileIndex(shx, [], [], 200, default));
    }

    private static (byte[], byte[], byte[]) CreateIndexes()
    {
        byte[] shx = new byte[116], sbn = new byte[164], sbx = new byte[124];
        foreach (var file in new[] { shx, sbn, sbx })
        {
            WriteInt32BigEndian(file, 9994);
            WriteInt32BigEndian(file.AsSpan(24), file.Length / 2);
        }
        WriteInt32LittleEndian(shx.AsSpan(32), 3);
        Pair(shx, 100, 50, 40);
        Pair(shx, 108, 94, 46);
        foreach (var file in new[] { sbn, sbx })
        {
            WriteInt32BigEndian(file.AsSpan(4), -400);
            WriteInt32BigEndian(file.AsSpan(28), 2);
            for (int i = 0; i < 4; i++)
                WriteDoubleBigEndian(file.AsSpan(32 + i * 8), i < 2 ? -10 : 10);
        }
        // Empty root with two child bins; shape order differs from disk order.
        Pair(sbx, 100, 50, 12);
        Pair(sbx, 108, 66, 4);
        Pair(sbx, 116, 74, 4);
        Pair(sbn, 100, 1, 12);
        Pair(sbn, 108, -1, 0);
        Pair(sbn, 116, 2, 1);
        Pair(sbn, 124, 3, 1);
        Pair(sbn, 132, 2, 4);
        Pair(sbn, 140, 0x00004040, 2);
        Pair(sbn, 148, 3, 4);
        Pair(sbn, 156, unchecked((int)0xc0c0ffff), 1);
        return (shx, sbn, sbx);

        static void Pair(byte[] buffer, int offset, int first, int second)
        {
            WriteInt32BigEndian(buffer.AsSpan(offset), first);
            WriteInt32BigEndian(buffer.AsSpan(offset + 4), second);
        }
    }
}
