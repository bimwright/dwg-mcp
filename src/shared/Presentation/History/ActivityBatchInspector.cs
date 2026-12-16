using System;
using System.Collections.Generic;
using System.Text;
using Bimwright.Dwg.Plugin.Localization;
using Bimwright.Dwg.Plugin.Views.Toast;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Bimwright.Dwg.Plugin.Presentation.History
{
    public sealed class ActivityBatchSummary
    {
        public int TotalCommands { get; }
        public int SucceededCount { get; }
        public int FailedCount { get; }
        public int SkippedCount { get; }
        public int UnknownCount { get; }
        public bool RolledBack { get; }
        public bool Atomic { get; }
        public bool ContinueOnError { get; }
        public IReadOnlyList<ActivityHistoryEntry> Children { get; }

        public ActivityBatchSummary(
            int totalCommands,
            int succeededCount,
            int failedCount,
            int skippedCount,
            bool rolledBack,
            bool continueOnError,
            IReadOnlyList<ActivityHistoryEntry> children,
            int unknownCount = 0,
            bool atomic = false)
        {
            TotalCommands = totalCommands;
            SucceededCount = succeededCount;
            FailedCount = failedCount;
            SkippedCount = skippedCount;
            UnknownCount = unknownCount;
            RolledBack = rolledBack;
            Atomic = atomic;
            ContinueOnError = continueOnError;
            Children = children ?? Array.Empty<ActivityHistoryEntry>();
        }
    }

    /// <summary>
    /// Host-free parser that expands a <c>batch_execute</c> call's sanitized <c>Input</c> (<c>commands[]</c>)
    /// into selectable child <see cref="ActivityHistoryEntry"/> items.
    /// </summary>
    public static class ActivityBatchInspector
    {
        public static bool IsBatchCall(ActivityHistoryEntry entry) =>
            entry != null
            && !entry.IsBatchChild
            && (string.Equals(entry.CommandName, "batch_execute", StringComparison.OrdinalIgnoreCase)
                || string.Equals(entry.ToolName, "batch_execute", StringComparison.OrdinalIgnoreCase)
                || string.Equals(entry.ToolName, "Batch Execute", StringComparison.OrdinalIgnoreCase));

        public static ActivityBatchSummary Inspect(
            ActivityHistoryEntry parent,
            Func<string, string> descriptionResolver = null,
            Func<string, string> serverDescriptionResolver = null)
        {
            if (!IsBatchCall(parent) || string.IsNullOrWhiteSpace(parent.Input))
                return null;

            JObject paramsObj;
            try { paramsObj = JObject.Parse(parent.Input); }
            catch { return null; }

            var commands = paramsObj["commands"] as JArray;
            if (commands == null || commands.Count == 0)
                return null;

            var atomic = ReadBool(paramsObj, "atomic") ?? false;
            var continueOnError = ReadBool(paramsObj, "continue_on_error")
                ?? ReadBool(paramsObj, "continueOnError")
                ?? false;
            var rolledBack = false;
            var resultsByIndex = new Dictionary<int, JObject>();
            var hasResultsArray = false;
            string batchLevelError = null;

            if (!string.IsNullOrWhiteSpace(parent.Output)
                && !string.Equals(parent.Output, ActivityHistoryDetails.CodeOutputOmitted, StringComparison.Ordinal))
            {
                try
                {
                    var resObj = JObject.Parse(parent.Output);
                    rolledBack = ReadBool(resObj, "rolled_back") ?? ReadBool(resObj, "rolledBack") ?? false;
                    if (resObj["results"] is JArray resArr)
                    {
                        hasResultsArray = true;
                        for (var i = 0; i < resArr.Count; i++)
                        {
                            if (resArr[i] is JObject item)
                            {
                                var idx = ReadInt(item, "index") ?? i;
                                if (idx < 0)
                                    batchLevelError = ReadString(item, "error") ?? batchLevelError;
                                else
                                    resultsByIndex[idx] = item;
                            }
                        }
                    }
                }
                catch { }
            }

            var outputOmittedForPrivacy = string.Equals(parent.Output, ActivityHistoryDetails.CodeOutputOmitted, StringComparison.Ordinal);
            var outputIncomplete = !hasResultsArray && (outputOmittedForPrivacy || parent.OutputSpilled || parent.OutputTruncated);
            var children = new List<ActivityHistoryEntry>(commands.Count);
            var succeeded = 0;
            var failed = 0;
            var skipped = 0;
            var unknown = 0;

            for (var i = 0; i < commands.Count; i++)
            {
                var cmdObj = commands[i] as JObject;
                var cmdName = ReadString(cmdObj, "cmd");
                if (string.IsNullOrWhiteSpace(cmdName))
                    cmdName = ReadString(cmdObj, "command");
                if (string.IsNullOrWhiteSpace(cmdName))
                    cmdName = ReadString(cmdObj, "tool") ?? "(unknown)";

                var normalizedCmd = ToolActivityClassifier.Normalize(cmdName);
                var displayName = string.Equals(cmdName, "(unknown)", StringComparison.Ordinal)
                    ? cmdName
                    : ToolNameFormatter.Format(normalizedCmd);
                if (string.IsNullOrWhiteSpace(displayName))
                    displayName = cmdName;

                var subParamsToken = cmdObj?["params"];
                var subParamsJson = subParamsToken == null || subParamsToken.Type == JTokenType.Null
                    ? "{}"
                    : JsonConvert.SerializeObject(subParamsToken, Formatting.None);

                var success = parent.Success;
                var isSkipped = false;
                var isUnknown = false;
                string subResultJson = null;
                string subError = null;

                if (resultsByIndex.TryGetValue(i, out var resItem))
                {
                    var outcome = ReadString(resItem, "outcome");
                    if (string.Equals(outcome, "skipped", StringComparison.OrdinalIgnoreCase))
                    {
                        success = false;
                        isSkipped = true;
                        subError = ReadString(resItem, "error") ?? L.T("history.batch.skippedReason");
                        skipped++;
                    }
                    else
                    {
                        success = ReadBool(resItem, "ok") ?? false;
                        var dataToken = resItem["result"] ?? resItem["data"];
                        if (dataToken != null && dataToken.Type != JTokenType.Null)
                            subResultJson = JsonConvert.SerializeObject(dataToken, Formatting.None);
                        subError = ReadString(resItem, "error");
                        if (success) succeeded++;
                        else failed++;
                    }
                }
                else if (batchLevelError != null)
                {
                    success = false;
                    subError = batchLevelError;
                    failed++;
                }
                else if (outputIncomplete)
                {
                    isUnknown = true;
                    success = parent.Success;
                    subError = null;
                    unknown++;
                }
                else if (hasResultsArray)
                {
                    success = false;
                    isSkipped = true;
                    subError = L.T("history.batch.skippedReason");
                    skipped++;
                }
                else if (parent.Success)
                {
                    succeeded++;
                }
                else
                {
                    failed++;
                    subError = parent.ErrorMessage ?? parent.Output;
                }

                var inputBytes = Encoding.UTF8.GetByteCount(subParamsJson ?? string.Empty);
                var outputBytes = isUnknown
                    ? 0
                    : Encoding.UTF8.GetByteCount((success ? subResultJson : subError) ?? string.Empty);

                children.Add(new ActivityHistoryEntry(
                    batchParent: parent,
                    batchChildIndex: i + 1,
                    commandName: normalizedCmd,
                    displayToolName: displayName,
                    success: success,
                    batchSkipped: isSkipped,
                    batchOutcomeUnknown: isUnknown,
                    sanitizedInputJson: subParamsJson,
                    sanitizedOutputJson: subResultJson,
                    sanitizedErrorMessage: subError,
                    toolDescription: descriptionResolver?.Invoke(normalizedCmd),
                    serverDescription: serverDescriptionResolver?.Invoke(normalizedCmd),
                    inputBytes: inputBytes,
                    outputBytes: outputBytes));
            }

            return new ActivityBatchSummary(
                commands.Count,
                succeeded,
                failed,
                skipped,
                rolledBack,
                continueOnError,
                children,
                unknown,
                atomic);
        }

        private static string ReadString(JObject obj, string key)
        {
            if (obj == null) return null;
            var token = obj[key];
            return token != null && token.Type == JTokenType.String ? token.Value<string>() : null;
        }

        private static bool? ReadBool(JObject obj, string key)
        {
            if (obj == null) return null;
            var token = obj[key];
            return token != null && token.Type == JTokenType.Boolean ? token.Value<bool>() : (bool?)null;
        }

        private static int? ReadInt(JObject obj, string key)
        {
            if (obj == null) return null;
            var token = obj[key];
            if (token == null || token.Type != JTokenType.Integer) return null;
            var val = token.Value<long>();
            return val >= int.MinValue && val <= int.MaxValue ? (int)val : (int?)null;
        }
    }
}
