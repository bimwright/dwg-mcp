using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Bimwright.Dwg.Plugin;
using Bimwright.Dwg.Plugin.Localization;
using Bimwright.Dwg.Plugin.Presentation.History;
using Bimwright.Dwg.Plugin.ToolCatalog;
using Bimwright.Dwg.Plugin.Views;
using Bimwright.Dwg.Plugin.Views.Settings;
using Bimwright.Dwg.Plugin.Views.Toast;
using Newtonsoft.Json.Linq;

internal static class HistoryDetailsVisualTests
{
    internal static void CheckNativeClipboardCopy()
    {
        var previous = new DataObject();
        var current = Clipboard.GetDataObject();
        if (current != null)
            foreach (var format in current.GetFormats(false))
            {
                var data = current.GetData(format, false);
                if (data is MemoryStream stream) data = new MemoryStream(stream.ToArray());
                if (data != null) previous.SetData(format, data);
            }
        var history = new ActivityHistory();
        history.Record(ToastContentBuilder.BuildCompleted("list_layers", "{\"count\":2,\"detail\":\"Nguyễn-秘密\\nsecond line\"}", true, null, "Read layers", 17),
            new JObject { ["note"] = "Response: {\"password\":\"hidden-marker\"}" }, "{\"count\":2,\"detail\":\"Nguyễn-秘密\\nsecond line\"}");
        var entry = history.Snapshot()[0];
        var window = new HistoryWindow(history);
        uint lastWrite = 0;
        try
        {
            window.Show();
            var view = Field<ActivityHistoryView>(window, "_view");
            Field<DataGrid>(view, "_grid").SelectedItem = entry;
            Pump();
            var expected = new[] { entry.What, entry.Input, entry.Output };
            var buttons = new[] { "_copyWhat", "_copyInput", "_copyOutput" };
            for (var i = 0; i < buttons.Length; i++)
            {
                Field<Button>(view, buttons[i]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(Field<TextBlock>(window, "_copyNote").Text == "Copied", "Native Copy did not succeed.");
                lastWrite = GetClipboardSequenceNumber();
                var actual = Clipboard.GetText();
                Check(actual == expected[i] && !actual.Contains("hidden-marker"), "Native clipboard differs from sanitized detail.");
                Console.WriteLine("PASS: native Windows clipboard " + buttons[i] + " exact sanitized text");
            }
        }
        finally
        {
            window.Close();
            if (lastWrite != 0 && GetClipboardSequenceNumber() == lastWrite)
            {
                Clipboard.SetDataObject(previous, true);
                Console.WriteLine("PASS: pre-test clipboard formats restored from memory");
            }
        }
    }

    internal static void Run(string screenshotPath)
    {
        CheckDetailsAndClipboard(screenshotPath);
        CheckRedesignedCardsAndSecurity();
        CheckNativeClipboardDenial();
        CheckRefreshAndClear();
        CheckCloseAndReopen();
        CheckSettingsNavigation(screenshotPath);
    }

    private static void CheckDetailsAndClipboard(string screenshotPath)
    {
        using var bindings = new WpfBindingErrors();
        var history = new ActivityHistory();
        var input = new JObject
        {
            ["layer"] = "WALLS",
            ["label"] = "Nguyễn / 秘密\nsecond line",
            ["password"] = "hidden-marker",
            ["detail"] = "Response body: {\"password\":\"hidden-marker with spaces\"}"
        };
        var output = new JObject
        {
            ["count"] = 2,
            ["note"] = new string('x', 600),
            ["path"] = @"C:\Users\Private\drawing.dwg",
            ["detail"] = "Response body: {\"access_token\":\"hidden-marker\"}"
        };
        history.Record(ToastContentBuilder.BuildCompleted("query_entities", output.ToString(), true, null, "Read matching entities", 27), input, output.ToString(), description: "Read matching entities");
        var entry = history.Snapshot()[0];
        string copied = null;
        var failCopy = false;
        var window = new HistoryWindow(history, "dwg-mcp 2024", value =>
        {
            if (failCopy) throw new COMException("Fixture clipboard unavailable");
            copied = value;
        });
        try
        {
            window.Show(); Pump();
            var view = Field<ActivityHistoryView>(window, "_view");
            var grid = Field<DataGrid>(view, "_grid");
            grid.SelectedItem = entry; Pump();

            var values = new[] { entry.What, entry.Input, entry.Output };
            var buttons = new[] { "_copyWhat", "_copyInput", "_copyOutput" };
            for (var i = 0; i < 3; i++)
            {
                var copy = Field<Button>(view, buttons[i]);
                Check(copy.IsEnabled, "Non-empty detail cannot be copied.");
                copy.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(copied == values[i], "Copy differs from stored detail for " + buttons[i]);
                Check(Field<TextBlock>(window, "_copyNote").Text == "Copied", "Copy success is not visible.");
            }
            var runCopy = Field<Button>(view, "_copyRun");
            Check(runCopy.IsEnabled, "RUN Copy should be enabled.");
            runCopy.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(copied.Contains("27 ms") && copied.Contains("Est. tokens"), "RUN copy missing execution metrics.");
            var detailText = CollectText(Field<Grid>(view, "_detailPanel"));
            Check(!detailText.Contains("hidden-marker") && !detailText.Contains("Private"), "Detail leaked a secret/path.");
            Console.WriteLine("PASS: real WPF 4-card What/Input/Run/Output copy buttons send exact sanitized multiline/Unicode details");

            failCopy = true;
            Field<Button>(view, "_copyOutput").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(Field<TextBlock>(window, "_copyNote").Text.StartsWith("Copy failed"), "Clipboard failure was hidden.");
            failCopy = false;
            Field<Button>(view, "_copyOutput").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(copied == entry.Output && Field<TextBlock>(window, "_copyNote").Text == "Copied", "Clipboard adapter recovery failed.");
            Console.WriteLine("PASS: clipboard adapter failure is surfaced and a later Copy succeeds");

            if (screenshotPath != null)
            {
                Pump(); SaveImage(window, screenshotPath);
                window.Width = window.MinWidth; window.Height = window.MinHeight; Pump();
                Check(Field<Border>(view, "_outputCard").ActualHeight > 40, "Details collapsed at the minimum window size.");
                SaveImage(window, Path.Combine(Path.GetDirectoryName(screenshotPath), "history-minimum.png"));
            }
        }
        finally { window.Close(); Pump(); }
        bindings.AssertClean();

        var emptyHistory = new ActivityHistory();
        emptyHistory.Record(ToastContentBuilder.BuildCompleted("list_layers", null, true, null, null));
        var empty = new HistoryWindow(emptyHistory);
        try
        {
            empty.Show();
            var view = Field<ActivityHistoryView>(empty, "_view");
            Field<DataGrid>(view, "_grid").SelectedItem = emptyHistory.Snapshot()[0];
            Pump();
            Check(!Field<Button>(view, "_copyInput").IsEnabled && !Field<Button>(view, "_copyOutput").IsEnabled, "Empty detail Copy should be disabled.");
        }
        finally { empty.Close(); }
        Console.WriteLine("PASS: absent input/output remain empty with Copy disabled");
    }

    private static void CheckRedesignedCardsAndSecurity()
    {
        using var bindings = new WpfBindingErrors();
        var spillRoot = Path.Combine(Path.GetTempPath(), "dwg-outputs-visual-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(spillRoot);
        var previousRoot = OutputArtifactStore.RootOverride;
        OutputArtifactStore.RootOverride = spillRoot;
        var tempPng = WriteTempPng();
        try
        {
            ToolCatalogStore.AcceptJson(JObject.Parse(@"{
                ""tools"": [
                    {
                        ""name"": ""dwg_query_entities"",
                        ""description"": ""Short query"",
                        ""full_description_en"": ""Full server description for dwg_query_entities."",
                        ""parameters_schema"": {
                            ""type"": ""object"",
                            ""properties"": {
                                ""layer"": { ""type"": ""string"" },
                                ""limit"": { ""type"": ""integer"", ""default"": 100 }
                            },
                            ""required"": [""layer""]
                        },
                        ""source"": ""built-in"",
                        ""timeout_seconds"": 30
                    },
                    {
                        ""name"": ""dwg_zoom_extents"",
                        ""description"": ""Zoom"",
                        ""full_description_en"": ""Zoom to extents."",
                        ""parameters_schema"": { ""type"": ""object"", ""properties"": {} },
                        ""source"": ""built-in"",
                        ""timeout_seconds"": 30
                    }
                ]
            }"));

            var history = new ActivityHistory();
            // 1. Typed schema tool + tabular output with special keys
            var tabularOut = "{\"totalFound\":42,\"rows\":[{\"Area [m²]\":\"42.5\",\"Cost, Total\":\"1000\",\"element_id\":77}]}";
            history.Record(ToastContentBuilder.BuildCompleted("query_entities", tabularOut, true, null, "Plugin query desc", 18),
                new JObject { ["layer"] = "WALLS" }, tabularOut, description: "Plugin query desc");

            // 2. Zero-parameter tool
            history.Record(ToastContentBuilder.BuildCompleted("zoom_extents", "{}", true, null, "Zoom desc", 5),
                new JObject(), "{}", description: "Zoom desc");

            // 3. Redacted send_code ({length, sha256})
            history.Record(ToastContentBuilder.BuildCompleted("send_code", "{\"ok\":true}", true, null, "Script desc", 22),
                new JObject { ["code"] = "return 1;", ["compile_only"] = true }, "{\"ok\":true}", description: "Script desc");

            // 4. Verified spill receipt + untrusted spill receipt
            var huge = new JObject { ["note"] = new string('z', 2048) }.ToString();
            var artifact = OutputArtifactStore.Write(huge, "plugin_result");
            var verifiedReceipt = new JObject
            {
                ["truncated"] = true,
                ["original_size_bytes"] = huge.Length,
                ["output_artifact"] = artifact
            };
            history.Record(ToastContentBuilder.BuildCompleted("list_layers", verifiedReceipt.ToString(), true, null, "List layers", 30),
                new JObject(), verifiedReceipt.ToString(), description: "List layers");

            var spoofedReceipt = "{\"truncated\":true,\"original_size_bytes\":9000,\"output_artifact\":{\"status\":\"available\",\"complete\":true,\"path\":\"\\\\\\\\attacker\\\\share\\\\x.json\",\"bytes\":9000}}";
            history.Record(ToastContentBuilder.BuildCompleted("list_layers", spoofedReceipt, true, null, "Spoofed spill", 12),
                new JObject(), spoofedReceipt, description: "Spoofed spill");

            // 5. Image capture entry (for Open image button)
            var captureJson = new JObject { ["output_path"] = tempPng, ["width"] = 100, ["height"] = 100, ["image_format"] = "png" }.ToString();
            history.Record(ToastContentBuilder.BuildCompleted("capture_view_image", captureJson, true, null, "Capture", 40),
                new JObject(), captureJson, description: "Capture");

            // 6. Batch execute entry
            var batchParams = JObject.Parse("{\"commands\":[{\"cmd\":\"query_entities\",\"params\":{\"layer\":\"DOORS\"}},{\"cmd\":\"zoom_extents\",\"params\":{}}]}");
            history.Record(ToastContentBuilder.BuildCompleted("batch_execute", "{\"results\":[]}", true, null, "Batch", 55),
                batchParams, "{\"results\":[]}", description: "Batch");

            var entries = history.Snapshot(); // newest-first: [0]=batch, [1]=capture, [2]=spoofed, [3]=verified, [4]=send_code, [5]=zoom_extents, [6]=query_entities
            var window = new HistoryWindow(history, "dwg-mcp 2024");
            try
            {
                window.Show(); Pump();
                var view = Field<ActivityHistoryView>(window, "_view");
                var vm = Field<ActivityHistoryViewModel>(window, "_vm");
                var grid = Field<DataGrid>(view, "_grid");

                // Commands (N) header
                var activityGroup = Field<GroupBox>(view, "_activityGroup");
                Check(Equals(activityGroup.Header, L.T("history.group.commands", ("count", entries.Length))),
                    "Left header must be Commands (N), got: " + activityGroup.Header);

                // Select query_entities (entries[6]) -> check Server toggle + WHAT description + typed INPUT + Table|JSON OUTPUT
                grid.SelectedItem = entries[6]; Pump();
                var whatName = Field<TextBlock>(view, "_whatName");
                var whatDesc = Field<TextBox>(view, "_whatDesc");
                var serverRow = Field<Grid>(view, "_serverDescRow");
                var serverDescBox = Field<TextBox>(view, "_serverDescBox");
                var serverBadge = Field<Border>(view, "_serverBadge");
                var openImageBtn = Field<Button>(view, "_openImageButton");
                Check(!vm.ShowServerDescription && serverRow.Visibility == Visibility.Collapsed, "Server row must start collapsed.");
                Check(openImageBtn.Visibility == Visibility.Collapsed, "Open image must be collapsed when entry has no image.");

                whatName.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonUpEvent });
                Pump();
                Check(vm.ShowServerDescription && serverRow.Visibility == Visibility.Visible, "Clicking tool name must expand Server description.");
                Check(serverDescBox.Text == "Full server description for dwg_query_entities.", "Server description text mismatch.");
                Check(whatDesc.Visibility == Visibility.Visible && whatDesc.Text == "Plugin query desc", "Plugin description must remain visible.");
                Check(serverDescBox.FontStyle == whatDesc.FontStyle && Math.Abs(serverDescBox.FontSize - whatDesc.FontSize) < 0.01, "Server description font must match.");
                Check(serverBadge.ToolTip is ToolTip && serverDescBox.ToolTip is ToolTip, "Server badge and box must have tooltips.");

                // Typed INPUT renders passed value and default
                var typedInputText = CollectText(Field<ContentControl>(view, "_inputContent").Content as DependencyObject);
                Check(typedInputText.Contains("layer") && typedInputText.Contains("\"WALLS\"") && typedInputText.Contains("limit") && typedInputText.Contains("100"),
                    "Typed INPUT must render passed and default parameters, got: " + typedInputText);

                // Tabular OUTPUT renders 3 columns with literal TextBlock header and Table | JSON toggle
                var outContainer = Field<StackPanel>(view, "_outputContainer");
                var outGrid = FindVisualDescendant<DataGrid>(outContainer);
                Check(outGrid != null && outGrid.Columns.Count == 3, "Tabular OUTPUT must render 3 columns.");
                Check(outGrid.Columns[2].Header is TextBlock hdr && hdr.Text == "element_id", "Column header must be literal TextBlock.");
                var jsonToggle = FindVisualDescendants<Button>(outContainer).Single(b => Equals(b.Content, L.T("history.output.viewJson")));
                jsonToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Pump();
                Check(FindVisualDescendant<RichTextBox>(outContainer) != null, "JSON toggle must switch to JSON code view.");

                // Collapse & expand all 4 cards
                foreach (var secField in new[] { "_whatCardSection", "_inputCardSection", "_runCardSection", "_outputCardSection" })
                {
                    var sec = Field<object>(view, secField);
                    var toggle = (Button)sec.GetType().GetField("Toggle").GetValue(sec);
                    var content = (Border)sec.GetType().GetField("Content").GetValue(sec);
                    Check(content.Visibility == Visibility.Visible, secField + " starts expanded.");
                    toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Pump();
                    Check(content.Visibility == Visibility.Collapsed, secField + " collapses.");
                    toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Pump();
                    Check(content.Visibility == Visibility.Visible, secField + " re-expands.");
                }

                // Zero-parameter tool (entries[5])
                grid.SelectedItem = entries[5]; Pump();
                var noInputText = CollectText(Field<ContentControl>(view, "_inputContent").Content as DependencyObject);
                Check(noInputText.Contains(L.T("history.input.noInputNeeded")), "Zero-parameter tool must show noInputNeeded.");

                // Redacted send_code (entries[4]) -> C# code view + server unavailable fallback
                grid.SelectedItem = entries[4]; Pump();
                var sendCodeInput = CollectText(Field<ContentControl>(view, "_inputContent").Content as DependencyObject);
                Check(sendCodeInput.Contains("redacted C# source") && sendCodeInput.Contains("compile_only = true"),
                    "Redacted send_code must render in C# code view, got: " + sendCodeInput);
                Check(serverDescBox.Text == L.T("history.what.serverUnavailable"), "Missing catalog entry must show serverUnavailable fallback.");

                // Verified spill receipt (entries[3]) -> Open folder button present; Spoofed spill (entries[2]) -> NO Open folder button!
                grid.SelectedItem = entries[3]; Pump();
                Check(FindVisualDescendants<Button>(outContainer).Any(b => Equals(b.Content, L.T("history.output.openFolder"))),
                    "Verified local spill path must show Open folder button.");
                grid.SelectedItem = entries[2]; Pump();
                Check(!FindVisualDescendants<Button>(outContainer).Any(b => Equals(b.Content, L.T("history.output.openFolder"))),
                    "Untrusted UNC spill path must NOT show Open folder button.");
                Check(FindVisualDescendants<Button>(outContainer).Any(b => Equals(b.Content, L.T("history.output.copyPath"))),
                    "Untrusted spill receipt still allows Copy path.");

                // Image capture entry (entries[1]) -> Open image button visible
                grid.SelectedItem = entries[1]; Pump();
                Check(openImageBtn.Visibility == Visibility.Visible && openImageBtn.IsEnabled, "Capture entry must enable Open image button.");

                // Batch execute (entries[0]): jump chips, non-time sort restore, hierarchical numbering, back-to-batch
                grid.SelectedItem = entries[0]; Pump();
                var viewSource = Field<CollectionViewSource>(view, "_viewSource");
                viewSource.View.SortDescriptions.Clear();
                viewSource.View.SortDescriptions.Add(new SortDescription(nameof(ActivityHistoryEntry.ToolName), ListSortDirection.Ascending));
                view.RefreshViewWithGrouping(); Pump();
                var firstChip = FindVisualDescendant<Button>(Field<ContentControl>(view, "_inputContent"));
                Check(firstChip != null, "Batch INPUT must show jump chips.");
                firstChip.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Pump();
                Check(grid.SelectedItem is ActivityHistoryEntry jumpedChild && jumpedChild.IsBatchChild && ReferenceEquals(jumpedChild.BatchParent, entries[0]),
                    "Clicking batch jump chip must restore Time sort and select child.");
                Check(viewSource.View.SortDescriptions.Count == 3
                    && viewSource.View.SortDescriptions[0].PropertyName == nameof(ActivityHistoryEntry.Timestamp)
                    && viewSource.View.SortDescriptions[1].PropertyName == nameof(ActivityHistoryEntry.Index)
                    && viewSource.View.SortDescriptions[2].PropertyName == nameof(ActivityHistoryEntry.BatchChildOrder),
                    "Time sort must preserve Timestamp -> Index -> BatchChildOrder.");
                var backBtn = Field<Button>(view, "_backToBatchButton");
                Check(backBtn.Visibility == Visibility.Visible, "Selecting batch child must show Back to batch_execute button.");
                backBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Pump();
                Check(ReferenceEquals(grid.SelectedItem, entries[0]), "Back to batch_execute must return to parent batch.");

                // Burst grouping splits entries >= 5 minutes apart
                var field = typeof(ActivityHistoryEntry).GetField("<Timestamp>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
                field.SetValue(entries[6], DateTimeOffset.Now.AddMinutes(-15));
                view.RefreshViewWithGrouping(); Pump();
                Check(viewSource.View.Groups != null && viewSource.View.Groups.Count == 2,
                    "Burst grouping must split entries >= 5 minutes apart, got: " + (viewSource.View.Groups?.Count ?? 0));
            }
            finally { window.Close(); Pump(); }
        }
        finally
        {
            ToolCatalogStore.Clear();
            OutputArtifactStore.RootOverride = previousRoot;
            try { Directory.Delete(spillRoot, recursive: true); } catch { }
            try { File.Delete(tempPng); } catch { }
        }
        bindings.AssertClean();
        Console.WriteLine("PASS: 4-card redesign, Server toggle, typed INPUT, redacted C#, batch chips, Table|JSON, spill security, burst grouping, and 0 WPF binding errors");
    }

    private static void CheckNativeClipboardDenial()
    {
        if (OpenClipboard(IntPtr.Zero)) { CloseClipboard(); Console.WriteLine("SKIP: native clipboard denial is not present"); return; }
        var error = Marshal.GetLastWin32Error();
        Check(error == 5, "Unexpected clipboard probe failure: " + error);
        var history = new ActivityHistory(); history.Record(new McpToastViewModel { Title = "Clipboard failure fixture" });
        var window = new HistoryWindow(history);
        try
        {
            window.Show();
            var view = Field<ActivityHistoryView>(window, "_view");
            Field<DataGrid>(view, "_grid").SelectedIndex = 0; Pump();
            Field<Button>(view, "_copyWhat").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(Field<TextBlock>(window, "_copyNote").Text.StartsWith("Copy failed"), "Actual clipboard denial reported success.");
        }
        finally { window.Close(); }
        Console.WriteLine("PASS: actual WPF Clipboard access denial is shown honestly; native clipboard success remains unverified");
    }

    private static void CheckRefreshAndClear()
    {
        var history = new ActivityHistory();
        for (var i = 0; i < 100; i++) history.Record(new McpToastViewModel { Title = "Tool " + i, Summary = "Outcome " + i, Success = i % 2 == 0 });
        var window = new HistoryWindow(history);
        try
        {
            window.Show(); Pump();
            var view = Field<ActivityHistoryView>(window, "_view");
            var grid = Field<DataGrid>(view, "_grid");
            grid.SelectedIndex = 30; Pump();
            var selected = grid.SelectedItem;
            var source = grid.ItemsSource;
            var scroll = Find<ScrollViewer>(grid);
            scroll.ScrollToVerticalOffset(250); Pump();
            var anchor = FirstVisibleItem(grid, scroll);
            Check(anchor != null, "Could not resolve scrolled anchor row.");
            history.Record(new McpToastViewModel { Title = "New", Success = true });
            Refresh(window, false); Pump();
            Check(ReferenceEquals(source, grid.ItemsSource) && ReferenceEquals(selected, grid.SelectedItem), "Refresh rebound the view/lost selection.");
            Check(ReferenceEquals(anchor, FirstVisibleItem(grid, scroll)), "Refresh moved the scrolled row anchor.");
            Click(Field<Button>(view, "_refreshButton")); Pump();
            Click(Field<Button>(view, "_refreshButton")); Pump();
            Check(view.ShownTopLevelCount == 101 && ReferenceEquals(selected, grid.SelectedItem), "Repeated refresh duplicated rows or lost selection.");
            Console.WriteLine("PASS: new completion and repeated Refresh retain view identity, selected entry and scrolled row without duplicates");

            Field<ComboBox>(view, "_filterCombo").SelectedIndex = ((ActivityHistoryEntry)selected).Success ? 2 : 1;
            Pump();
            Check(grid.SelectedItem == null && Field<Border>(view, "_inputCard").Visibility == Visibility.Collapsed, "Filtering left a stale selected detail.");
            Field<ComboBox>(view, "_filterCombo").SelectedIndex = 0;
            grid.SelectedIndex = 0;
            Click(Field<Button>(view, "_newSessionButton")); Pump();
            Check(view.ShownTopLevelCount == 0 && history.Snapshot().Length == 0 && grid.SelectedItem == null, "Clear did not reset the session.");
            foreach (var field in new[] { "_copyWhat", "_copyInput", "_copyRun", "_copyOutput" })
                Check(!Field<Button>(view, field).IsEnabled, "Clear left Copy enabled.");
            history.Record(new McpToastViewModel { Title = "Fresh", Success = true }); Refresh(window, false); Pump();
            Check(view.ShownTopLevelCount == 1 && history.Snapshot()[0].Index == 1 && grid.SelectedItem == null, "New session numbering/selection is wrong.");
        }
        finally { window.Close(); }
        Console.WriteLine("PASS: filters clear hidden selection; New session clears details/buttons and starts positive numbering without auto-selection");
    }

    private static void CheckCloseAndReopen()
    {
        var history = new ActivityHistory();
        history.Record(new McpToastViewModel { Title = "Retained", Success = true });
        var references = Enumerable.Range(0, 3).Select(_ => OpenAndClose(history)).ToArray();
        Pump(); GC.Collect(); GC.WaitForPendingFinalizers(); Pump(); GC.Collect();
        Check(references.All(r => !r.IsAlive), "Closed History windows remain rooted.");
        var reopened = new HistoryWindow(history);
        try
        {
            history.Record(new McpToastViewModel { Title = "While closed", Success = true });
            reopened.Show(); Pump();
            var view = Field<ActivityHistoryView>(reopened, "_view");
            Check(view.ShownTopLevelCount == 2 && Field<DispatcherTimer>(reopened, "_refresh").IsEnabled, "Reopened History lost session entries or failed to start refresh.");
        }
        finally { reopened.Close(); }
        Console.WriteLine("PASS: close stops timers/releases view references; three closed windows collect; reopen retains the session and restarts refresh");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference OpenAndClose(ActivityHistory history)
    {
        var window = new HistoryWindow(history); window.Show(); Pump();
        var view = Field<ActivityHistoryView>(window, "_view");
        var grid = Field<DataGrid>(view, "_grid");
        window.Close(); Pump();
        Check(!Field<DispatcherTimer>(window, "_refresh").IsEnabled && grid.ItemsSource == null, "Closed window retained its timer/view.");
        return new WeakReference(window);
    }

    private static void CheckSettingsNavigation(string screenshotPath)
    {
        var root = Path.Combine(Path.GetTempPath(), "dwg-history-settings-" + Guid.NewGuid().ToString("N"));
        var previous = PluginSettings.FilePathOverride;
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "settings.json"); const string original = "{\"enableToast\":false,\"keep\":true}";
        File.WriteAllText(path, original); PluginSettings.FilePathOverride = path;
        try
        {
            for (var i = 0; i < 2; i++)
            {
                var window = new SettingsWindow();
                try
                {
                    window.Show(); Pump();
                    var count = App.HistoryOpenCount;
                    var button = Descendants<Button>(window).Single(b => (b.Content as string) == "Open session History");
                    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Check(App.HistoryOpenCount == count + 1, "Settings did not open the existing History route.");
                    Check(Descendants<TextBlock>(window).Any(t => t.Text.Contains("logging remains opt-in")), "Settings hides the memory/logging distinction.");
                    Check(File.ReadAllText(path) == original, "Opening History changed user settings.");
                    if (i == 0 && screenshotPath != null) SaveImage(window, Path.Combine(Path.GetDirectoryName(screenshotPath), "settings-history.png"));
                }
                finally { window.Close(); }
                Check(!Field<DispatcherTimer>(window, "_refresh").IsEnabled, "Closed Settings retained its timer.");
            }
        }
        finally { PluginSettings.FilePathOverride = previous; File.Delete(path); Directory.Delete(root); }
        Console.WriteLine("PASS: Settings History navigation/close/reopen leaves settings unchanged and logging opt-in");
    }

    private static string WriteTempPng()
    {
        var path = Path.Combine(Path.GetTempPath(), "dwg-history-capture-" + Guid.NewGuid().ToString("N") + ".png");
        var bytes = new byte[]
        {
            0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44,
            0x52, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01, 0x08, 0x06, 0x00, 0x00, 0x00, 0x1F,
            0x15, 0xC4, 0x89, 0x00, 0x00, 0x00, 0x0A, 0x49, 0x44, 0x41, 0x54, 0x78, 0x9C, 0x63, 0x00,
            0x01, 0x00, 0x00, 0x05, 0x00, 0x01, 0x0D, 0x0A, 0x2D, 0xB4, 0x00, 0x00, 0x00, 0x00, 0x49,
            0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82
        };
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static void SaveImage(Window window, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path)));
        var bitmap = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using (var stream = File.Create(path)) encoder.Save(stream);
    }

