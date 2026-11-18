using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage;

namespace Seiri.Services;

public static class TileImageFactory
{
    public static Task<ImageSource?> CreateAsync(string path, int decodeWidth, bool hardware)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            return Task.FromResult<ImageSource?>(null);
        }

        decodeWidth = Math.Clamp(decodeWidth, 64, 512);
        return UiThread.RunAsync(() => CreateOnUiAsync(path, decodeWidth, hardware));
    }

    private static async Task<ImageSource?> CreateOnUiAsync(string path, int decodeWidth, bool hardware)
    {
        try
        {
            if (hardware)
            {
                var image = new BitmapImage { DecodePixelWidth = decodeWidth };
                var storage = await StorageFile.GetFileFromPathAsync(path);
                using var winrt = await storage.OpenReadAsync();
                await image.SetSourceAsync(winrt);
                return image;
            }

            var software = await ImagingWorker.RunAsync(() => DecodeSoftwareAsync(path, decodeWidth))
                .ConfigureAwait(true);
            if (software is null)
            {
                return null;
            }

            var source = new SoftwareBitmapSource();
            await source.SetBitmapAsync(software);
            return source;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static async Task<SoftwareBitmap?> DecodeSoftwareAsync(string path, int decodeWidth)
    {
        var file = await StorageFile.GetFileFromPathAsync(path);
        using var stream = await file.OpenReadAsync();
        var decoder = await BitmapDecoder.CreateAsync(stream);
        var w = decoder.PixelWidth;
        var h = decoder.PixelHeight;
        var scale = Math.Min(1, decodeWidth / (double)Math.Max(1, w));
        var sw = Math.Max(1u, (uint)Math.Round(w * scale));
        var sh = Math.Max(1u, (uint)Math.Round(h * scale));
        return await decoder.GetSoftwareBitmapAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            new BitmapTransform
            {
                ScaledWidth = sw,
                ScaledHeight = sh,
                InterpolationMode = BitmapInterpolationMode.Fant
            },
            ExifOrientationMode.IgnoreExifOrientation,
            ColorManagementMode.DoNotColorManage);
    }
}
