using System.Collections.Concurrent;
using Seiri.Core;
using Seiri.Core.Models;
using Seiri.Infrastructure;

namespace Seiri.Services;

public sealed class ThumbnailQueue
{
    private readonly ThumbnailGenerator _generator;
    private readonly LibraryService _libraries;
    private readonly SemaphoreSlim _gate = new(4, 4);
    private int _pauseHeavy;
    private int _thumbGeneration;
    private ConcurrentDictionary<string, byte> _thumbBacklog = new(StringComparer.OrdinalIgnoreCase);

    public event Action<MediaItem, int, int>? DimensionsChanged;

    public event Action? ThumbBacklogCompleted;

    public ThumbnailQueue(ThumbnailGenerator generator, LibraryService libraries)
    {
        _generator = generator;
        _libraries = libraries;
    }

    public void PauseHeavyWork() => Interlocked.Increment(ref _pauseHeavy);

    public void ResumeHeavyWork() => Interlocked.Decrement(ref _pauseHeavy);

    public void TrackBacklog(IEnumerable<MediaItem> items)
    {
        var next = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            next.TryAdd(ThumbKey(item), 0);
        }

        _thumbBacklog = next;
        Interlocked.Increment(ref _thumbGeneration);
    }

    public void DropRoot(string root)
    {
        var prefix = root + "\n";
        foreach (var key in _thumbBacklog.Keys)
        {
            if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                _thumbBacklog.TryRemove(key, out _);
            }
        }

        Interlocked.Increment(ref _thumbGeneration);
    }

    public async Task EnsureAsync(MediaItem item, CancellationToken cancellationToken = default)
    {
        var generation = Volatile.Read(ref _thumbGeneration);
        var key = ThumbKey(item);
        var acquired = false;
        try
        {
            var dest = item.ThumbFullPath;
            var source = item.FullPath;
            var thumbReady = ThumbExists(dest);
            var sourceNewer = thumbReady && SourceNewer(source, dest);

            if (item.Kind == MediaKind.Image)
            {
                var size = ImageDimensions.TryRead(source);
                if (size is { } dims && (item.Width != dims.Width || item.Height != dims.Height))
                {
                    await _libraries.SetDimensionsAsync(item, dims.Width, dims.Height, cancellationToken)
                        .ConfigureAwait(false);
                    await UiThread.RunAsync(() =>
                    {
                        item.Width = dims.Width;
                        item.Height = dims.Height;
                        DimensionsChanged?.Invoke(item, dims.Width, dims.Height);
                    }).ConfigureAwait(true);
                }
            }

            if (thumbReady && !sourceNewer && !string.IsNullOrEmpty(item.ColorBucket))
            {
                return;
            }

            if (Volatile.Read(ref _pauseHeavy) > 0)
            {
                return;
            }

            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            acquired = true;
            dest = item.ThumbFullPath;
            thumbReady = ThumbExists(dest);
            sourceNewer = thumbReady && SourceNewer(source, dest);
            if (thumbReady && !sourceNewer && !string.IsNullOrEmpty(item.ColorBucket))
            {
                return;
            }

            string? bucket;
            if (thumbReady && !sourceNewer && string.IsNullOrEmpty(item.ColorBucket))
            {
                bucket = await ThumbnailGenerator.ColorFromFileAsync(dest!).ConfigureAwait(false);
            }
            else
            {
                bucket = await _generator.GenerateAsync(item.LibraryRoot, item.RelPath, cancellationToken)
                    .ConfigureAwait(false);
            }

            if (!string.IsNullOrEmpty(bucket))
            {
                await _libraries.SetColorBucketAsync(item, bucket, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLog.Error($"thumb queue {item.FileName}", ex);
        }
        finally
        {
            if (acquired)
            {
                _gate.Release();
            }

            CompleteBacklog(generation, key);
        }
    }

    private void CompleteBacklog(int generation, string key)
    {
        if (generation != Volatile.Read(ref _thumbGeneration))
        {
            return;
        }

        if (_thumbBacklog.TryRemove(key, out _))
        {
            ThumbBacklogCompleted?.Invoke();
        }
    }

    private static bool ThumbExists(string? dest) =>
        !string.IsNullOrEmpty(dest) && File.Exists(dest) && new FileInfo(dest).Length > 0;

    private static bool SourceNewer(string source, string? dest) =>
        File.Exists(source)
        && dest is not null
        && File.GetLastWriteTimeUtc(source) > File.GetLastWriteTimeUtc(dest);

    private static string ThumbKey(MediaItem item) => item.LibraryRoot + "\n" + item.RelPath;
}
