using Seiri.Core;
using Seiri.Core.Models;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.FileProperties;
using Windows.Storage.Streams;

namespace Seiri.Services;

public sealed class ThumbnailGenerator
{
    public async Task<string?> GenerateAsync(
        string libraryRoot,
        string mediaRelUnix,
        CancellationToken cancellationToken = default,
        bool verifyShape = true)
    {
        if (!ImagingWorker.HasAccess)
        {
            return await ImagingWorker.RunAsync(
                () => GenerateAsync(libraryRoot, mediaRelUnix, cancellationToken, verifyShape),
                cancellationToken).ConfigureAwait(false);
        }

        var source = GeneratedLayout.ToFullPath(libraryRoot, mediaRelUnix);
        if (!File.Exists(source))
        {
            return null;
        }

        try
        {
        var kind = MediaExtensions.Classify(Path.GetExtension(source));
        if (kind == MediaKind.Video)
        {
            return await GenerateVideoAsync(libraryRoot, mediaRelUnix, cancellationToken).ConfigureAwait(false);
        }

        if (kind != MediaKind.Image)
        {
            return null;
        }

        var thumbRel = GeneratedLayout.ThumbRelativeUnix(mediaRelUnix);
        var dest = GeneratedLayout.ToFullPath(libraryRoot, thumbRel);
        var destDir = Path.GetDirectoryName(dest);
        if (!string.IsNullOrEmpty(destDir))
        {
            Directory.CreateDirectory(destDir);
        }

        var file = await StorageFile.GetFileFromPathAsync(source);
        using var stream = await file.OpenAsync(FileAccessMode.Read);
        var decoder = await BitmapDecoder.CreateAsync(stream);
        var storedW = decoder.PixelWidth;
        var storedH = decoder.PixelHeight;
        var orientedW = decoder.OrientedPixelWidth;
        var orientedH = decoder.OrientedPixelHeight;
        if (orientedW == 0 || orientedH == 0)
        {
            orientedW = storedW;
            orientedH = storedH;
        }

        if (File.Exists(dest) && new FileInfo(dest).Length > 0
            && File.GetLastWriteTimeUtc(dest) >= File.GetLastWriteTimeUtc(source)
            && (!verifyShape || !await IsStaleThumbAsync(dest, orientedW, orientedH)))
        {
            return await ColorFromFileAsync(dest);
        }

        var longEdge = Math.Max(orientedW, orientedH);
        var outLong = Math.Min(512u, longEdge);
        var scale = outLong / (double)longEdge;
        // BitmapTransform scaling runs before EXIF orientation.
        var transformW = Math.Max(1u, (uint)Math.Round(storedW * scale));
        var transformH = Math.Max(1u, (uint)Math.Round(storedH * scale));
        var outW = Math.Max(1u, (uint)Math.Round(orientedW * scale));
        var outH = Math.Max(1u, (uint)Math.Round(orientedH * scale));

        var transform = new BitmapTransform
        {
            ScaledWidth = transformW,
            ScaledHeight = transformH,
            InterpolationMode = BitmapInterpolationMode.Fant
        };

        var pixelData = await decoder.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            transform,
            ExifOrientationMode.RespectExifOrientation,
            ColorManagementMode.DoNotColorManage);
        var pixels = pixelData.DetachPixelData();
        var expected = (int)outW * (int)outH * 4;
        if (pixels.Length < expected)
        {
            outW = transformW;
            outH = transformH;
            expected = (int)outW * (int)outH * 4;
        }

        var bucket = ColorBucket.FromBgra(pixels, (int)outW, (int)outH);

        var tmp = dest + ".tmp";
        if (File.Exists(tmp))
        {
            File.Delete(tmp);
        }

        using (var memory = new InMemoryRandomAccessStream())
        {
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, memory);
            encoder.SetPixelData(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied,
                outW,
                outH,
                decoder.DpiX,
                decoder.DpiY,
                pixels);
            await encoder.FlushAsync();
            memory.Seek(0);
            using var reader = new DataReader(memory.GetInputStreamAt(0));
            await reader.LoadAsync((uint)memory.Size);
            var bytes = new byte[memory.Size];
            reader.ReadBytes(bytes);
            await File.WriteAllBytesAsync(tmp, bytes, cancellationToken);
        }

