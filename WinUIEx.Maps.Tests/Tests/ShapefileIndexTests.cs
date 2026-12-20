using MapSample.Providers;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static System.Buffers.Binary.BinaryPrimitives;

namespace WinUIEx.Maps.Tests;

[TestClass]
public sealed class ShapefileIndexTests
{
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
