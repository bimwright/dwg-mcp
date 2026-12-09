using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;

namespace Bimwright.Dwg.Server
{
    /// <summary>
    /// Carries the active MCP task identity and host-dispatch state across the background execution
    /// created by <c>WithTasks</c> (SEP-2663), binding <c>taskId</c> 1:1 to <see cref="PluginClient"/>'s
    /// wire <c>requestId</c>.
    /// </summary>
    internal sealed class DwgTaskContext
    {
        private static readonly AsyncLocal<DwgTaskContext> Slot = new AsyncLocal<DwgTaskContext>();

        internal static DwgTaskContext Current
        {
            get => Slot.Value;
            set => Slot.Value = value;
        }

        internal string TaskId { get; }
        internal DwgTaskStore Store { get; }
        internal DateTimeOffset DeadlineUtc { get; }
        internal CancellationToken PreDispatchCancellationToken { get; }
        internal volatile bool DispatchedToHost;

        internal DwgTaskContext(string taskId, DwgTaskStore store, DateTimeOffset deadlineUtc, CancellationToken preDispatchCancellationToken)
        {
            TaskId = taskId;
            Store = store;
            DeadlineUtc = deadlineUtc;
            PreDispatchCancellationToken = preDispatchCancellationToken;
        }

        internal bool IsPreDispatchCancelled => PreDispatchCancellationToken.IsCancellationRequested;

        internal void ThrowIfPreDispatchCancelled()
        {
            if (IsPreDispatchCancelled)
                throw new OperationCanceledException("Task cancelled before dispatch to AutoCAD.", PreDispatchCancellationToken);
        }

        internal bool TryMarkDispatched(string command, CancellationToken ct)
        {
            if (!Store.TryMarkDispatched(TaskId, command, ct))
                return false;
            DispatchedToHost = true;
            return true;
        }
    }

    /// <summary>
    /// <see cref="IMcpTaskStore"/> for AutoCAD MCP Tasks (BW-MCP-UPGRADE-001: TASK-OPT-IN, TASK-ON-OPERATION,
    /// TASK-CANCEL-HONEST / FC-BUSY-04, TASK-TIMING). Binds each MCP task 1:1 to <see cref="PluginClient"/>'s
    /// wire request ID, keeps <c>Working</c> tasks alive while AutoCAD executes on its Idle main thread,
    /// refuses to claim <c>Cancelled</c> after wire dispatch, and retains completed results for at least 1 hour.
    /// </summary>
    internal sealed class DwgTaskStore : IMcpTaskStore
    {
        // TASK-TIMING: Claude Code recommends keeping task results >= 1h and polling 10-30s for >1m work.
        internal static readonly TimeSpan RecommendedTimeToLive = TimeSpan.FromHours(1);
        internal const long RecommendedPollIntervalMs = 10_000;

        private static readonly long SweepIntervalTicks = TimeSpan.FromSeconds(30).Ticks;

        private sealed class TaskRecord
        {
            public readonly object Sync = new object();
            public readonly CancellationTokenSource PreDispatchCts = new CancellationTokenSource();
            public McpTaskInfo Info;
            public bool DispatchedToHost;
            public bool CancelRequestedAfterDispatch;
        }

        private readonly ConcurrentDictionary<string, TaskRecord> _tasks = new ConcurrentDictionary<string, TaskRecord>(StringComparer.Ordinal);
        private readonly TimeSpan? _defaultTimeToLive;
        private readonly long _defaultPollIntervalMs;
        private readonly Func<DateTimeOffset> _utcNow;
        private long _lastSweepTicks;

        public event Action<InputResponseReceivedEventArgs> InputResponseReceived;

        internal DwgTaskStore(
            TimeSpan? timeToLive = null,
            long pollIntervalMs = RecommendedPollIntervalMs,
            Func<DateTimeOffset> utcNow = null)
        {
            if (pollIntervalMs <= 0)
                throw new ArgumentOutOfRangeException(nameof(pollIntervalMs), "Poll interval must be positive.");
            _defaultTimeToLive = timeToLive ?? RecommendedTimeToLive;
            _defaultPollIntervalMs = pollIntervalMs;
            _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
            _lastSweepTicks = _utcNow().UtcTicks;
        }