    private static void Click(Button button) => typeof(Button).GetMethod("OnClick", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(button, null);
    private static void Refresh(HistoryWindow window, bool force) => typeof(HistoryWindow).GetMethod("RefreshEntries", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(window, new object[] { force });
    private static T Field<T>(object owner, string name) => (T)owner.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance).GetValue(owner);
    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }
    private static T Find<T>(DependencyObject root) where T : DependencyObject => Descendants<T>(root).First();
    private static T FindVisualDescendant<T>(DependencyObject root) where T : DependencyObject => FindVisualDescendants<T>(root).FirstOrDefault();

    private static IEnumerable<T> FindVisualDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        var seen = new HashSet<DependencyObject>();
        IEnumerable<T> Walk(DependencyObject node)
        {
            if (node == null || !seen.Add(node)) yield break;
            if (node is T match) yield return match;
            foreach (var child in LogicalTreeHelper.GetChildren(node).OfType<DependencyObject>())
                foreach (var found in Walk(child)) yield return found;
            if (node is Visual)
            {
                var count = VisualTreeHelper.GetChildrenCount(node);
                for (var i = 0; i < count; i++)
                    foreach (var found in Walk(VisualTreeHelper.GetChild(node, i))) yield return found;
            }
        }
        return Walk(root);
    }

    private static string CollectText(DependencyObject root)
    {
        if (root == null) return string.Empty;
        var parts = new List<string>();
        void Walk(DependencyObject node)
        {
            if (node == null) return;
            if (node is TextBlock tb && !string.IsNullOrEmpty(tb.Text)) parts.Add(tb.Text);
            else if (node is TextBox box && !string.IsNullOrEmpty(box.Text)) parts.Add(box.Text);
            else if (node is RichTextBox rtb && rtb.Document != null)
            {
                var text = new System.Windows.Documents.TextRange(rtb.Document.ContentStart, rtb.Document.ContentEnd).Text.Trim();
                if (!string.IsNullOrEmpty(text)) parts.Add(text);
            }
            foreach (var child in LogicalTreeHelper.GetChildren(node).OfType<DependencyObject>())
                Walk(child);
        }
        Walk(root);
        return string.Join(" | ", parts);
    }

    private static object FirstVisibleItem(DataGrid grid, ScrollViewer scroll)
    {
        var scp = Descendants<ScrollContentPresenter>(scroll).FirstOrDefault();
        if (scp == null) return null;
        for (var i = 0; i < grid.Items.Count; i++)
        {
            if (grid.ItemContainerGenerator.ContainerFromIndex(i) is DataGridRow row
                && row.IsVisible
                && row.ActualHeight > 0
                && row.TranslatePoint(new Point(0, 0), scp).Y + row.ActualHeight > 1)
            {
                return grid.Items[i];
            }
        }
        return null;
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T item) yield return item;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var found in Descendants<T>(VisualTreeHelper.GetChild(root, i))) yield return found;
    }

    private static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private sealed class WpfBindingErrors : IDisposable
    {
        private readonly List<string> _errors = new List<string>();
        private readonly CaptureListener _listener;

        public WpfBindingErrors()
        {
            _listener = new CaptureListener(_errors);
            PresentationTraceSources.Refresh();
            PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Error;
            PresentationTraceSources.DataBindingSource.Listeners.Add(_listener);
        }

        public void AssertClean()
        {
            if (_errors.Count > 0)
                throw new Exception("WPF binding errors detected:\n" + string.Join("\n", _errors));
        }

        public void Dispose()
        {
            PresentationTraceSources.DataBindingSource.Listeners.Remove(_listener);
        }

        private sealed class CaptureListener : TraceListener
        {
            private readonly List<string> _errors;
            public CaptureListener(List<string> errors) { _errors = errors; }
            public override void Write(string message) { }
            public override void WriteLine(string message) { if (!string.IsNullOrWhiteSpace(message)) _errors.Add(message); }
        }
    }

    [DllImport("user32.dll", SetLastError = true)] private static extern bool OpenClipboard(IntPtr owner);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
}
