using static System.Buffers.Binary.BinaryPrimitives;

namespace WinUIEx.Maps.Extras;

internal sealed partial class ShapefileIndex
{
    private const int BinCapacity = 100;
    private static readonly object PublishLock = new();

    internal static void Build(FileStream shp, ReadOnlySpan<byte> header, ReadOnlySpan<byte> shx,
        IProgress<string>? progress, CancellationToken token)
    {
        var (type, count, nulls) = ValidateShx(shx, shp.Length, token);
        if (ReadInt32LittleEndian(header[32..]) != type)
            throw new InvalidDataException("SHP and SHX shape types differ.");
        double west = ReadDoubleLittleEndian(header[36..]), south = ReadDoubleLittleEndian(header[44..]);
        double east = ReadDoubleLittleEndian(header[52..]), north = ReadDoubleLittleEndian(header[60..]);
        if (!double.IsFinite(east - west) || !double.IsFinite(north - south) || west > east || south > north)
            throw new InvalidDataException("Invalid SHP extent.");

        // SBN readers infer depth from the shape count. Beyond 16 splits both byte axes are exhausted.
        int depth = 2;
        while (depth < 17 && count - nulls > ((1 << depth) - 1) * 8)
            depth++;
        var nodes = new List<ulong>?[1 << depth];
        bool point = type is 1 or 11 or 21;
        Span<byte> record = stackalloc byte[44];
        for (int i = 0; i < count; i++)
        {
            if (i % 4096 == 0)
                progress?.Report($"Indexing shape {i + 1:N0} of {count:N0}");
            token.ThrowIfCancellationRequested();
            int address = 100 + i * 8;
            int length = Words(shx, address + 4);
            int offset = Words(shx, address);
            if (shp.Position != offset)
                shp.Position = offset;
            shp.ReadExactly(record[..(length == 4 ? 12 : point ? 28 : 44)]);
            if (ReadInt32BigEndian(record) != i + 1 || Words(record, 4) != length ||
                ReadInt32LittleEndian(record[8..]) != (length == 4 ? 0 : type))
                throw new InvalidDataException("SHP record does not match SHX.");
            if (length == 4)
                continue;

            double x = ReadDoubleLittleEndian(record[12..]), y = ReadDoubleLittleEndian(record[20..]);
            double maxX = point ? x : ReadDoubleLittleEndian(record[28..]);
            double maxY = point ? y : ReadDoubleLittleEndian(record[36..]);
            if (!(west <= x && x <= maxX && maxX <= east && south <= y && y <= maxY && maxY <= north))
                throw new InvalidDataException("Invalid shape bounds or stale SHP extent.");
            Box box = new(Quantize(x, west, east, false), Quantize(y, south, north, false),
                Quantize(maxX, west, east, true), Quantize(maxY, south, north, true));
            int node = FindNode(box, depth);
            uint bounds = (uint)(box.Left << 24 | box.Bottom << 16 | box.Right << 8 | box.Top);
            (nodes[node] ??= []).Add(((ulong)bounds << 32) | (uint)(i + 1));
        }

        string sbn = Path.ChangeExtension(shp.Name, ".sbn"), sbx = Path.ChangeExtension(shp.Name, ".sbx");
        string suffix = "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            progress?.Report("Writing spatial index");
            using (var data = new FileStream(sbn + suffix, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var offsets = new FileStream(sbx + suffix, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                WriteBins(data, offsets, nodes, header, count - nulls, token);

            lock (PublishLock)
            {
                token.ThrowIfCancellationRequested();
                Publish(sbn, sbx, suffix);
            }
        }
        finally
        {
            File.Delete(sbn + suffix);
            File.Delete(sbx + suffix);
        }
    }

    private static int Quantize(double value, double min, double max, bool upper)
    {
        if (min == max)
            return 0;
        // Round outwards, including points exactly on an interior grid line.
        double scaled = (value - min) / (max - min) * 255;
        return upper ? Math.Min(255, (int)Math.Ceiling(scaled + 0.005))
            : Math.Max(0, (int)Math.Floor(scaled - 0.005));
    }

    private static int FindNode(Box box, int depth)
    {
        // Alternate X/Y, high half first. Shapes crossing a split stay in the parent.
        int node = 1;
        for (int level = 0; level < depth - 1; level++)
        {
            int bit = 128 >> (level / 2);
            int min = level % 2 == 0 ? box.Left : box.Bottom;
            int max = level % 2 == 0 ? box.Right : box.Top;
            if (((min ^ max) & bit) != 0)
                break;
            node = node * 2 + ((min & bit) == 0 ? 1 : 0);
        }
        return node;
    }

    private static void WriteBins(Stream data, Stream offsets, List<ulong>?[] nodes,
        ReadOnlySpan<byte> shapeHeader, int count, CancellationToken token)
    {
        Span<byte> header = stackalloc byte[100];
        header.Clear();
        WriteInt32BigEndian(header, 9994);
        WriteInt32BigEndian(header[4..], -400);
        WriteInt32BigEndian(header[28..], count);
        for (int i = 0; i < 8; i++)
            WriteDoubleBigEndian(header[(32 + 8 * i)..], ReadDoubleLittleEndian(shapeHeader[(36 + 8 * i)..]));
        data.Write(header);
        offsets.Write(header);

        int number = 1;
        void StartBin(int size)
        {
            WritePair(offsets, checked((int)(data.Position / 2)), size * 4);
            WritePair(data, number++, size * 4);
        }

        StartBin(nodes.Length - 1);
        int next = number;
        for (int i = 1; i < nodes.Length; i++)
        {
            int size = nodes[i]?.Count ?? 0;
            WritePair(data, size == 0 ? -1 : next, size);
            next += (size + BinCapacity - 1) / BinCapacity;
        }
        Span<byte> buffer = stackalloc byte[BinCapacity * 8];
        foreach (var entries in nodes)
        {
            if (entries is null)
                continue;
            for (int start = 0; start < entries.Count; start += BinCapacity)
            {
                token.ThrowIfCancellationRequested();
                int size = Math.Min(BinCapacity, entries.Count - start);
                StartBin(size);
                for (int i = 0; i < size; i++)
                    WriteUInt64BigEndian(buffer[(i * 8)..], entries[start + i]);
                data.Write(buffer[..(size * 8)]);
            }
        }
        WriteLength(data);
        WriteLength(offsets);

        static void WriteLength(Stream stream)
        {
            stream.Position = 24;
            Span<byte> bytes = stackalloc byte[4];
            WriteInt32BigEndian(bytes, checked((int)(stream.Length / 2)));
            stream.Write(bytes);
        }

        static void WritePair(Stream stream, int first, int second)
        {
            Span<byte> bytes = stackalloc byte[8];
            WriteInt32BigEndian(bytes, first);
            WriteInt32BigEndian(bytes[4..], second);
            stream.Write(bytes);
        }
    }

    private static void Publish(string sbn, string sbx, string suffix)
    {
        // The pair cannot be renamed atomically. Keep the first file recoverable until both moves succeed.
        string backup = sbn + suffix + ".bak";
        bool replacing = File.Exists(sbn);
        if (replacing)
            File.Replace(sbn + suffix, sbn, backup);
        else
            File.Move(sbn + suffix, sbn);
        try
        {
            File.Move(sbx + suffix, sbx, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (replacing)
                File.Move(backup, sbn, overwrite: true);
            else
                File.Delete(sbn);
            throw;
        }
        if (replacing)
            File.Delete(backup);
    }
}