        // Must stay synchronous (no async/await) so setting DwgTaskContext.Current mutates the caller's
        // ExecutionContext in RunAsTaskAsync before Task.Run captures it for ExecuteTaskAsync.
        public Task<McpTaskInfo> CreateTaskAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var now = _utcNow();
            SweepExpired(now);

            var taskId = Guid.NewGuid().ToString("N");
            var info = new McpTaskInfo(
                taskId,
                McpTaskStatus.Working,
                now,
                now,
                _defaultTimeToLive,
                _defaultPollIntervalMs,
                $"Starting in gateway (requestId={taskId}), not yet dispatched to AutoCAD.");

            var record = new TaskRecord { Info = info };
            _tasks[taskId] = record;
            var deadline = _defaultTimeToLive is { } ttl && ttl > TimeSpan.Zero ? now + ttl : now + RecommendedTimeToLive;
            DwgTaskContext.Current = new DwgTaskContext(taskId, this, deadline, record.PreDispatchCts.Token);
            McpFeatureLogging.LogTaskCreate(taskId);

            return Task.FromResult(info);
        }

        internal bool TryMarkDispatched(string taskId, string command, CancellationToken ct)
        {
            if (ct.IsCancellationRequested || !_tasks.TryGetValue(taskId, out var record))
                return false;

            var wireCommand = StripDwgPrefix(command);
            var isReadOnly = ReadOnlyPolicy.IsReadOnlyCommand(wireCommand);
            lock (record.Sync)
            {
                if (IsTerminal(record.Info.Status)
                    || record.CancelRequestedAfterDispatch
                    || record.PreDispatchCts.IsCancellationRequested
                    || ct.IsCancellationRequested)
                    return false;

                record.DispatchedToHost = true;
                record.Info = record.Info with
                {
                    LastUpdatedAt = _utcNow(),
                    StatusMessage = isReadOnly
                        ? $"Running in AutoCAD (requestId={taskId}). Read-only task; ends if this stdio server exits."
                        : $"Running in AutoCAD (requestId={taskId}). Tasks on stdio end if this server exits; check dwg_health and the drawing or output files before retrying."
                };
                McpFeatureLogging.LogTaskDispatch(taskId, wireCommand, isReadOnly);
                return true;
            }
        }

        public Task<McpTaskInfo> GetTaskAsync(string taskId, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(taskId))
                return Task.FromResult<McpTaskInfo>(null);

            var now = _utcNow();
            if (_tasks.TryGetValue(taskId, out var record))
            {
                lock (record.Sync)
                {
                    if (IsExpired(record.Info, now))
                    {
                        if (_tasks.TryRemove(taskId, out var removed))
                            removed.PreDispatchCts.Dispose();
                        McpFeatureLogging.LogTaskGet(taskId, "expired", "memory");
                        return Task.FromResult<McpTaskInfo>(null);
                    }

                    McpFeatureLogging.LogTaskGet(taskId, FormatStatus(record.Info.Status), "memory");
                    return Task.FromResult(record.Info);
                }
            }

