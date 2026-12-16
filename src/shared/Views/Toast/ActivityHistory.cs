using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Bimwright.Dwg.Plugin.Localization;
using Bimwright.Dwg.Plugin.Presentation.History;
using Bimwright.Dwg.Plugin.ToolCatalog;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Bimwright.Dwg.Plugin.Views.Toast
{
    /// <summary>Bounded sanitized in-memory UI history. No code bodies or disk writer.</summary>
    public sealed class ActivityHistory
    {
        public const int DefaultCapacity = 1000;
        private readonly object _gate = new object();
        private readonly Queue<ActivityHistoryEntry> _entries = new Queue<ActivityHistoryEntry>();
        private readonly int _capacity;
        private long _lastIndex;
        private long _version;

        public ActivityHistory(int capacity = DefaultCapacity)
        {
            if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
            _capacity = capacity;
        }

        public long Version { get { lock (_gate) return _version; } }

        public void Record(McpToastViewModel outcome, JToken parameters = null, string resultJson = null, string error = null, string description = null)
        {
            if (outcome == null) throw new ArgumentNullException(nameof(outcome));
            lock (_gate)
            {
                _entries.Enqueue(new ActivityHistoryEntry(++_lastIndex, outcome, parameters, resultJson, error, description));
                while (_entries.Count > _capacity) _entries.Dequeue();
                _version++;
            }
        }

        public ActivityHistoryEntry[] Snapshot()
        {
            lock (_gate) return _entries.Reverse().ToArray();
        }

        public void Clear()
        {
            lock (_gate)
            {
                _entries.Clear();
                _lastIndex = 0;
                _version++;
            }
        }
    }

    public sealed class ActivityHistoryEntry
    {
        internal ActivityHistoryEntry(long index, McpToastViewModel outcome, JToken parameters, string resultJson, string error, string description)
        {
            Index = index;
            Timestamp = DateTimeOffset.Now;
            var code = ActivityHistoryDetails.MayEchoCode(outcome.CommandName, parameters);
            var body = code ? L.T(outcome.Success ? "history.codeCompleted" : "history.codeFailed") : ActivityHistoryDetails.Text(outcome.Body);
            CommandName = string.IsNullOrWhiteSpace(outcome.CommandName) ? string.Empty : ToolActivityClassifier.Normalize(outcome.CommandName);
            ToolName = Clip(ActivityHistoryDetails.Text(outcome.Title), 160);
            Summary = Clip(body, 240);
            Success = outcome.Success;
            Kind = outcome.Kind;
            DurationMs = Math.Max(0, outcome.DurationMs);
            ToolDescription = string.IsNullOrWhiteSpace(description) ? string.Empty : ActivityHistoryDetails.Text(description);
            What = ActivityHistoryDetails.Text(ToolName + " · " + KindLabel + " · " + StatusLabel + " · "
                + L.T("history.duration", ("duration", DurationMs)) + "\n\n" + body + "\n\n" + description);

            Input = ActivityHistoryDetails.Json(parameters, out var inputTruncated);
            InputTruncated = inputTruncated;
            InputBytes = parameters == null || parameters.Type == JTokenType.Null
                ? 0
                : Encoding.UTF8.GetByteCount(JsonConvert.SerializeObject(parameters, Formatting.None));

            if (code)
            {
                Output = ActivityHistoryDetails.CodeOutputOmitted;
                ErrorMessage = outcome.Success ? null : ActivityHistoryDetails.CodeOutputOmitted;
                OutputBytes = Encoding.UTF8.GetByteCount(Output);
                OutputTruncated = false;
                OutputSpilled = false;
                SpillPath = null;
            }
            else if (outcome.Success)
            {
                Output = ActivityHistoryDetails.Result(resultJson, out var outputTruncated);
                ErrorMessage = null;
                if (ActivityCodeFormatter.TryExtractRawSpillMetadata(resultJson, out var safeSpillPath, out var originalBytes))
                {
                    OutputSpilled = true;
                    SpillPath = safeSpillPath;
                    OutputBytes = originalBytes ?? Encoding.UTF8.GetByteCount(resultJson ?? string.Empty);
                    OutputTruncated = false;
                }
                else
                {
                    OutputSpilled = false;
                    SpillPath = null;
                    OutputTruncated = outputTruncated;
                    OutputBytes = Encoding.UTF8.GetByteCount(resultJson ?? string.Empty);
                }
            }
            else
            {
                var rawError = error ?? outcome.Summary;
                var sanitizedError = ActivityHistoryDetails.Text(rawError);
                Output = sanitizedError;
                ErrorMessage = string.IsNullOrEmpty(sanitizedError) ? null : sanitizedError;
                OutputBytes = Encoding.UTF8.GetByteCount(rawError ?? string.Empty);
                OutputTruncated = Output.EndsWith("[omitted: session detail limit]", StringComparison.Ordinal);
                OutputSpilled = false;
                SpillPath = null;
            }

            ImagePath = outcome.Success && ToastContentBuilder.IsSafeImagePath(outcome.ThumbnailPath)
                ? outcome.ThumbnailPath : null;

            var lookupName = !string.IsNullOrEmpty(CommandName) ? CommandName : ToolName;
            var catalogEntry = ToolCatalogStore.FindTool(lookupName);
            var rawServerDesc = catalogEntry?.FullDescriptionEn ?? catalogEntry?.Description;
            ServerDescription = string.IsNullOrWhiteSpace(rawServerDesc) ? null : ActivityHistoryDetails.Text(rawServerDesc);
        }

        internal ActivityHistoryEntry(
            ActivityHistoryEntry batchParent,
            int batchChildIndex,
            string commandName,
            string displayToolName,
            bool success,
            bool batchSkipped,
            bool batchOutcomeUnknown,
            string sanitizedInputJson,
            string sanitizedOutputJson,
            string sanitizedErrorMessage,
            string toolDescription,
            string serverDescription,
            int inputBytes,
            int outputBytes)
        {
            BatchParent = batchParent ?? throw new ArgumentNullException(nameof(batchParent));
            BatchChildIndex = batchChildIndex;
            Index = batchParent.Index;
            Timestamp = batchParent.Timestamp;
            CommandName = commandName ?? string.Empty;
            ToolName = Clip(ActivityHistoryDetails.Text(displayToolName), 160);
            Success = success;
            BatchSkipped = batchSkipped;
            BatchOutcomeUnknown = batchOutcomeUnknown;
            Kind = !string.IsNullOrEmpty(CommandName)
                ? ToolActivityClassifier.Classify(CommandName)
                : ToolActivityClassifier.Classify(ToolName);
            DurationMs = 0;
            ToolDescription = string.IsNullOrWhiteSpace(toolDescription) ? string.Empty : ActivityHistoryDetails.Text(toolDescription);
            ServerDescription = string.IsNullOrWhiteSpace(serverDescription) ? null : ActivityHistoryDetails.Text(serverDescription);
            Input = sanitizedInputJson ?? string.Empty;
            Output = sanitizedOutputJson ?? string.Empty;
            ErrorMessage = string.IsNullOrWhiteSpace(sanitizedErrorMessage) ? null : sanitizedErrorMessage;
            Summary = Clip(ErrorMessage ?? Output, 240);
            What = ActivityHistoryDetails.Text(ToolName + " · " + KindLabel + " · " + StatusLabel + "\n\n" + ToolDescription);
            InputBytes = inputBytes;
            OutputBytes = outputBytes;
        }

        public long Index { get; }
        public DateTimeOffset Timestamp { get; }
        public string TimeLabel => IsBatchChild ? "↳" : Timestamp.ToString("HH:mm:ss");
        public string ToolName { get; }
        public string CommandName { get; }
        public string Summary { get; }
        public bool Success { get; }
        public ToolActivityKind Kind { get; }
        public string KindLabel => L.T(Kind == ToolActivityKind.Read ? "history.read" : "history.write");
        public string StatusLabel => BatchOutcomeUnknown ? "?" : BatchSkipped ? "–" : Success ? "✓" : "✗";
        public long DurationMs { get; }
        public string ImagePath { get; }
        public string What { get; }
        public string ToolDescription { get; }
        public string ServerDescription { get; }
        public string Input { get; }
        public string Output { get; }
        public string ErrorMessage { get; }
        public int InputBytes { get; }
        public int OutputBytes { get; }
        public bool InputTruncated { get; }
        public bool OutputTruncated { get; }
        public bool OutputSpilled { get; }
        public string SpillPath { get; }
        public ActivityHistoryEntry BatchParent { get; }
        public int BatchChildIndex { get; }
        public bool BatchSkipped { get; }
        public bool BatchOutcomeUnknown { get; }
        public bool IsBatchChild => BatchParent != null;
        public int BatchChildOrder => BatchParent != null ? BatchChildIndex : 0;

        private static string Clip(string text, int max) => string.IsNullOrEmpty(text)
            ? string.Empty : text.Length <= max ? text : text.Substring(0, max - 1) + "…";
    }
}
