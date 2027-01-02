using System.IO.Compression;

namespace WinUIEx.Maps.Rendering;

internal sealed class Ogc3DLocalTiles : IDisposable
{
    private readonly string? _archivePath;
    private readonly SemaphoreSlim _gate = new(1);
    private ZipArchive? _archive;
    internal Uri Manifest { get; }

    internal Ogc3DLocalTiles(Uri source)
    {
        string path = source.LocalPath;
        if (Directory.Exists(path))
            path = Path.Combine(path, "tileset.json");
        else if (path.EndsWith(".3tz", StringComparison.OrdinalIgnoreCase))
        {
            _archivePath = path;
            // Use a virtual directory so nested manifests resolve just like loose files.
            path = Path.Combine(path, "tileset.json");
        }
        Manifest = new Uri(new Uri(path).AbsoluteUri);
    }

    internal static string GetRelativePath(Uri manifest, Uri content)
    {
        string root = Path.GetDirectoryName(manifest.LocalPath)!;
        string relative = Path.GetRelativePath(root, content.LocalPath);
        if (Path.IsPathRooted(relative) || relative.IndexOfAny([':', '\0']) >= 0 ||
            relative.Split('\\').Any(part => part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ')))
            throw new InvalidDataException("Local content must stay inside the tileset directory and use valid path segments without trailing dots or spaces.");
        return relative;
    }

    internal async Task<byte[]> ReadAsync(Uri uri, int limit, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string relative = GetRelativePath(Manifest, uri);
        if (_archivePath is null)
        {
            string path = Path.GetDirectoryName(Manifest.LocalPath)!;
            foreach (string part in relative.Split('\\'))
            {
                path = Path.Combine(path, part);
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Local tileset paths cannot traverse symbolic links or other reparse points.");
            }
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
            return await ReadAsync(file, file.Length, limit, token);
        }

        // ZipArchive entries share a seek position. Release the lock before decoding.
        await _gate.WaitAsync(token);
        try
        {
            _archive ??= ZipFile.OpenRead(_archivePath);
            var entry = _archive.GetEntry(relative.Replace('\\', '/')) ??
                throw new InvalidDataException("The .3tz archive is missing a requested entry. Check the manifest paths and filename casing.");
            using var stream = entry.Open();
            return await ReadAsync(stream, entry.Length, limit, token);
        }
        finally { _gate.Release(); }
    }

    private static async Task<byte[]> ReadAsync(Stream stream, long length, int limit, CancellationToken token)
    {
        if (length <= 0 || length > limit)
            throw new InvalidDataException($"Local tile resource is {length} bytes; expected 1 to {limit} bytes.");
        byte[] bytes = new byte[length];
        await stream.ReadExactlyAsync(bytes, token);
        return bytes;
    }

    public void Dispose()
    {
        _archive?.Dispose();
        _gate.Dispose();
    }
}
