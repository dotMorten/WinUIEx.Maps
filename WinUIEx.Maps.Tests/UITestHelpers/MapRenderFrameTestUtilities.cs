using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;
using WinUIEx.Maps.Rendering;

namespace WinUIEx.Maps.Tests.UITestHelpers;

internal static class MapRenderFrameTestUtilities
{
    // Sample the center of each DIP without blending the colors used by pixel assertions.
    internal static async Task<MapRenderFrame> CaptureLogicalFrameAsync(
        this MapControl map, CancellationToken cancellationToken)
    {
        MapRenderFrame frame = await map.CaptureRenderedFrameAsync(cancellationToken);
        int width = (int)Math.Round(map.ActualWidth);
        int height = (int)Math.Round(map.ActualHeight);
        if (frame.Width == width && frame.Height == height)
            return frame;

        byte[] pixels = new byte[checked(width * height * 4)];
        for (int y = 0; y < height; y++)
        {
            int sourceY = (int)((y + 0.5) * frame.Height / height);
            for (int x = 0; x < width; x++)
            {
                int sourceX = (int)((x + 0.5) * frame.Width / width);
                frame.Pixels.Span.Slice((sourceY * frame.Width + sourceX) * 4, 4)
                    .CopyTo(pixels.AsSpan((y * width + x) * 4));
            }
        }
        return new MapRenderFrame(pixels, width, height);
    }

    internal static async Task<string> SavePngAsync(
        this MapRenderFrame frame,
        string path)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        string fullPath = Path.GetFullPath(path);
        string directory = Path.GetDirectoryName(fullPath) ??
            throw new InvalidOperationException(
                "The render-frame path has no parent directory.");
        Directory.CreateDirectory(directory);

        StorageFolder folder =
            await StorageFolder.GetFolderFromPathAsync(directory);
        StorageFile file = await folder.CreateFileAsync(
            Path.GetFileName(fullPath),
            CreationCollisionOption.ReplaceExisting);
        using IRandomAccessStream stream =
            await file.OpenAsync(FileAccessMode.ReadWrite);
        BitmapEncoder encoder = await BitmapEncoder.CreateAsync(
            BitmapEncoder.PngEncoderId,
            stream);
        encoder.SetPixelData(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            (uint)frame.Width,
            (uint)frame.Height,
            96,
            96,
            frame.Pixels.ToArray());
        await encoder.FlushAsync();
        return fullPath;
    }
}
