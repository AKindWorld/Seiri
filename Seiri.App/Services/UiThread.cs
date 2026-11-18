using Microsoft.UI.Dispatching;

namespace Seiri.Services;

/// <summary>
/// WinUI DependencyObjects, ItemsRepeater resets, and BitmapImage must run on
/// the window dispatcher. Off-thread use fail-fasts as 0xC000027B in Microsoft.UI.Xaml.dll.
/// </summary>
internal static class UiThread
{
    public static DispatcherQueue? Queue => App.DispatcherQueue;

    public static bool HasAccess
    {
        get
        {
            var q = Queue;
            return q is null || q.HasThreadAccess;
        }
    }

    public static Task RunAsync(Action work)
    {
        var q = Queue;
        if (q is null || q.HasThreadAccess)
        {
            work();
            return Task.CompletedTask;
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!q.TryEnqueue(() =>
            {
                try
                {
                    work();
                    tcs.TrySetResult();
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            }))
        {
            tcs.TrySetException(new InvalidOperationException("UI dispatcher is unavailable."));
        }

        return tcs.Task;
    }

    public static Task RunAsync(Func<Task> work)
    {
        var q = Queue;
        if (q is null || q.HasThreadAccess)
        {
            return work();
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!q.TryEnqueue(async () =>
            {
                try
                {
                    await work().ConfigureAwait(true);
                    tcs.TrySetResult();
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            }))
        {
            tcs.TrySetException(new InvalidOperationException("UI dispatcher is unavailable."));
        }

        return tcs.Task;
    }

    public static Task<T> RunAsync<T>(Func<Task<T>> work)
    {
        var q = Queue;
        if (q is null || q.HasThreadAccess)
        {
            return work();
        }

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!q.TryEnqueue(async () =>
            {
                try
                {
                    tcs.TrySetResult(await work().ConfigureAwait(true));
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            }))
        {
            tcs.TrySetException(new InvalidOperationException("UI dispatcher is unavailable."));
        }

        return tcs.Task;
    }
}
