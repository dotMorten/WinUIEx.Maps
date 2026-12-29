using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using WinUIEx.Maps.Extras;

namespace MapSample.Providers;

internal static class SavedDownload
{
    internal static async Task DeleteAsync(SemaphoreSlim cacheLock, string[] paths, string? folder = null)
    {
        await cacheLock.WaitAsync();
        try
        {
            foreach (string path in paths)
            {
                string? index = path.EndsWith(".gpkg", StringComparison.OrdinalIgnoreCase) && File.Exists(path)
                    ? GeoPackageSource.GetIndexPath(path) : null;
                await DeleteFileAsync(path);
                if (index is not null)
                    await DeleteFileAsync(index);
            }
            if (folder is not null && Directory.Exists(folder))
                Directory.Delete(folder);
        }
        finally
        {
            cacheLock.Release();
        }
    }

    private static async Task DeleteFileAsync(string path)
    {
        // Tile readers can still be closing SQLite handles after the layer is detached.
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                File.Delete(path);
                return;
            }
            catch (IOException ex) when (ex.HResult == unchecked((int)0x80070020) && attempt < 20)
            {
                await Task.Delay(100);
            }
        }
    }
}
