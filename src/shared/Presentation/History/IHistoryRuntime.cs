using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using Bimwright.Dwg.Plugin.ToolCatalog;
using Bimwright.Dwg.Plugin.Views.Toast;

namespace Bimwright.Dwg.Plugin.Presentation.History
{
    public interface IHistoryRuntime : IDisposable
    {
        ObservableCollection<ActivityHistoryEntry> Entries { get; }
        long Version { get; }
        bool Refresh(bool force = false);
        void ClearSession();
        string ServerDescription(string commandName);
        string ParametersSchema(string commandName);
        bool TryCopyText(string text, out string error);
        void OpenImage(string imagePath);
    }

    /// <summary>
    /// Session-only, read-only runtime adapter over <see cref="ActivityHistory"/> and <see cref="ToolCatalogStore"/>.
    /// </summary>
    public sealed class HistoryRuntime : IHistoryRuntime
    {
        private readonly ActivityHistory _history;
        private readonly Action<string> _copyText;
        private long _lastVersion = -1;
        private bool _disposed;

        public HistoryRuntime(ActivityHistory history, Action<string> copyText)
        {
            _history = history ?? throw new ArgumentNullException(nameof(history));
            _copyText = copyText ?? throw new ArgumentNullException(nameof(copyText));
        }

        public ObservableCollection<ActivityHistoryEntry> Entries { get; } = new ObservableCollection<ActivityHistoryEntry>();

        public long Version => _history.Version;

        public bool Refresh(bool force = false)
        {
            if (_disposed) return false;
            var version = _history.Version;
            if (!force && version == _lastVersion) return false;
            _lastVersion = version;

            var snapshot = _history.Snapshot();
            var keep = new HashSet<ActivityHistoryEntry>(snapshot);
            for (var i = Entries.Count - 1; i >= 0; i--)
            {
                if (!keep.Contains(Entries[i]))
                    Entries.RemoveAt(i);
            }
            for (var i = 0; i < snapshot.Length; i++)
            {
                if (i >= Entries.Count || !ReferenceEquals(Entries[i], snapshot[i]))
                    Entries.Insert(i, snapshot[i]);
            }
            return true;
        }

        public void ClearSession()
        {
            if (_disposed) return;
            _history.Clear();
            Refresh(force: true);
        }

        public string ServerDescription(string commandName)
        {
            var entry = ToolCatalogStore.FindTool(commandName);
            if (entry == null) return null;
            return !string.IsNullOrWhiteSpace(entry.FullDescriptionEn) ? entry.FullDescriptionEn : entry.Description;
        }

        public string ParametersSchema(string commandName)
            => ToolCatalogStore.FindTool(commandName)?.ParametersSchema;

        public bool TryCopyText(string text, out string error)
        {
            error = null;
            try
            {
                _copyText(text ?? string.Empty);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        public void OpenImage(string imagePath)
        {
            if (!ToastContentBuilder.IsSafeImagePath(imagePath)) return;
            try { Process.Start(new ProcessStartInfo(imagePath) { UseShellExecute = true }); }
            catch { }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Entries.Clear();
        }
    }
}