        File.Copy(tmp, dest, overwrite: true);
        File.Delete(tmp);
        return bucket;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLog.Error($"thumb {source}", ex);
            return null;
        }
    }

    public static async Task<string?> ColorFromFileAsync(string path)
    {
        if (!ImagingWorker.HasAccess)
        {
            return await ImagingWorker.RunAsync(() => ColorFromFileAsync(path)).ConfigureAwait(false);
        }

        try
        {
            var file = await StorageFile.GetFileFromPathAsync(path);
            using var stream = await file.OpenAsync(FileAccessMode.Read);
            var decoder = await BitmapDecoder.CreateAsync(stream);
            var pixel = await decoder.GetPixelDataAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied,
                new BitmapTransform(),
                ExifOrientationMode.IgnoreExifOrientation,
                ColorManagementMode.DoNotColorManage);
            return ColorBucket.FromBgra(pixel.DetachPixelData(), (int)decoder.PixelWidth, (int)decoder.PixelHeight);
        }
        catch
        {
            return null;
        }
    }

    private static async Task<string?> GenerateVideoAsync(string libraryRoot, string mediaRelUnix, CancellationToken cancellationToken)
    {
        var source = GeneratedLayout.ToFullPath(libraryRoot, mediaRelUnix);
        var dest = GeneratedLayout.ToFullPath(libraryRoot, GeneratedLayout.ThumbRelativeUnix(mediaRelUnix));
        var destDir = Path.GetDirectoryName(dest);
        if (!string.IsNullOrEmpty(destDir))
        {
            Directory.CreateDirectory(destDir);
        }

        if (File.Exists(dest) && new FileInfo(dest).Length > 0
            && File.GetLastWriteTimeUtc(dest) >= File.GetLastWriteTimeUtc(source))
        {
            return await ColorFromFileAsync(dest);
        }

        try
        {
            var file = await StorageFile.GetFileFromPathAsync(source);
            using var thumb = await file.GetThumbnailAsync(ThumbnailMode.SingleItem, 512, ThumbnailOptions.ResizeThumbnail);
            if (thumb is null || thumb.Size == 0)
            {
                return null;
            }

            var decoder = await BitmapDecoder.CreateAsync(thumb);
            var pixel = await decoder.GetPixelDataAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied,
                new BitmapTransform(),
                ExifOrientationMode.RespectExifOrientation,
                ColorManagementMode.DoNotColorManage);
            var pixels = pixel.DetachPixelData();
            var bucket = ColorBucket.FromBgra(pixels, (int)decoder.PixelWidth, (int)decoder.PixelHeight);
            var tmp = dest + ".tmp";
            using (var memory = new InMemoryRandomAccessStream())
            {
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, memory);
                encoder.SetPixelData(
                    BitmapPixelFormat.Bgra8,
                    BitmapAlphaMode.Premultiplied,
                    decoder.PixelWidth,
                    decoder.PixelHeight,
                    decoder.DpiX,
                    decoder.DpiY,
                    pixels);
                await encoder.FlushAsync();
                memory.Seek(0);
                using var reader = new DataReader(memory.GetInputStreamAt(0));
                await reader.LoadAsync((uint)memory.Size);
                var bytes = new byte[memory.Size];
                reader.ReadBytes(bytes);
                await File.WriteAllBytesAsync(tmp, bytes, cancellationToken);
            }

            File.Copy(tmp, dest, overwrite: true);
            File.Delete(tmp);
            return bucket;
        }
        catch
        {
            // Some containers have no poster frame; the tile still shows a video mark.
            return null;
        }
    }

    private static async Task<bool> IsStaleThumbAsync(string dest, uint orientedWidth, uint orientedHeight)
    {
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(dest);
            using var stream = await file.OpenAsync(FileAccessMode.Read);
            var decoder = await BitmapDecoder.CreateAsync(stream);
            if (orientedWidth == 0 || orientedHeight == 0 || decoder.PixelWidth == 0 || decoder.PixelHeight == 0)
            {
                return true;
            }

            var sourceLandscape = orientedWidth >= orientedHeight;
            var thumbLandscape = decoder.PixelWidth >= decoder.PixelHeight;
            return sourceLandscape != thumbLandscape;
        }
        catch
        {
            return true;
        }
    }
}
