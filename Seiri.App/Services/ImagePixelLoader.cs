using Seiri.Core.Models;
using Seiri.Onnx;

namespace Seiri.Services;

public static class ImagePixelLoader
{
    public static Task<TaggerImage> LoadAsync(string path, CancellationToken cancellationToken = default) =>
        DecodeWorker.RunAsync(() => Load(path, maxEdge: 0), cancellationToken);

    public static Task<TaggerImage> LoadScaledAsync(
        string path,
        uint maxEdge = 448,
        CancellationToken cancellationToken = default) =>
        DecodeWorker.RunAsync(() => Load(path, (int)maxEdge), cancellationToken);

    /// <summary>
    /// GDI+ software decode first (shared with the tagger worker). WinRT
    /// BitmapDecoder can use the GPU and TDRs when DirectML is tagging on
    /// the same adapter — CLIP in this process still falls back to it.
    /// </summary>
    private static TaggerImage Load(string path, int maxEdge)
    {
        try
        {
            return CpuImageLoader.LoadGdi(path, maxEdge);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not InvalidDataException)
        {
            return LoadWinRt(path, maxEdge);
        }
    }

    private static TaggerImage LoadWinRt(string path, int maxEdge)
    {
        return ImagingWorker.RunAsync(async () =>
        {
            using var stream = await Windows.Storage.Streams.FileRandomAccessStream.OpenAsync(
                path, Windows.Storage.FileAccessMode.Read);
            var decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(stream);
            var sourceW = decoder.OrientedPixelWidth;
            var sourceH = decoder.OrientedPixelHeight;
            if (sourceW == 0 || sourceH == 0)
            {
                sourceW = decoder.PixelWidth;
                sourceH = decoder.PixelHeight;
            }

            uint width = sourceW;
            uint height = sourceH;
            var transform = new Windows.Graphics.Imaging.BitmapTransform();
            if (maxEdge > 0)
            {
                var factor = Math.Min(1.0, maxEdge / (double)Math.Max(sourceW, sourceH));
                width = Math.Max(1u, (uint)Math.Round(sourceW * factor));
                height = Math.Max(1u, (uint)Math.Round(sourceH * factor));
                transform.ScaledWidth = width;
                transform.ScaledHeight = height;
                transform.InterpolationMode = Windows.Graphics.Imaging.BitmapInterpolationMode.Fant;
            }

            var pixel = await decoder.GetPixelDataAsync(
                Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
                Windows.Graphics.Imaging.BitmapAlphaMode.Straight,
                transform,
                Windows.Graphics.Imaging.ExifOrientationMode.RespectExifOrientation,
                Windows.Graphics.Imaging.ColorManagementMode.DoNotColorManage);
            var bgra = pixel.DetachPixelData();
            var w = (int)width;
            var h = (int)height;
            if (w <= 0 || h <= 0 || bgra.Length < w * h * 4)
            {
                throw new InvalidDataException($"Could not decode '{path}'.");
            }

            return new TaggerImage { Bgra = bgra, Width = w, Height = h };
        }).GetAwaiter().GetResult();
    }
}
