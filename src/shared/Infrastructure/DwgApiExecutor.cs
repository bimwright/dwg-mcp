using System;
using System.Threading;
using System.Threading.Tasks;

namespace Bimwright.Dwg.Plugin
{
    public static class DwgApiExecutor
    {
        private static readonly object Gate = new object();
        private static Task _tail = Task.CompletedTask;
        internal const int MaxPendingRequests = 16;
        internal const string QueueFullCode = "QUEUE_FULL";
        internal const string QueueFullMessage = QueueFullCode + ": AutoCAD request queue is full (16 pending); command was not started. Retry after earlier requests finish.";
        private static int _pendingRequests;

        public static T Invoke<T>(Func<T> work)
        {
            return Invoke(work, CancellationToken.None);
        }

        public static T Invoke<T>(Func<T> work, CancellationToken cancellationToken)
        {
            return InvokeAsync(work, cancellationToken).GetAwaiter().GetResult();
        }

        public static Task<T> InvokeAsync<T>(Func<T> work)
        {
            return InvokeAsync(work, CancellationToken.None);
        }

        public static Task<T> InvokeAsync<T>(Func<T> work, CancellationToken cancellationToken)
        {
            if (work == null)
            {
                throw new ArgumentNullException(nameof(work));
            }

            return InvokeAsync(() => Task.FromResult(work()), cancellationToken);
        }

        public static Task<T> InvokeAsync<T>(Func<Task<T>> work)
        {
            return InvokeAsync(work, CancellationToken.None);
        }

        public static Task<T> InvokeAsync<T>(Func<Task<T>> work, CancellationToken cancellationToken)
        {
            if (work == null)
            {
                throw new ArgumentNullException(nameof(work));
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromCanceled<T>(cancellationToken);
            }

            if (Interlocked.Increment(ref _pendingRequests) > MaxPendingRequests)
            {
                Interlocked.Decrement(ref _pendingRequests);
                return Task.FromException<T>(new InvalidOperationException(QueueFullMessage));
            }
            var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            var nextTail = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task predecessor;
            lock (Gate)
            {
                predecessor = _tail;
                _tail = nextTail.Task;
            }

            _ = RunAfter(predecessor, work, completion, nextTail, cancellationToken);
            return completion.Task;
        }

        private static async Task RunAfter<T>(
            Task predecessor,
            Func<Task<T>> work,
            TaskCompletionSource<T> completion,
            TaskCompletionSource<bool> nextTail,
            CancellationToken cancellationToken)
        {
            int state = 0; // 0 = queued, 1 = started, 2 = canceled before start
            int decremented = 0;
            Action releaseSlot = () =>
            {
                if (Interlocked.Exchange(ref decremented, 1) == 0)
                    Interlocked.Decrement(ref _pendingRequests);
            };

            CancellationTokenRegistration registration = default;
            try
            {
                if (cancellationToken.CanBeCanceled)
                {
                    registration = cancellationToken.Register(() =>
                    {
                        if (Interlocked.CompareExchange(ref state, 2, 0) == 0)
                        {
                            releaseSlot();
                            completion.TrySetCanceled(cancellationToken);
                        }
                    });
                }

                try
                {
                    await predecessor.ConfigureAwait(false);
                }
                catch
                {
                    // Earlier queued failures are reported to their callers and must not block the queue.
                }

                if (cancellationToken.IsCancellationRequested && Interlocked.CompareExchange(ref state, 2, 0) == 0)
                {
                    releaseSlot();
                    completion.TrySetCanceled(cancellationToken);
                    return;
                }

                if (Interlocked.CompareExchange(ref state, 1, 0) != 0)
                {
                    return;
                }

                var result = await work().ConfigureAwait(false);
                completion.TrySetResult(result);
            }
            catch (OperationCanceledException ex)
            {
                completion.TrySetCanceled(ex.CancellationToken.CanBeCanceled ? ex.CancellationToken : cancellationToken);
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
            }
            finally
            {
                registration.Dispose();
                releaseSlot();
                nextTail.TrySetResult(true);
            }
        }
    }
}
