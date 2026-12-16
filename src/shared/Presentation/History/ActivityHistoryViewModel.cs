using System;
using System.Collections.ObjectModel;
using Bimwright.Dwg.Plugin.Localization;
using Bimwright.Dwg.Plugin.Views.Toast;

namespace Bimwright.Dwg.Plugin.Presentation.History
{
    public sealed class ActivityHistoryViewModel : StatusViewModel
    {
        private readonly IHistoryRuntime _runtime;
        private ActivityHistoryEntry _selectedEntry;
        private string _search = string.Empty;
        private string _filter = "all";
        private string _kind = "all";
        private string _copyNote = string.Empty;
        private bool _showServerDescription;
        private bool _suppressTransientSelectionClear;
        private bool _disposed;

        public ActivityHistoryViewModel(IHistoryRuntime runtime)
        {
            _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
            RefreshCommand = new RelayCommand(() => Refresh(force: true), () => !_disposed);
            NewSessionCommand = new RelayCommand(NewSession, () => !_disposed);
            OpenImageCommand = new RelayCommand(OpenImage, () => !_disposed && !string.IsNullOrEmpty(SelectedEntry?.ImagePath));
        }

        public ObservableCollection<ActivityHistoryEntry> Entries => _runtime.Entries;
        public RelayCommand RefreshCommand { get; }
        public RelayCommand NewSessionCommand { get; }
        public RelayCommand OpenImageCommand { get; }

        public string SearchText
        {
            get => _search;
            set => SetProperty(ref _search, value ?? string.Empty);
        }

        public string ResultFilter
        {
            get => _filter;
            set { if (value != null) SetProperty(ref _filter, value); }
        }

        public string KindFilter
        {
            get => _kind;
            set { if (value != null) SetProperty(ref _kind, value); }
        }

        public bool ShowServerDescription
        {
            get => _showServerDescription;
            set => SetProperty(ref _showServerDescription, value);
        }

        public string CopyNote
        {
            get => _copyNote;
            private set => SetProperty(ref _copyNote, value ?? string.Empty);
        }

        public ActivityHistoryEntry SelectedEntry
        {
            get => _selectedEntry;
            set
            {
                if (_suppressTransientSelectionClear && value == null) return;
                if (!SetProperty(ref _selectedEntry, value)) return;
                CopyNote = string.Empty;
                UpdateSelectionStatus();
                OpenImageCommand.RaiseCanExecuteChanged();
            }
        }

        internal void RunPreservingSelection(Action action)
        {
            var previous = _suppressTransientSelectionClear;
            _suppressTransientSelectionClear = true;
            try { action(); }
            finally { _suppressTransientSelectionClear = previous; }
        }

        public bool Refresh(bool force = false)
        {
            if (_disposed) return false;
            return _runtime.Refresh(force);
        }

        public void NewSession()
        {
            if (_disposed) return;
            _runtime.ClearSession();
            SelectedEntry = null;
            CopyNote = string.Empty;
            SetStatus(string.Empty);
            OnPropertyChanged(nameof(SelectedEntry));
        }

        public string ServerDescription(ActivityHistoryEntry entry)
        {
            if (entry == null) return null;
            if (!string.IsNullOrWhiteSpace(entry.ServerDescription)) return entry.ServerDescription;
            var lookup = !string.IsNullOrEmpty(entry.CommandName) ? entry.CommandName : entry.ToolName;
            return _runtime.ServerDescription(lookup);
        }

        public string ServerDescription(string commandName) => _runtime.ServerDescription(commandName);

        public string ParametersSchema(string commandName) => _runtime.ParametersSchema(commandName);

        public bool CopyText(string text)
        {
            if (_disposed || string.IsNullOrEmpty(text)) return false;
            if (_runtime.TryCopyText(text, out _))
            {
                CopyNote = L.T("history.copied");
                return true;
            }
            CopyNote = L.T("history.copyFailed");
            return false;
        }

        public bool Matches(ActivityHistoryEntry entry)
        {
            if (entry == null) return false;
            if (SearchText.Length > 0
                && !Contains(entry.ToolName, SearchText)
                && !Contains(entry.CommandName, SearchText)
                && !Contains(entry.Summary, SearchText)
                && !Contains(entry.Input, SearchText)
                && !Contains(entry.ErrorMessage, SearchText))
            {
                return false;
            }
            if (ResultFilter == "success" && !entry.Success || ResultFilter == "failed" && entry.Success)
                return false;
            var kind = !string.IsNullOrEmpty(entry.CommandName)
                ? ToolActivityClassifier.Classify(entry.CommandName)
                : entry.Kind;
            return !(KindFilter == "read" && kind != ToolActivityKind.Read
                || KindFilter == "write" && kind != ToolActivityKind.Write);
        }

        private static bool Contains(string value, string term)
            => value != null && value.IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0;

        private void OpenImage()
        {
            var path = SelectedEntry?.ImagePath;
            if (!string.IsNullOrEmpty(path))
                _runtime.OpenImage(path);
        }

        private void UpdateSelectionStatus()
        {
            var entry = SelectedEntry;
            if (entry == null)
            {
                SetStatus(string.Empty);
                return;
            }
            var status = entry.BatchOutcomeUnknown
                ? L.T("history.batch.outcomeUnknown")
                : entry.BatchSkipped
                    ? L.T("history.batch.skipped")
                    : L.T(entry.Success ? "history.footer.ok" : "history.footer.fail");
            var prefix = entry.IsBatchChild
                ? string.Empty
                : $"{entry.DurationMs}ms · ";
            SetStatus($"{prefix}{status} · {entry.TimeLabel}",
                entry.BatchOutcomeUnknown || entry.BatchSkipped
                    ? UiTone.Review
                    : entry.Success ? UiTone.Neutral : UiTone.Error);
        }

        public override void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _runtime.Dispose();
            RefreshCommand.RaiseCanExecuteChanged();
            NewSessionCommand.RaiseCanExecuteChanged();
            OpenImageCommand.RaiseCanExecuteChanged();
        }
    }
}
