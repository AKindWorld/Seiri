using Seiri.Core;
using Seiri.Core.Contracts;
using Seiri.Core.Models;
using Seiri.Core.Tagging;
using Seiri.Infrastructure;

namespace Seiri.Services;

public sealed class TaggingService : IAsyncDisposable
{
    private readonly IAppHome _home;
    private readonly LibraryService _libraries;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private TaggerWorkerClient? _client;

    public TaggingService(IAppHome home, LibraryService libraries)
    {
        _home = home;
        _libraries = libraries;
    }

    public Task UnloadAsync(string id)
    {
        // Sessions live in the worker for one job; disabling a model is a no-op here.
        _ = id;
        return Task.CompletedTask;
    }

    public async Task<TaggingRunResult> RunAsync(
        IReadOnlyList<MediaItem> items,
        IReadOnlyList<ModelCatalogEntry> models,
        AppSettings settings,
        IProgress<TaggingProgress>? progress,
        CancellationToken cancellationToken,
        bool overwrite = false)
    {
        if (models.Count == 0)
        {
            throw new InvalidOperationException("Enable at least one installed model in Settings → Models.");
        }

        TaggerWorkerClient.ResolveExePath();
        progress?.Report(new TaggingProgress { Total = items.Count, Phase = "loading", CurrentFile = "Loading models…" });

        var hello = new TaggerHello
        {
            AppHome = _home.Root,
            Provider = settings.ExecutionProvider,
            MaxTags = Math.Clamp(settings.MaxTags, 1, 128),
            Models = [.. models.Select(entry =>
            {
                var preset = settings.ModelPresets.TryGetValue(entry.Id, out var p) ? p : ThresholdPreset.Balanced;
                var (general, character) = entry.Thresholds(preset);
                return new TaggerHelloModel
                {
                    Id = entry.Id,
                    Preprocess = entry.Preprocess,
                    General = general,
                    Character = character
                };
            })]
        };

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        TaggerWorkerClient? client = null;
        var restarts = 0;
        try
        {
            client = new TaggerWorkerClient();
            _client = client;
            await client.StartAsync(hello, cancellationToken).ConfigureAwait(false);
            LogProvider(settings.ExecutionProvider, client.Models);

            var tagged = 0;
            var failed = 0;
            var skipped = 0;
            var done = 0;

            foreach (var item in items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report(new TaggingProgress
                {
                    Done = done,
                    Total = items.Count,
                    CurrentFile = item.FileName,
                    Tagged = tagged,
                    Failed = failed,
                    Skipped = skipped,
                    Phase = "tagging"
                });

                if (item.Kind != MediaKind.Image)
                {
                    skipped++;
                    done++;
                    continue;
                }

                var sidecarRel = item.SidecarRel ?? SidecarFormat.SidecarRelative(item.RelPath);
                var sidecarPath = GeneratedLayout.ToFullPath(item.LibraryRoot, sidecarRel);
                if (!overwrite && item.TagCount == 0 && File.Exists(sidecarPath) && item.TagError is null)
                {
                    skipped++;
                    done++;
                    continue;
                }

                var retried = false;
                while (true)
                {
                    var outcome = await TagItemAsync(
                        client,
                        item,
                        settings,
                        items.Count,
                        done,
                        cancellationToken).ConfigureAwait(false);
                    if (outcome == ItemOutcome.Tagged)
                    {
                        tagged++;
                        break;
                    }

                    if (outcome == ItemOutcome.Failed)
                    {
                        failed++;
                        break;
                    }

                    restarts++;
                    if (restarts > TaggerWorkerClient.MaxRestartsPerJob)
                    {
                        throw new InvalidOperationException(
                            "Tagger worker crashed repeatedly. Tagging stopped.");
                    }

                    AppLog.Write($"Restarting tagger worker ({restarts}/{TaggerWorkerClient.MaxRestartsPerJob}).");
                    await client.RestartAsync(cancellationToken).ConfigureAwait(false);
                    LogProvider(settings.ExecutionProvider, client.Models);
                    if (retried)
                    {
                        failed++;
                        break;
                    }

                    retried = true;
                }

                done++;
            }

            progress?.Report(new TaggingProgress
            {
                Done = done,
                Total = items.Count,
                CurrentFile = string.Empty,
                Tagged = tagged,
                Failed = failed,
                Skipped = skipped,
                Phase = "done"
            });

            return new TaggingRunResult { Tagged = tagged, Failed = failed, Skipped = skipped, Total = items.Count };
        }
        finally
        {
            try
            {
                await _libraries.RecalcUseCountsAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                AppLog.Error("recalc use counts after tagging", ex);
            }

            _client = null;
            if (client is not null)
            {
                await client.DisposeAsync().ConfigureAwait(false);
            }

            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _gate.WaitAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            var client = _client;
            _client = null;
            if (client is not null)
            {
                await client.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
            _gate.Dispose();
        }
    }

    private async Task<ItemOutcome> TagItemAsync(
        TaggerWorkerClient client,
        MediaItem item,
        AppSettings settings,
        int total,
        int done,
        CancellationToken cancellationToken)
    {
        try
        {
            AppLog.Heartbeat($"tag {done + 1}/{total} {item.FileName}");
            var ok = await client.TagAsync(
                item.FullPath,
                item.FullPath,
                decoded => AppLog.Heartbeat($"decoded {item.FileName} {decoded.Width}x{decoded.Height}"),
                cancellationToken).ConfigureAwait(false);

            await _libraries.ApplyAutoTagsAsync(item, ok.Tags, ok.Rating?.Name, settings, cancellationToken)
                .ConfigureAwait(false);
            AppLog.Heartbeat($"tagged {item.FileName}");
            return ItemOutcome.Tagged;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (TaggerWorkerCrashException ex)
        {
            AppLog.Error($"tag worker crash {item.FullPath}", ex);
            await TryMarkFailedAsync(item, ex.Message, cancellationToken).ConfigureAwait(false);
            return ItemOutcome.RestartAndRetry;
        }
        catch (TaggerFailException ex)
        {
            AppLog.Error($"tag {item.FullPath}", ex);
            await TryMarkFailedAsync(item, ex.Message, cancellationToken).ConfigureAwait(false);
            return ex.Retryable ? ItemOutcome.RestartAndRetry : ItemOutcome.Failed;
        }
        catch (Exception ex)
        {
            AppLog.Error($"tag {item.FullPath}", ex);
            await TryMarkFailedAsync(item, ex.Message, cancellationToken).ConfigureAwait(false);
            return ItemOutcome.Failed;
        }
    }

    private async Task TryMarkFailedAsync(MediaItem item, string message, CancellationToken cancellationToken)
    {
        try
        {
            await _libraries.SetTagErrorAsync(item, message, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception markEx)
        {
            AppLog.Error($"tag error mark {item.FileName}", markEx);
        }
    }

    private static void LogProvider(string requested, IReadOnlyList<TaggerReadyModel> models)
    {
        var wantDml = ExecutionProviders.WantsDirectMl(requested);
        if (wantDml && models.Any(m => !m.Provider.Equals("DirectML", StringComparison.OrdinalIgnoreCase)))
        {
            AppLog.Write("GPU requested but at least one tagger is on CPU (DirectML failed to load).");
        }
        else if (wantDml)
        {
            AppLog.Write($"Tagging on DirectML with {models.Count} model(s).");
        }
    }

    private enum ItemOutcome
    {
        Tagged,
        Failed,
        RestartAndRetry
    }
}