            McpFeatureLogging.LogTaskGet(taskId, "missing", "missing");
            return Task.FromResult<McpTaskInfo>(null);
        }

        public Task SetCompletedAsync(string taskId, JsonElement result, CancellationToken cancellationToken = default)
        {
            if (!_tasks.TryGetValue(taskId, out var record))
                throw new InvalidOperationException($"Task '{taskId}' not found.");

            var isError = IsToolErrorResult(result);
            lock (record.Sync)
            {
                if (IsTerminal(record.Info.Status))
                    return Task.CompletedTask;

                var afterCancel = record.CancelRequestedAfterDispatch;
                string message;
                if (afterCancel)
                {
                    message = isError
                        ? $"Completed with error after cancellation was requested (requestId={taskId}). AutoCAD could not stop the in-progress command; inspect this result, call dwg_health, and verify the drawing or output files before retrying."
                        : $"Completed after cancellation was requested (requestId={taskId}). AutoCAD could not stop the in-progress command; inspect this result, call dwg_health, and verify the drawing or output files before retrying.";
                }
                else
                {
                    message = isError
                        ? $"Completed with error (requestId={taskId}); inspect this result before retrying."
                        : $"Completed (requestId={taskId}).";
                }

                record.Info = record.Info with
                {
                    Status = McpTaskStatus.Completed,
                    Result = result,
                    StatusMessage = message,
                    LastUpdatedAt = _utcNow(),
                };
                McpFeatureLogging.LogTaskComplete(taskId, isError, afterCancel);
            }

            return Task.CompletedTask;
        }

        public Task SetFailedAsync(string taskId, JsonElement error, CancellationToken cancellationToken = default)
        {
            if (!_tasks.TryGetValue(taskId, out var record))
                throw new InvalidOperationException($"Task '{taskId}' not found.");

            lock (record.Sync)
            {
                if (IsTerminal(record.Info.Status))
                    return Task.CompletedTask;

                var afterCancel = record.CancelRequestedAfterDispatch;
                var message = afterCancel
                    ? $"Failed after cancellation was requested (requestId={taskId}); call dwg_health and inspect the drawing or output files before retrying."
                    : record.Info.StatusMessage;

                record.Info = record.Info with
                {
                    Status = McpTaskStatus.Failed,
                    Error = error,
                    StatusMessage = message,
                    LastUpdatedAt = _utcNow(),
                };
                McpFeatureLogging.LogTaskFail(taskId, afterCancel);
            }

            return Task.CompletedTask;
        }

        public Task<bool> SetCancelledAsync(string taskId, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(taskId))
                return Task.FromResult(false);

            if (!_tasks.TryGetValue(taskId, out var record))
            {
                McpFeatureLogging.LogTaskCancel(taskId, "missing");
                return Task.FromResult(false);
            }

            lock (record.Sync)
            {
                if (IsTerminal(record.Info.Status))
                {
                    McpFeatureLogging.LogTaskCancel(taskId, "terminal");
                    return Task.FromResult(false);
                }

                // TASK-CANCEL-HONEST (FC-BUSY-04): once written to the AutoCAD plugin, the Idle/main-thread
                // command cannot be aborted mid-flight. Keep Working with an honest warning rather than claiming Cancelled.
                if (record.DispatchedToHost)
                {
                    record.CancelRequestedAfterDispatch = true;
                    record.Info = record.Info with
                    {
                        StatusMessage = $"Cancellation requested after dispatch to AutoCAD (requestId={taskId}). AutoCAD cannot abort an in-progress command; it may still be running or have modified the drawing or files. Wait for the final outcome, call dwg_health, and inspect the drawing or output files before retrying.",
                        LastUpdatedAt = _utcNow(),
                    };
                    McpFeatureLogging.LogTaskCancel(taskId, "post_dispatch");
                    return Task.FromResult(false);
                }

                record.Info = record.Info with
                {
                    Status = McpTaskStatus.Cancelled,
                    StatusMessage = $"Cancelled before dispatch to AutoCAD (requestId={taskId}); nothing was sent to AutoCAD.",
                    LastUpdatedAt = _utcNow(),
                };
                try { record.PreDispatchCts.Cancel(); } catch (ObjectDisposedException) { }
                McpFeatureLogging.LogTaskCancel(taskId, "pre_dispatch");
                return Task.FromResult(true);
            }
        }

        public Task ResolveInputRequestsAsync(
            string taskId,
            IDictionary<string, InputResponse> inputResponses,
            CancellationToken cancellationToken = default)
        {
            if (!_tasks.TryGetValue(taskId, out var record))
                throw new InvalidOperationException($"Task '{taskId}' not found.");

            var resolved = new List<InputResponseReceivedEventArgs>();
            lock (record.Sync)
            {
                if (!IsTerminal(record.Info.Status) && record.Info.InputRequests is { Count: > 0 } currentRequests && inputResponses != null)
                {
                    var remaining = currentRequests.ToImmutableDictionary();
                    foreach (var kvp in inputResponses)
                    {
                        if (remaining.ContainsKey(kvp.Key))
                        {
                            remaining = remaining.Remove(kvp.Key);
                            resolved.Add(new InputResponseReceivedEventArgs
                            {
                                TaskId = taskId,
                                RequestId = kvp.Key,
                                Response = kvp.Value,
                            });
                        }
                    }

                    record.Info = record.Info with
                    {
                        InputRequests = remaining,
                        Status = remaining.Count == 0 ? McpTaskStatus.Working : McpTaskStatus.InputRequired,
                        LastUpdatedAt = _utcNow(),
                    };
                }
            }

            foreach (var args in resolved)
                InputResponseReceived?.Invoke(args);

            return Task.CompletedTask;
        }

        public Task SetInputRequestsAsync(
            string taskId,
            IDictionary<string, InputRequest> inputRequests,
            CancellationToken cancellationToken = default)
        {
            if (!_tasks.TryGetValue(taskId, out var record))
                throw new InvalidOperationException($"Task '{taskId}' not found.");

            lock (record.Sync)
            {
                if (IsTerminal(record.Info.Status))
                    return Task.CompletedTask;

                var merged = record.Info.InputRequests?.ToImmutableDictionary() ?? ImmutableDictionary<string, InputRequest>.Empty;
                if (inputRequests != null)
                {
                    foreach (var kvp in inputRequests)
                        merged = merged.SetItem(kvp.Key, kvp.Value);
                }

                record.Info = record.Info with
                {
                    InputRequests = merged,
                    Status = McpTaskStatus.InputRequired,
                    LastUpdatedAt = _utcNow(),
                };
            }

            return Task.CompletedTask;
        }

        internal static bool IsExpired(McpTaskInfo info, DateTimeOffset now)
            => IsTerminal(info.Status)
                && info.TimeToLive is { } ttl
                && now - info.LastUpdatedAt > ttl;

        internal void SweepExpired(DateTimeOffset now)
        {
            var last = Volatile.Read(ref _lastSweepTicks);
            if (now.UtcTicks - last < SweepIntervalTicks)
                return;
            if (Interlocked.CompareExchange(ref _lastSweepTicks, now.UtcTicks, last) != last)
                return;

            foreach (var kvp in _tasks)
            {
                var expired = false;
                lock (kvp.Value.Sync)
                    expired = IsExpired(kvp.Value.Info, now);
                if (expired && _tasks.TryRemove(kvp.Key, out var removed))
                    removed.PreDispatchCts.Dispose();
            }
        }

        private static bool IsTerminal(McpTaskStatus status)
            => status is McpTaskStatus.Completed or McpTaskStatus.Failed or McpTaskStatus.Cancelled;

        private static string StripDwgPrefix(string command)
            => !string.IsNullOrEmpty(command) && command.StartsWith("dwg_", StringComparison.Ordinal)
                ? command.Substring("dwg_".Length)
                : command ?? "";

        private static bool IsToolErrorResult(JsonElement result)
        {
            if (result.ValueKind != JsonValueKind.Object)
                return false;
            if (result.TryGetProperty("isError", out var isErrorProp) && isErrorProp.ValueKind == JsonValueKind.True)
                return true;
            if (result.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array && content.GetArrayLength() > 0)
            {
                var first = content[0];
                if (first.ValueKind == JsonValueKind.Object
                    && first.TryGetProperty("text", out var textProp)
                    && textProp.ValueKind == JsonValueKind.String)
                {
                    var text = textProp.GetString();
                    if (!string.IsNullOrWhiteSpace(text) && text.TrimStart().StartsWith("{", StringComparison.Ordinal))
                    {
                        try
                        {
                            using var doc = JsonDocument.Parse(text);
                            if (doc.RootElement.TryGetProperty("ok", out var okProp) && okProp.ValueKind == JsonValueKind.False)
                                return true;
                        }
                        catch (JsonException) { }
                    }
                }
            }
            return false;
        }

        private static string FormatStatus(McpTaskStatus status) => status switch
        {
            McpTaskStatus.Working => "working",
            McpTaskStatus.Completed => "completed",
            McpTaskStatus.Failed => "failed",
            McpTaskStatus.Cancelled => "cancelled",
            McpTaskStatus.InputRequired => "input_required",
            _ => "unknown",
        };
    }
}
