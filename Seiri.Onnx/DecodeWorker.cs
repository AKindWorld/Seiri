using System.Collections.Concurrent;

namespace Seiri.Onnx;

/// <summary>
/// GDI+ Bitmap is not safe on random MTA thread-pool threads.
/// Tagging / CLIP pixel loads run here (STA). Not used for thumbs or tiles.
/// </summary>
public static class DecodeWorker
{
    private static readonly BlockingCollection<Action> Queue = new();

    static DecodeWorker()
    {
        var thread = new Thread(Loop)
        {
            IsBackground = true,
            Name = "Seiri.Decode"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    public static bool HasAccess =>
        string.Equals(Thread.CurrentThread.Name, "Seiri.Decode", StringComparison.Ordinal);

    public static Task<T> RunAsync<T>(Func<T> work, CancellationToken cancellationToken)
    {
        if (HasAccess)
        {
            try
            {
                return Task.FromResult(work());
            }
            catch (Exception ex)
            {
                return Task.FromException<T>(ex);
            }
        }

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            Queue.Add(() =>
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    tcs.TrySetCanceled(cancellationToken);
                    return;
                }

                try
                {
                    tcs.TrySetResult(work());
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            }, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            tcs.TrySetCanceled(cancellationToken);
        }
        catch (Exception ex)
        {
            tcs.TrySetException(ex);
        }

        return tcs.Task;
    }

    private static void Loop()
    {
        foreach (var work in Queue.GetConsumingEnumerable())
        {
            try
            {
                work();
            }
            catch
            {
            }
        }
    }
}
