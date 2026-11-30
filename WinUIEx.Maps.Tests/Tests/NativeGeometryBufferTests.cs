using Microsoft.VisualStudio.TestTools.UnitTesting;
using WinUIEx.Maps.Rendering;

namespace WinUIEx.Maps.Tests;

[TestClass]
public sealed class NativeGeometryBufferTests
{
    [TestMethod]
    public void GrowthAndChunkBoundariesPreserveEveryVertex()
    {
        using MapRenderer.NativeGeometryBuffer buffer = new();
        const int count = 140_001;
        for (int index = 0; index < count; index++)
            buffer.Add(new MapScreenPoint(index, -index));

        Assert.AreEqual(count, buffer.Count);
        Assert.HasCount(3, buffer.Chunks);
        foreach (MapRenderer.GeometryBufferChunk chunk in buffer.Chunks)
        {
            Assert.AreEqual(0, chunk.Capacity % 3);
            Assert.IsTrue(chunk.Capacity <= 65_535);
        }
        MapScreenPoint[] points = buffer.ToArray();
        Assert.HasCount(count, points);
        for (int index = 0; index < count; index++)
            Assert.AreEqual(new MapScreenPoint(index, -index), points[index]);
    }

    [TestMethod]
    public void CoveragePromotesOnlyTheCurrentChunkWithoutLosingSolidVertices()
    {
        using MapRenderer.NativeGeometryBuffer buffer = new();
        for (int i = 0; i < 65_538; i++)
            buffer.Add(new(i, -i));
        Assert.IsLessThan(550 * 1024L, buffer.ByteSize);
        MapScreenPoint edge = new(1, 2) { Coverage = new(-1, 1) };
        buffer.Add(edge);
        Assert.IsLessThan(550 * 1024L, buffer.ByteSize);
        var points = buffer.ToArray();
        for (int i = 0; i < 65_538; i++)
            Assert.AreEqual(new MapScreenPoint(i, -i), points[i]);
        Assert.AreEqual(edge, points[^1]);
    }

    [TestMethod]
    public void CompletedTrianglesKeepCoverageInUploadSizedScratch()
    {
        using MapRenderer.NativeGeometryBuffer buffer = new();
        MapScreenPoint[] triangle =
        [
            new(0.25, 0.5) { Coverage = new(-1, 1) },
            new(10, 1) { Coverage = new(1, 1) },
            new(7, 12),
        ];
        for (int i = 0; i < 21845; i++)
            foreach (var point in triangle)
                buffer.Add(point);

        Assert.IsLessThan(800 * 1024L, buffer.ByteSize);
        Assert.AreSequenceEqual(triangle, buffer.ToArray()[^3..]);
    }

    [TestMethod]
    public void DisposeImmediatelyReleasesChunksAndRejectsReuse()
    {
        MapRenderer.NativeGeometryBuffer buffer = new();
        buffer.Add(new MapScreenPoint(1, 2));
        MapRenderer.GeometryBufferChunk chunk = buffer.Chunks[0];
        Assert.IsGreaterThan(0L, buffer.ByteSize);
        buffer.Dispose();
        Assert.AreEqual(0L, buffer.ByteSize);
        Assert.AreEqual(0L, chunk.ByteSize);
        Assert.AreEqual(0, buffer.Count);
        Assert.IsEmpty(buffer.Chunks);
        buffer.Dispose();
        Assert.ThrowsExactly<ObjectDisposedException>(() => buffer.Add(default));
        Assert.ThrowsExactly<ObjectDisposedException>(() => buffer.ToArray());
    }

    [TestMethod]
    public void CancellationUnwindsAndReleasesNativeScratch()
    {
        MapRenderer.GeometryBufferChunk? chunk = null;
        Assert.ThrowsExactly<OperationCanceledException>(() =>
        {
            using MapRenderer.NativeGeometryBuffer buffer = new();
            for (int index = 0; index < 70_000; index++)
                buffer.Add(new MapScreenPoint(index, index));
            chunk = buffer.Chunks[0];
            new CancellationToken(canceled: true).ThrowIfCancellationRequested();
        });
        Assert.IsNotNull(chunk);
        Assert.AreEqual(0L, chunk.ByteSize);
        Assert.AreEqual(0, chunk.Count);
    }

    [TestMethod]
    public void LargeRepeatedBuildsDoNotAllocateManagedVertexArrays()
    {
        Build();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int run = 0; run < 5; run++)
            Build();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.IsLessThan(64_000L, allocated,
            "Repeated geometry builds should allocate only small ownership objects, not vertex arrays.");

        static void Build()
        {
            using MapRenderer.NativeGeometryBuffer buffer = new();
            for (int index = 0; index < 140_001; index++)
                buffer.Add(new MapScreenPoint(index, -index));
        }
    }
}
