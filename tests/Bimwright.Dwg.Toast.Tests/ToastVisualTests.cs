using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Bimwright.Dwg.Plugin.Localization;
using Bimwright.Dwg.Plugin.Views.Toast;

internal static class ToastVisualTests
{
    internal static void Run()
    {
        CheckThumbnailFrame();
        CheckThumbnailAsyncSafetyAndClickTarget();
        CheckPalette();
        CheckStatusMark();
        CheckShadowAndWaveFitWindow();
        CheckReportCounterClickAndFilter();
        CheckGlassOpacityAndPreview();
        CheckAppLine();
        CheckCountsShowOnlyInTheOpenCard();
        CheckLightweightPerfInvariants();
    }

    private static string WritePng(string name, int width, int height)
    {
        var pixels = new byte[width * height * 3];
        for (var i = 0; i < pixels.Length; i += 3)
        {
            pixels[i] = 0x60; pixels[i + 1] = 0x50; pixels[i + 2] = 0x40;
        }
        var source = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr24, null, pixels, width * 3);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        var path = Path.Combine(Path.GetTempPath(), name);
        using (var stream = File.Create(path))
            encoder.Save(stream);
        return path;
    }

    private static ActivitySnapshot CaptureSnapshot(string image) =>
        new ActivitySnapshot(1, false, 10, 0, image == null ? 0 : 1, "Capture View", "Saved", true, false, imagePath: image);

    private static void CheckThumbnailFrame()
    {
        var wide = WritePng("rvtmcp-toast-frame-wide.png", 400, 100);
        var tall = WritePng("rvtmcp-toast-frame-tall.png", 100, 400);
        var window = Create(motion: false);
        try
        {
            window.SetPosition(50, 50);
            window.Show();
            Pump(50);
            var host = Field<Border>(window, "_thumbnailHost");
            var imageFrame = Field<Border>(window, "_thumbnailImageFrame");
            var backFrame = Field<Border>(window, "_thumbnailBackFrame");
            var image = Field<Image>(window, "_thumbnailImage");
            if (host.Background != Brushes.Transparent)
                throw new Exception("Thumbnail slot background must stay transparent so narrow/portrait captures never show dark side bars.");
            Size? frame = null;
            double? cardHeight = null;
            foreach (var path in new[] { wide, tall })
            {
                window.Update(CaptureSnapshot(path));
                WaitUntil(() => string.Equals(window.DisplayedThumbnailPath, path, StringComparison.Ordinal) && image.Source != null, 1000);
                window.UpdateLayout();
                if (backFrame.Visibility != Visibility.Collapsed)
                    throw new Exception("Resting thumbnail must collapse the back cross-fade frame.");
                var centre = image.TranslatePoint(new Point(image.ActualWidth / 2, image.ActualHeight / 2), host);
                if (Math.Abs(centre.X - host.ActualWidth / 2) > 0.6 || Math.Abs(centre.Y - host.ActualHeight / 2) > 0.6)
                    throw new Exception($"The capture must be centred on both axes: image centre {centre}, frame {host.ActualWidth}x{host.ActualHeight}.");
                var border = imageFrame.BorderThickness.Left;
                if (Math.Abs(imageFrame.ActualWidth - (image.ActualWidth + 2 * border)) > 0.6
                    || Math.Abs(imageFrame.ActualHeight - (image.ActualHeight + 2 * border)) > 0.6)
                    throw new Exception("The hairline border frame must hug the image tightly with zero side bars.");
                if (imageFrame.ActualWidth > host.ActualWidth + 0.5 || imageFrame.ActualHeight > host.ActualHeight + 0.5)
                    throw new Exception("The capture must fit inside the slot.");
                // Letterboxed, not stretched: the wide one fills the width, the tall one the height.
                var fillsWidth = Math.Abs(imageFrame.ActualWidth - host.ActualWidth) < 0.6;
                var fillsHeight = Math.Abs(imageFrame.ActualHeight - host.ActualHeight) < 0.6;
                if (path == wide ? !fillsWidth || fillsHeight : fillsWidth || !fillsHeight)
                    throw new Exception("The capture must keep its aspect ratio inside the slot.");
                var size = new Size(host.ActualWidth, host.ActualHeight);
                if (frame != null && (Math.Abs(frame.Value.Width - size.Width) > 0.1 || Math.Abs(frame.Value.Height - size.Height) > 0.1))
                    throw new Exception("The slot must keep one size for every capture shape.");
                if (cardHeight != null && Math.Abs(cardHeight.Value - window.ActualHeight) > 0.1)
                    throw new Exception("The card must not change height between capture shapes.");
                frame = size;
                cardHeight = window.ActualHeight;
            }
        }
        finally { window.CloseImmediate(); }
        Console.WriteLine("PASS: thumbnail is centred with a tight hairline border over transparent glass, whatever the capture shape");
    }

    private static void CheckPalette()
    {
        foreach (var kind in new[] { ToolActivityKind.Read, ToolActivityKind.Write })
        {
            var vm = new McpToastViewModel { Success = true, Kind = kind };
            if (!ReferenceEquals(McpToastTheme.BuildAccentBrush(vm), McpToastTheme.OpticalRimBrush)
                || McpToastTheme.BuildIconBrush(vm) != McpToastTheme.Success)
                throw new Exception("Successful tools must use the neutral optical glass rim and emerald icon ink.");
        }
        var error = new McpToastViewModel { Success = false };
        if (!ReferenceEquals(McpToastTheme.BuildAccentBrush(error), McpToastTheme.OpticalRimBrush)
            || McpToastTheme.BuildIconBrush(error) != McpToastTheme.Error)
            throw new Exception("Errors must keep the neutral optical glass rim (no red card gradient) and crimson icon ink.");
        Console.WriteLine("PASS: neutral optical glass rim with semantic emerald/crimson icon inks");
    }

    /// <summary>
    /// Agent reports get a violet fourth counter. The card body never takes a click; only a report row of the
    /// expanded list opens something: that row's own report. Each counter filters the activity list: nothing is
    /// filtered until a counter is clicked, a second click shows all again, an empty counter takes no click, and
    /// every hover starts unfiltered.
    /// </summary>
    private static void CheckReportCounterClickAndFilter()
    {
        var list = new List<ToastActivityEntry>
        {
            new ToastActivityEntry("List Rooms", "12 rooms", true),
            new ToastActivityEntry("Set Parameter", "Read-only", false),
            new ToastActivityEntry("Capture View", "Saved", true, isCapture: true),
            new ToastActivityEntry("List Walls", "40 walls", true),
        };
        ActivitySnapshot Card(int ok, int failed, int images, int reports) => new ActivitySnapshot(
            1, false, ok, failed, images, list[list.Count - 1].Title, list[list.Count - 1].Body, list[list.Count - 1].Success,
            failed > 0, null, null, list.ToArray(), reports);
        var cursor = new Point(10, 10);
        const string firstReport = "0123456789abcdef0123456789abcdef";
        const string secondReport = "fedcba9876543210fedcba9876543210";
        var opened = new List<string>();
        var window = new McpToastWindow(Card(3, 1, 1, 0), null, null, opened.Add, null, null, () => cursor, () => false);
        try
        {
            window.CapturePointerBaseline();
            window.SetPosition(50, 50);
            window.Show();
            window.PlayEnterAnimation();
            Pump(40);
            var cells = Field<Grid[]>(window, "_dockCells");
            var root = Field<Border>(window, "_root");
            var panel = Field<ToastActivityPanel>(window, "_detailsPanel");
            int Filter() => Field<int>(window, "_filterColumn");
            void ClickCard()
            {
                window.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                    { RoutedEvent = UIElement.MouseLeftButtonUpEvent });
            }
            List<Border> Rows() => TreeChildren<Border>(panel).Where(b => Equals(b.Tag, "OutcomeCard")).ToList();
            // Real input: the tunnelling mouse down/up, which WPF re-raises as the left-button events on each element.
            void PressRow(Border row, bool release = true)
            {
                row.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                    { RoutedEvent = Mouse.PreviewMouseDownEvent });
                if (release)
                    row.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                        { RoutedEvent = Mouse.PreviewMouseUpEvent });
            }
            bool ClickCell(int column)
            {
                var click = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                    { RoutedEvent = UIElement.MouseLeftButtonUpEvent };
                cells[column].RaiseEvent(click);
                return click.Handled;
            }

            if (cells.Length != 4 || ToastPalette.Light.DotReport.Color != Color.FromRgb(0x7C, 0x3A, 0xED)
                || ToastPalette.Dark.DotReport.Color != Color.FromRgb(0xA7, 0x8B, 0xFA))
                throw new Exception("The dock must have four counters, and reports must be violet (Light #7C3AED, Dark #A78BFA).");
            if (root.Cursor == Cursors.Hand)
                throw new Exception("A card without a report shows no hand cursor.");
            ClickCard();
            if (opened.Count != 0)
                throw new Exception("A click on the card body must do nothing (History is no longer opened from the toast).");
            if (!ClickCell(3) || Filter() != -1 || cells[3].Cursor == Cursors.Hand || opened.Count != 0)
                throw new Exception("An empty counter must take no filter click and must not act as a card click.");

            list.Add(new ToastActivityEntry("Agent sent a report", "Moved 6 valves", true, reportId: firstReport));
            window.Update(Card(4, 1, 1, 1));
            if (Field<RollingToastNumber>(window, "_reportCount").Value != 1)
                throw new Exception("A report must be counted in the dock.");
            ClickCard();
            if (opened.Count != 0 || root.Cursor == Cursors.Hand)
                throw new Exception("The card body must take no click and show no hand cursor, even when the card holds a report.");

            cursor = new Point(24, 12);
            RaisePointer(window, Mouse.MouseEnterEvent);
            Pump(400);
            if (!Field<bool>(window, "_detailsRevealed") || panel.Entries.Count != 5)
                throw new Exception("Hover must show every result unfiltered: " + panel.Entries.Count);

            void ExpectFilter(int column, int count, Func<ToastActivityEntry, bool> match, string what)
            {
                var openedBefore = opened.Count;
                if (!ClickCell(column) || opened.Count != openedBefore)
                    throw new Exception("A counter click must be handled by the dock, never as a card click: " + what);
                if (Filter() != column || panel.Entries.Count != count || !panel.Entries.All(match)
                    || Field<int>(window, "_activeDockColumn") != column
                    || Enumerable.Range(0, 4).Any(i => Math.Abs(cells[i].Opacity - (i == column ? 1 : 0.45)) > 0.001))
                    throw new Exception($"Filtering {what} must list only those results, keep the lens on it and dim the rest "
                        + $"(filter {Filter()}, rows {panel.Entries.Count}).");
            }
            ExpectFilter(1, 1, e => !e.Success, "failures");
            ExpectFilter(3, 1, e => e.IsReport, "reports");
            var node = TreeChildren<Border>(panel).Single(b => Equals(b.Tag, "OutcomeNode"));
            if (((SolidColorBrush)node.Background).Color != ToastPalette.Light.DotReport.Color
                || System.Windows.Automation.AutomationProperties.GetName(node) != "Report")
                throw new Exception("A report in the activity list must carry the violet node named Report.");
            if (!ClickCell(3) || Filter() != -1 || panel.Entries.Count != 5 || cells.Any(c => Math.Abs(c.Opacity - 1) > 0.001))
                throw new Exception("A second click on the active counter must show every result again.");
            ExpectFilter(2, 1, e => e.IsCapture, "captures");
            ExpectFilter(0, 4, e => e.Success, "successes");

            // A new result that does not match stays out of the filtered list; a matching one joins it.
            list.Add(new ToastActivityEntry("Delete Element", "Pinned", false));
            window.Update(Card(4, 2, 1, 1));
            if (panel.Entries.Count != 4)
                throw new Exception("A failure must not join a success-only list.");
            list.Add(new ToastActivityEntry("List Doors", "8 doors", true));
            window.Update(Card(5, 2, 1, 1));
            if (panel.Entries.Count != 5 || !panel.Entries.All(e => e.Success))
                throw new Exception("A new success must join the success-only list.");

            // Each report row opens its own report; other rows take no click.
            list.Add(new ToastActivityEntry("Agent sent a report", "Fixed the read-only parameter", true, reportId: secondReport));
            window.Update(Card(6, 2, 1, 2));
            ExpectFilter(3, 2, e => e.IsReport, "both reports");
            var reportRows = Rows();
            if (reportRows.Count != 2 || reportRows.Any(r => r.Cursor != Cursors.Hand))
                throw new Exception("Report rows must show the hand cursor: " + reportRows.Count);
            var firstRow = reportRows.Single(r => ((ToastActivityEntry)r.DataContext).ReportId == firstReport);
            PressRow(firstRow, release: false);
            if (!(firstRow.RenderTransform is ScaleTransform pressed) || pressed.ScaleX >= 1 || opened.Count != 0)
                throw new Exception("Pressing a report row must sink it slightly and open nothing before release.");
            PressRow(firstRow);
            PressRow(reportRows.Single(r => ((ToastActivityEntry)r.DataContext).ReportId == secondReport));
            if (!opened.SequenceEqual(new[] { firstReport, secondReport }) || !firstRow.RenderTransform.Value.IsIdentity)
                throw new Exception("A report row must open its own report (older or newest) on release: " + string.Join(", ", opened));
            if (!ClickCell(3) || Filter() != -1)
                throw new Exception("A second click on the report counter must show every result again.");
            var plainRows = Rows().Where(r => !((ToastActivityEntry)r.DataContext).IsReport).ToList();
            if (plainRows.Count == 0 || plainRows.Any(r => r.Cursor == Cursors.Hand))
                throw new Exception("Rows that are not reports must not look clickable.");
            PressRow(plainRows[0]);
            if (opened.Count != 2)
                throw new Exception("A click on a row that is not a report must open nothing.");

            window.SetDarkTheme(true);
            if (!ReferenceEquals(Field<TextBlock>(window, "_reportLabel").Foreground, ToastPalette.Dark.TextSecondary))
                throw new Exception("Dark theme must recolour the report counter from the Dark palette.");
            window.SetDarkTheme(false);

            cursor = new Point(200, 200);
            RaisePointer(window, Mouse.MouseLeaveEvent);
            Pump(700);
            if (Field<bool>(window, "_detailsRevealed") || Filter() != -1 || cells.Any(c => Math.Abs(c.Opacity - 1) > 0.001))
                throw new Exception("Closing the details must clear the filter so the next hover starts unfiltered.");
        }
        finally { window.CloseImmediate(); }
        Console.WriteLine("PASS: violet report counter, no card-body click, report rows open their own report, and dock counters filter the list (toggle, empty, live, reset)");
    }

    private static IEnumerable<T> TreeChildren<T>(DependencyObject root) where T : DependencyObject
    {
        if (root == null) yield break;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T item) yield return item;
            foreach (var descendant in TreeChildren<T>(child)) yield return descendant;
        }
    }

    private static void AssertNoShaderEffects(DependencyObject root, string context)
    {
        if (root is UIElement u && u.Effect != null)
            throw new Exception($"{context}: unexpected WPF Effect ({u.Effect.GetType().Name}) on {u.GetType().Name}.");
        foreach (var element in TreeChildren<UIElement>(root))
        {
            if (element.Effect != null)
                throw new Exception($"{context}: unexpected WPF Effect ({element.Effect.GetType().Name}) on {element.GetType().Name}.");
        }
    }

    /// <summary>
    /// The toast is a transparent layered window, so anything past its bounds is cut off. Both Light and Dark
    /// 0-shader 2-layer elevation shadows must stay inside the 12 DIP window margin with zero edge clipping.
    /// </summary>
    private static void CheckShadowAndWaveFitWindow()
    {
        int MaxEdgeAlpha(McpToastWindow window)
        {
            window.UpdateLayout();
            const double scale = 2;
            var shot = new RenderTargetBitmap((int)Math.Round(window.ActualWidth * scale), (int)Math.Round(window.ActualHeight * scale),
                96 * scale, 96 * scale, PixelFormats.Pbgra32);
            shot.Render(window);
            int width = shot.PixelWidth, height = shot.PixelHeight;
            var pixels = new byte[width * height * 4];
            shot.CopyPixels(pixels, width * 4, 0);
            int Alpha(int x, int y) => pixels[(y * width + x) * 4 + 3];
            int top = 0, bottom = 0, left = 0, right = 0;
            for (var x = 0; x < width; x++) { top = Math.Max(top, Alpha(x, 0)); bottom = Math.Max(bottom, Alpha(x, height - 1)); }
            for (var y = 0; y < height; y++) { left = Math.Max(left, Alpha(0, y)); right = Math.Max(right, Alpha(width - 1, y)); }
            return Math.Max(Math.Max(top, bottom), Math.Max(left, right));
        }

        foreach (var dark in new[] { false, true })
        {
            var still = Create(motion: false);
            try
            {
                still.SetPosition(-3000, -3000);
                still.Show();
                still.SetDarkTheme(dark);
                still.PlayEnterAnimation();
                AssertNoShaderEffects(still, dark ? "Dark resting shadow" : "Light resting shadow");
                var edge = MaxEdgeAlpha(still);
                if (edge > 1)
                    throw new Exception($"{(dark ? "Dark" : "Light")} resting shadow is cut by the window edge (edge alpha={edge}).");
            }
            finally { still.CloseImmediate(); }
        }
        Console.WriteLine("PASS: Light and Dark 0-shader 2-layer shadows stay inside the 12 DIP window margin with zero edge clipping");
    }

    private const double TickLength = 13.95, CrossLength = 20.93;

    /// <summary>Length of the mark's own strokes in one colour; the ring, the disc and the light do not count.</summary>
    private static double Ink(ToastStatusMark mark, Color color)
    {
        mark.UpdateLayout();
        double Sum(Drawing drawing)
        {
            if (drawing is DrawingGroup group) return group.Children.Sum(Sum);
            if (!(drawing is GeometryDrawing stroke) || stroke.Pen == null || stroke.Pen.Thickness < 2
                || !(stroke.Pen.Brush is SolidColorBrush brush) || brush.Color != color) return 0;
            var length = 0.0;
            foreach (var figure in PathGeometry.CreateFromGeometry(stroke.Geometry).Figures)
            {
                var last = figure.StartPoint;
                foreach (var segment in figure.Segments)
                    foreach (var point in segment is PolyLineSegment many ? (IEnumerable<Point>)many.Points : new[] { ((LineSegment)segment).Point })
                    {
                        length += (point - last).Length;
                        last = point;
                    }
            }
            return length;
        }
        return VisualTreeHelper.GetDrawing(mark) is DrawingGroup all ? Sum(all) : 0;
    }

    /// <summary>Green tick, blue tick for a capture, violet tick for a report, or red cross; and no other mark.</summary>
    private static bool ShowsOnly(ToastStatusMark mark, ToastPalette palette, ToastEventKind kind)
    {
        bool Shows(ToastEventKind other, SolidColorBrush ink, double length) =>
            Math.Abs(Ink(mark, ink.Color) - (kind == other ? length : 0)) < 0.2;
        return Shows(ToastEventKind.Success, palette.Success, TickLength) && Shows(ToastEventKind.Capture, palette.Capture, TickLength)
            && Shows(ToastEventKind.Report, palette.DotReport, TickLength) && Shows(ToastEventKind.Error, palette.Error, CrossLength);
    }

    /// <summary>
    /// The tick used to be complete within one frame, while a new card was still fading in, so nobody saw it drawn.
    /// It must be written over time once the card is there, and be right at once when results come fast.
    /// </summary>
    private static void CheckStatusMark()
    {
        var elapsed = (DependencyProperty)typeof(ToastStatusMark).GetField("ElapsedProperty", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
        foreach (var dark in new[] { false, true })
        foreach (var kind in new[] { ToastEventKind.Success, ToastEventKind.Capture, ToastEventKind.Report, ToastEventKind.Error })
        {
            var success = kind != ToastEventKind.Error;
            var palette = ToastPalette.For(dark);
            var ink = (kind == ToastEventKind.Success ? palette.Success : kind == ToastEventKind.Capture ? palette.Capture
                : kind == ToastEventKind.Report ? palette.DotReport : palette.Error).Color;
            var full = success ? TickLength : CrossLength;
            var still = new ToastStatusMark();
            still.SetDarkTheme(dark);
            still.Show(kind);
            still.Measure(new Size(100, 100)); still.Arrange(new Rect(0, 0, 28, 28));
            if (!ShowsOnly(still, palette, kind))
                throw new Exception($"A resting mark must be complete (dark={dark}, {kind}).");

            double At(double ms, bool lightOnly)
            {
                typeof(ToastStatusMark).GetField("_lightOnly", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(still, lightOnly);
                still.SetValue(elapsed, ms);
                return Ink(still, ink);
            }
            var written = new[] { -50.0, 60, 180, 240, 300, 380, 500 }.Select(ms => At(ms, false)).ToList();
            if (written[0] != 0 || written[1] != 0 || Math.Abs(written[5] - full) > 0.2 || Math.Abs(written[6] - full) > 0.2
                || !(written[2] > 0 && written[2] < written[3] && written[3] < written[4] && written[4] < full - 0.5))
                throw new Exception($"The mark must be written over time ({kind}): {string.Join(", ", written.Select(x => x.ToString("0.0")))} of {full}.");
            if (success && new[] { 0.0, 100, 300, 450, 600 }.Any(ms => Math.Abs(At(ms, true) - full) > 0.2))
                throw new Exception("The tick must stay complete while only the light passes.");
        }

        var motion = true;
        McpToastWindow Card(bool success, bool dark = false)
        {
            var card = new McpToastWindow(
                new ActivitySnapshot(1, false, success ? 1 : 0, success ? 0 : 1, 0, "List Rooms", "Done", success, !success),
                null, null, null, null, null, () => new Point(-999, -999), () => motion, isDark: dark);
            card.SetPosition(50, 50);
            card.Show();
            return card;
        }

        var window = Card(true, dark: true);
        try
        {
            var mark = Field<ToastStatusMark>(window, "_mark");
            window.PlayEnterAnimation();
            var partial = 0;
            for (var i = 0; i < 100 && (i < 5 || mark.IsPlaying); i++)
            {
                Pump(10);
                var ink = Ink(mark, ToastPalette.Dark.Success.Color);
                if (ink > 0 && window.Opacity < 0.9)
                    throw new Exception($"The mark was written while the card was still fading in (opacity {window.Opacity:0.00}).");
                if (ink > 0.5 && ink < TickLength - 0.5) partial++;
            }
            if (partial == 0 || mark.IsPlaying || !ShowsOnly(mark, ToastPalette.Dark, ToastEventKind.Success))
                throw new Exception($"A new card must write its tick and then rest without a clock ({partial} partial pictures).");

            window.SetDarkTheme(false);
            if (!ShowsOnly(mark, ToastPalette.Light, ToastEventKind.Success))
                throw new Exception("The mark must follow a theme change.");

            // The first change is written. The ones that come faster than a mark is written show the finished mark.
            int good = 1, bad = 0;
            for (var i = 0; i < 8; i++)
            {
                var success = i % 2 == 1;
                if (success) good++; else bad++;
                window.Update(new ActivitySnapshot(1, false, good, bad, 0, "Call " + i, "Done", success, true));
                if (i == 0 ? !mark.IsPlaying : mark.IsPlaying || !ShowsOnly(mark, ToastPalette.Light, success ? ToastEventKind.Success : ToastEventKind.Error))
                    throw new Exception($"Result {i} of a burst must {(i == 0 ? "be written" : "show its finished mark at once")}.");
                Pump(30);
            }
        }
        finally { window.CloseImmediate(); }

        motion = false;
        window = Card(false);
        try
        {
            var mark = Field<ToastStatusMark>(window, "_mark");
            window.PlayEnterAnimation();
            if (mark.IsPlaying || !ShowsOnly(mark, ToastPalette.Light, ToastEventKind.Error))
                throw new Exception("Reduced motion must show the finished mark at once.");
            window.Update(new ActivitySnapshot(1, false, 1, 1, 0, "List Walls", "Done", true, true));
            if (mark.IsPlaying || !ShowsOnly(mark, ToastPalette.Light, ToastEventKind.Success))
                throw new Exception("Reduced motion must change the mark at once.");
        }
        finally { window.CloseImmediate(); }

        // Through the real aggregator: the newest result decides, and a failed capture or report is a failure.
        const string report = "0123456789abcdef0123456789abcdef";
        var results = new[]
        {
            (Name: "Capture View", Success: true, Image: "a.png", Report: (string)null, Kind: ToastEventKind.Capture),
            (Name: "List Rooms", Success: true, Image: null, Report: null, Kind: ToastEventKind.Success),
            (Name: "Agent sent a report", Success: true, Image: null, Report: report, Kind: ToastEventKind.Report),
            (Name: "Capture View", Success: false, Image: "a.png", Report: null, Kind: ToastEventKind.Error),
            (Name: "Capture View", Success: true, Image: "b.png", Report: null, Kind: ToastEventKind.Capture),
            (Name: "Agent sent a report", Success: false, Image: null, Report: report, Kind: ToastEventKind.Error),
            (Name: "Set Parameter", Success: false, Image: null, Report: null, Kind: ToastEventKind.Error),
            (Name: "List Walls", Success: true, Image: null, Report: null, Kind: ToastEventKind.Success)
        };
        foreach (var animated in new[] { false, true })
        {
            var activity = new ActivityAggregator(() => 60);
            var manager = new McpToastManager(System.Windows.Threading.Dispatcher.CurrentDispatcher, activity, motionEnabled: () => animated,
                cursorPosition: () => new Point(-999, -999));
            try
            {
                foreach (var result in results)
                {
                    activity.RecordResult(result.Name, "", result.Success, result.Image, true, 5, result.Report);
                    manager.Render();
                    var mark = Field<ToastStatusMark>(Field<McpToastWindow>(manager, "_window"), "_mark");
                    if (animated) WaitUntil(() => !mark.IsPlaying, 2000);
                    if (!ShowsOnly(mark, ToastPalette.Light, result.Kind))
                        throw new Exception($"{result.Name} (success={result.Success}) must show the {result.Kind} mark (animated={animated}).");
                }
            }
            finally { manager.DismissAllImmediate(); manager.Dispose(); }
        }
        Console.WriteLine("PASS: the status mark is green, blue for a capture, violet for a report and red for any failure, is written stroke by stroke after the card has faded in, keeps its tick while the light passes, is complete at once in a burst or with reduced motion, and rests without a clock");
    }

    private static void CheckGlassOpacityAndPreview()
    {
        var opacity = 88;
        var dark = false;
        var activity = new ActivityAggregator(() => 60);
        var manager = new McpToastManager(Dispatcher.CurrentDispatcher, activity, motionEnabled: () => false,
            glassOpacity: () => opacity, darkTheme: () => dark);
        try
        {
            // Open a preview status card (same path as adjusting the slider with no toast open).
            activity.ShowStatus("Glass opacity", "88%", 4);
            manager.Render();
            Pump(40);
            var window = Field<McpToastWindow>(manager, "_window");
            if (window == null)
                throw new Exception("Preview status card was not created.");
            var cardId = window.CardId;
            var width = window.ActualWidth;
            var height = window.ActualHeight;
            var glassBody = Field<Border>(window, "_glassBody");
            var root = Field<Border>(window, "_root");
            var toolText = Field<TextBlock>(window, "_toolText");

            byte MidAlpha(Border body) => ((LinearGradientBrush)body.Background).GradientStops[1].Color.A;
            var alpha88 = MidAlpha(glassBody);
            opacity = 80;
            manager.ApplyGlassOpacity();
            var alpha80 = MidAlpha(glassBody);
            if (alpha80 >= alpha88 || Math.Abs(alpha80 - 204) > 2)
                throw new Exception($"80% glass opacity must scale linearly (~204 alpha) and sit strictly below 88% (got 80%={alpha80}, 88%={alpha88}).");

            // Dragging updates both opacity and status body in place (same HWND & CardId, zero flicker).
            opacity = 50;
            manager.ApplyGlassOpacity();
            if (!activity.UpdateVisibleStatus("Glass opacity", "50%", 4))
                throw new Exception("UpdateVisibleStatus did not update the visible preview card.");
            manager.Render();
            Pump(40);
            var sameWindow = Field<McpToastWindow>(manager, "_window");
            var alpha50 = MidAlpha(glassBody);
            if (!ReferenceEquals(window, sameWindow) || sameWindow.CardId != cardId)
                throw new Exception("Live opacity preview recreated the toast window instead of updating in place.");
            if (Math.Abs(alpha50 - 128) > 2 || alpha50 >= alpha80 || alpha80 >= alpha88 || root.Opacity != 1 || toolText.Opacity != 1)
                throw new Exception($"50% < 80% < 88% glass must lower only background alpha (~128 at 50%; {alpha50} / {alpha80} / {alpha88}) while keeping text crisp.");
            if (Math.Abs(window.ActualWidth - width) > 0.1 || Math.Abs(window.ActualHeight - height) > 0.1)
                throw new Exception("Changing glass opacity resized the toast card.");

            opacity = 100;
            manager.ApplyGlassOpacity();
            var alpha100 = MidAlpha(glassBody);
            if (alpha100 != 255)
                throw new Exception($"100% opacity must render fully opaque glass (got alpha {alpha100}).");

            // Switching Dark Smoked vs Sculpted Light updates surface RGB, text ink and preserves opacity in place.
            Color MidColor(Border body) => ((LinearGradientBrush)body.Background).GradientStops[1].Color;
            var lightMid = MidColor(glassBody);
            dark = true;
            manager.ApplyDarkTheme();
            var darkMid = MidColor(glassBody);
            if (!ReferenceEquals(window, Field<McpToastWindow>(manager, "_window"))
                || darkMid.R >= lightMid.R || darkMid.A != 255
                || !ReferenceEquals(toolText.Foreground, ToastPalette.Dark.Text))
                throw new Exception("Dark Smoked switch must update surface & text ink in place while preserving opacity.");
            dark = false;
            manager.ApplyDarkTheme();
            if (!ReferenceEquals(toolText.Foreground, ToastPalette.Light.Text))
                throw new Exception("Switching back to Sculpted Light must restore light text ink.");

            // Switching to an activity card must not be overwritten by UpdateVisibleStatus; RearmVisible keeps it open.
            manager.DismissAllImmediate();
            activity.RecordResult("List Rooms", "Done", true, null, true);
            manager.Render();
            Pump(40);
            var activityWindow = Field<McpToastWindow>(manager, "_window");
            var activityGlass = Field<Border>(activityWindow, "_glassBody");
            if (activity.UpdateVisibleStatus("Glass opacity", "76%", 4))
                throw new Exception("UpdateVisibleStatus must never overwrite an open activity card.");
            activity.RearmVisible();
            opacity = 76;
            manager.ApplyGlassOpacity();
            if (!ReferenceEquals(activityWindow, Field<McpToastWindow>(manager, "_window")) || MidAlpha(activityGlass) >= alpha88)
                throw new Exception("Live opacity change on an open activity card must update its glass background in place.");
        }
        finally { manager.DismissAllImmediate(); manager.Dispose(); }
        Console.WriteLine("PASS: 50-100% glass opacity scales only background alpha, previews live in place without flicker, and preserves activity cards");
    }

    /// <summary>
    /// The resting card names its app and agent at once and in full, so cards of several hosts are never mixed up.
    /// Hovering adds the PID without moving or cutting the line.
    /// </summary>
    private static void CheckAppLine()
    {
        foreach (var identity in new[] { "AutoCAD 2022 · Claude", "AutoCAD 2024 · Codex", "Navisworks 2025 · Antigravity", "Inventor 2026 · Antigravity" })
        {
            var cursor = new Point(10, 10);
            var window = new McpToastWindow(
                new ActivitySnapshot(1, false, 4, 1, 0, "List Sheets", "Done", true, false),
                null, null, null, null, null, () => cursor, () => true, instanceIdentity: identity);
            try
            {
                window.CapturePointerBaseline(); window.SetPosition(50, 50); window.Show();
                window.PlayEnterAnimation();
                window.UpdateLayout();
                var line = Field<TextBlock>(window, "_titleText");
                var tool = Field<TextBlock>(window, "_toolText");
                var resting = window.ActualHeight;
                if (Program.PlainText(line) != identity || !line.IsVisible || line.ActualHeight < 10 || tool.Text != "List Sheets" || tool.Opacity < 0.99)
                    throw new Exception($"The app and the tool must both show from the first frame: '{Program.PlainText(line)}' / '{tool.Text}' ({tool.Opacity:0.##}).");
                AssertNotCut(line, "resting");
                Pump(300); // the card slides in first
                var at = line.TranslatePoint(new Point(0, 0), window);

                cursor = new Point(30, 14);
                RaisePointer(window, Mouse.MouseEnterEvent);
                WaitUntil(() => window.HasExpandedRows && !Field<Border>(window, "_dockExpandRow").HasAnimatedProperties, 1500);
                window.UpdateLayout();
                var moved = line.TranslatePoint(new Point(0, 0), window) - at;
                if (!Program.PlainText(line).StartsWith(identity + " · PID ") || moved.Length > 0.1)
                    throw new Exception($"Hovering must add the PID and keep the app line in place: {Program.PlainText(line)}, moved {moved}.");
                AssertNotCut(line, "expanded");

                cursor = new Point(200, 200);
                RaisePointer(window, Mouse.MouseLeaveEvent);
                WaitUntil(() => !window.HasExpandedRows && Program.PlainText(line) == identity && Math.Abs(window.ActualHeight - resting) < 0.5, 1500);
                if (Program.PlainText(line) != identity || Math.Abs(window.ActualHeight - resting) > 0.5)
                    throw new Exception("Leaving must bring back the resting card: " + Program.PlainText(line));
            }
            finally { window.CloseImmediate(); }
        }

        var status = new McpToastWindow(new ActivitySnapshot(4, true, 0, 0, 0, "Glass opacity", "80%", true, false),
            null, null, null, null, null, () => new Point(-999, -999), () => true, instanceIdentity: "AutoCAD 2027 · Claude");
        try
        {
            status.Show();
            if (Field<Border>(status, "_identityRow").ActualHeight > 0.1)
                throw new Exception("A status card has no app line.");
        }
        finally { status.CloseImmediate(); }
        Console.WriteLine("PASS: the resting card names its app and agent in full, hovering adds the PID in place, status cards have no app line");
    }

    /// <summary>
    /// The resting card is two lines and 300 DIP wide: the app and agent, then the tool with its full name. The numbers
    /// need their words to be understood, so they show only in the open card, and there they stay readable in every language.
    /// </summary>
    private static void CheckCountsShowOnlyInTheOpenCard()
    {
        const string identity = "Navisworks 2027 · Antigravity", tool = "Create Diameter Dimension";
        const double fullSize = 11.5;
        try
        {
            foreach (var locale in LocaleResolver.SupportedLocales)
            {
                L.Initialize(locale);
                var cursor = new Point(10, 10);
                var window = new McpToastWindow(new ActivitySnapshot(1, false, 128, 12, 24, tool, "Done", true, true, reports: 13),
                    null, null, null, null, null, () => cursor, () => false, instanceIdentity: identity);
                try
                {
                    window.CapturePointerBaseline(); window.SetPosition(50, 50); window.Show(); window.PlayEnterAnimation();
                    Pump(40);
                    window.UpdateLayout();
                    var width = Field<Border>(window, "_root").ActualWidth;
                    if (Math.Abs(width - 300) > 0.1)
                        throw new Exception($"{locale}: the card must be 300 DIP wide, not {width:0.#}.");
                    var shown = VisibleTexts(window);
                    if (!shown.SequenceEqual(new[] { CloseGlyph, identity, tool }.OrderBy(t => t, StringComparer.Ordinal)))
                        throw new Exception($"{locale}: the resting card must show the app line, the tool and the close button only: {string.Join(" | ", shown)}.");
                    AssertNotCut(Field<TextBlock>(window, "_titleText"), "resting");
                    AssertNotCut(Field<TextBlock>(window, "_toolText"), "resting");

                    cursor = new Point(24, 12);
                    RaisePointer(window, Mouse.MouseEnterEvent);
                    WaitUntil(() => window.HasExpandedRows, 1500);
                    window.UpdateLayout();
                    shown = VisibleTexts(window);
                    foreach (var word in new[] { "success", "failed", "capture", "report" }.Select(k => L.T("toast.activity." + k)))
                        if (!shown.Contains(word))
                            throw new Exception($"{locale}: the open card must name the counter '{word}': {string.Join(" | ", shown)}.");
                    foreach (var (field, count) in new[] { ("_successCount", 128), ("_failedCount", 12), ("_captureCount", 24), ("_reportCount", 13) })
                        if (!Field<RollingToastNumber>(window, field).IsVisible || Field<RollingToastNumber>(window, field).Value != count)
                            throw new Exception($"{locale}: the open card must show {count} in {field}.");
                    // It opened under the pointer, over the counters. The newest row below has the same text.
                    if (Field<TextBlock>(window, "_toolText").ToolTip != null)
                        throw new Exception($"{locale}: the tool name must have no tooltip: it covers the counters of the open card.");
                    var dock = Field<Border>(window, "_counterDock");
                    var size = fullSize * dock.TransformToAncestor(window).TransformBounds(new Rect(0, 0, 100, 10)).Width / 100;
                    if (size < 10)
                        throw new Exception($"{locale}: the counters shrink to {size:0.0} DIP; they must stay at 10 or more.");
                    if (TreeChildren<Border>(dock).Any(b => b.Width == 6 && b.Height == 6))
                        throw new Exception($"{locale}: a counter has its word and needs no dot.");
                }
                finally { window.CloseImmediate(); }
            }
        }
        finally { L.Initialize("en"); }

        // LW-03 on what the user sees: a burst while the card rests must show its last counts when the card opens.
        var activity = new ActivityAggregator(() => 60);
        var manager = new McpToastManager(Dispatcher.CurrentDispatcher, activity, motionEnabled: () => false, instanceIdentity: () => identity);
        try
        {
            activity.RecordResult("Query", "ok", true, null, true);
            manager.ScheduleRender();
            for (var i = 1; i <= 50; i++)
                if (activity.RecordResult("Burst tool " + i, "ok", i % 10 != 0, null, true)) manager.ScheduleRender();
            var window = Field<McpToastWindow>(manager, "_window");
            WaitUntil(() => Field<TextBlock>(window, "_toolText").Text == "Burst tool 50", 1500);
            typeof(McpToastWindow).GetMethod("BeginDetailsReveal", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(window, null);
            window.UpdateLayout();
            foreach (var (field, count) in new[] { ("_successCount", 46), ("_failedCount", 5) })
            {
                var number = Field<RollingToastNumber>(window, field);
                if (!number.IsVisible || number.RollPosition != count)
                    throw new Exception($"After a burst the open card must show {count} in {field}, not {number.RollPosition}.");
            }
        }
        finally { manager.DismissAllImmediate(); manager.Dispose(); }
        Console.WriteLine("PASS: the 300 DIP resting card shows only the app line and the full tool name; the open card names every count, readable in every language, also after a burst");

        List<string> VisibleTexts(McpToastWindow window) => TreeChildren<TextBlock>(window)
            .Where(t => t.IsVisible && t.ActualWidth > 0)
            .Select(Program.PlainText).Where(t => !string.IsNullOrWhiteSpace(t)).OrderBy(t => t, StringComparer.Ordinal).ToList();
    }

    private const string CloseGlyph = "\uE711";

    private static void AssertNotCut(TextBlock line, string state)
    {
        var full = new TextBlock { FontFamily = line.FontFamily, FontSize = line.FontSize, FontWeight = line.FontWeight, Text = Program.PlainText(line) };
        full.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var room = ((FrameworkElement)line.Parent).ActualWidth - line.Margin.Left - line.Margin.Right;
        if (full.DesiredSize.Width > room + 0.5)
            throw new Exception($"The {state} card cuts '{full.Text}': needs {full.DesiredSize.Width:0.#}, has {room:0.#}.");
    }

    /// <summary>
    /// Performance guardrails preventing regression back to software-rasterized shaders, per-frame HWND resizing,
    /// hidden-dock animation churn, or unpaced 60 Hz burst repaints on AutoCAD's main UI thread.
    /// </summary>
    private static void CheckLightweightPerfInvariants()
    {
        var activity = new ActivityAggregator(() => 60);
        var manager = new McpToastManager(Dispatcher.CurrentDispatcher, activity, motionEnabled: () => true,
            darkTheme: () => true, glassOpacity: () => 84, showBranding: () => true,
            instanceIdentity: () => "AutoCAD 2027 · Claude");
        try
        {
            // 1. Leading call renders immediately (0 ms delay) in the right initial theme/opacity with zero ShaderEffects.
            activity.RecordResult("Query Walls", "12 walls", true, null, true);
            manager.ScheduleRender();
            var win = Field<McpToastWindow>(manager, "_window");
            if (win == null)
                throw new Exception("First ScheduleRender must open the toast immediately without burst delay.");
            AssertNoShaderEffects(win, "fresh dark toast");

            // 2. Burst of 50 rapid tool calls via ScheduleRender coalesces intermediate repaints while preserving all 50 entries.
            var vm = (Bimwright.Dwg.Plugin.Presentation.Toast.ToastCardViewModel)win.DataContext;
            var vmNotifies = 0;
            vm.PropertyChanged += (_, __) => vmNotifies++;
            for (var i = 1; i <= 50; i++)
            {
                if (activity.RecordResult("Burst Tool " + i, "ok " + i, i % 10 != 0, null, true))
                    manager.ScheduleRender();
            }
            if (vmNotifies > 2)
                throw new Exception($"ScheduleRender failed to coalesce rapid burst (immediate VM notifications={vmNotifies}).");
            WaitUntil(() => vm.Succeeded + vm.Failed == 51, 500);
            if (vm.RecentEntries.Count != 51 || vm.Title != "Burst Tool 50")
                throw new Exception($"Coalesced burst lost final state (entries={vm.RecentEntries.Count}, title='{vm.Title}').");
            if (vmNotifies > 4)
                throw new Exception($"50-call burst repainted too often ({vmNotifies} times; expected <= 4).");

            // 3. Hover expand + collapse (including branding!) triggers <= 2 HWND SizeChanged events total.
            var cursor = new Point(10, 10);
            var hWin = new McpToastWindow(activity.TakeRender().Card, null, null, null, null, null,
                () => cursor, () => true, "AutoCAD 2027 · Claude", isDark: true, glassOpacity: 84, showBranding: true);
            try
            {
                hWin.CapturePointerBaseline();
                hWin.SetPosition(50, 50);
                hWin.Show();
                Pump(60);
                var sizeChanges = 0;
                hWin.SizeChanged += (_, __) => sizeChanges++;
                cursor = new Point(24, 12);
                RaisePointer(hWin, Mouse.MouseEnterEvent);
                WaitUntil(() => hWin.HasExpandedRows && !Field<ToastActivityPanel>(hWin, "_detailsPanel").HasAnimatedProperties, 600);
                AssertNoShaderEffects(hWin, "expanded dark toast with branding");
                // Sweeping mouse across card starts zero clocks and causes zero SizeChanged.
                var sizeAfterOpen = sizeChanges;
                for (var p = 0; p < 20; p++)
                {
                    cursor = new Point(30 + p * 5, 16 + p);
                    RaisePointer(hWin, Mouse.MouseMoveEvent);
                }
                if (sizeChanges != sizeAfterOpen)
                    throw new Exception("MouseMove sweep resized the card.");
                cursor = new Point(300, 300);
                RaisePointer(hWin, Mouse.MouseLeaveEvent);
                WaitUntil(() => !hWin.HasExpandedRows && Field<Grid>(hWin, "_brandRow").Visibility == Visibility.Collapsed, 600);
                if (sizeChanges > 2)
                    throw new Exception($"Full hover expand+collapse (with branding) must resize HWND at most twice, got {sizeChanges}.");
            }
            finally { hWin.CloseImmediate(); }

            // 4. Remote Desktop (SM_REMOTESESSION) automatically disables animations for crisp instant updates.
            var prevRemote = McpToastWindow.RemoteSessionDetectorForTests;
            try
            {
                McpToastWindow.RemoteSessionDetectorForTests = () => true;
                if (McpToastWindow.DefaultMotionEnabled())
                    throw new Exception("DefaultMotionEnabled must return false during a Remote Desktop session.");
                var rdpWin = new McpToastWindow(
                    new ActivitySnapshot(9, false, 1, 0, 0, "List Rooms", "Done", true, false),
                    null, null, null, null, null, () => new Point(-999, -999));
                try
                {
                    rdpWin.SetPosition(50, 50);
                    rdpWin.Show();
                    rdpWin.PlayEnterAnimation();
                    if (rdpWin.Opacity != 1 || rdpWin.HasAnimatedProperties)
                        throw new Exception("Remote Desktop session must open toast instantaneously with zero enter animation clocks.");
                }
                finally { rdpWin.CloseImmediate(); }
            }
            finally { McpToastWindow.RemoteSessionDetectorForTests = prevRemote; }
        }
        finally
        {
            manager.DismissAllImmediate();
            manager.Dispose();
        }
        Console.WriteLine("PASS: lightweight perf invariants (0 ShaderEffects, <=2 HWND resizes with branding, ScheduleRender 50-call burst coalescing, RDP auto-instant)");
    }

    private static void CheckThumbnailAsyncSafetyAndClickTarget()
    {
        var pathA = WritePng("dwgmcp-toast-t01-a.png", 320, 200);
        var pathB = WritePng("dwgmcp-toast-t01-b.png", 360, 240);
        var pathC = WritePng("dwgmcp-toast-t01-c.png", 280, 280);
        var corruptPath = Path.Combine(Path.GetTempPath(), "dwgmcp-toast-t01-corrupt.png");
        var oversizedPath = Path.Combine(Path.GetTempPath(), "dwgmcp-toast-t01-oversized.png");
        var missingPath = Path.Combine(Path.GetTempPath(), "dwgmcp-toast-t01-missing-never-created.png");
        File.WriteAllBytes(corruptPath, new byte[] { 0x00, 0x01, 0x02, 0x03 });
        File.WriteAllBytes(oversizedPath, new byte[8 * 1024 * 1024 + 64]);
        if (File.Exists(missingPath)) File.Delete(missingPath);

        var uiThreadId = Thread.CurrentThread.ManagedThreadId;
        var prevLoader = McpToastWindow.ThumbnailLoaderForTests;
        var prevOpen = McpToastWindow.ThumbnailOpenHandlerForTests;
        var prevRemote = McpToastWindow.RemoteSessionDetectorForTests;

        void ClickThumbnail(McpToastWindow win)
        {
            var host = Field<Border>(win, "_thumbnailHost");
            host.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
            {
                RoutedEvent = UIElement.MouseLeftButtonUpEvent
            });
        }

        try
        {
            // T02.1 + T02.2: Initial image decodes on a background thread; ctor & Show return immediately while load is blocked.
            var initStarted = new ManualResetEventSlim(false);
            var initGate = new ManualResetEventSlim(false);
            var loaderThreads = new List<int>();
            McpToastWindow.ThumbnailLoaderForTests = p =>
            {
                lock (loaderThreads) loaderThreads.Add(Thread.CurrentThread.ManagedThreadId);
                if (string.Equals(p, pathA, StringComparison.Ordinal))
                {
                    initStarted.Set();
                    initGate.Wait(2000);
                }
                return McpToastWindow.LoadThumbnail(p);
            };
            var initDismisses = 0;
            var initWin = new McpToastWindow(CaptureSnapshot(pathA), null, _ => initDismisses++, null, null, null,
                () => new Point(-999, -999), () => true);
            try
            {
                initWin.SetPosition(50, 50);
                initWin.Show();
                var front = Field<Image>(initWin, "_thumbnailImage");
                var toolText = Field<TextBlock>(initWin, "_toolText");
                if (toolText.Text != "Capture View")
                    throw new Exception("T02.1: card title must render before async thumbnail decode completes.");
                if (front.Source != null || initWin.DisplayedThumbnailPath != null)
                    throw new Exception("T02.1: constructor/Show must not decode or bind thumbnail synchronously on UI thread.");
                if (!initStarted.Wait(1000))
                    throw new Exception("T02.1: initial thumbnail load did not start on background thread.");
                initGate.Set();
                WaitUntil(() => front.Source != null && string.Equals(initWin.DisplayedThumbnailPath, pathA, StringComparison.Ordinal), 1500);
                if (front.Source == null || !string.Equals(initWin.DisplayedThumbnailPath, pathA, StringComparison.Ordinal))
                    throw new Exception("T02.1: initial thumbnail failed to appear after background decode released.");
                if (loaderThreads.Count == 0 || loaderThreads.Any(id => id == uiThreadId))
                    throw new Exception("T02.2: initial thumbnail decode ran on the UI dispatcher thread.");
            }
            finally
            {
                initGate.Set();
                initWin.CloseImmediate();
            }

            // T01.1: While A is displayed and B is still loading in background, clicking opens A (never B).
            var opened = new List<string>();
            McpToastWindow.ThumbnailOpenHandlerForTests = p => opened.Add(p);
            var bStarted = new ManualResetEventSlim(false);
            var bGate = new ManualResetEventSlim(false);
            McpToastWindow.ThumbnailLoaderForTests = p =>
            {
                lock (loaderThreads) loaderThreads.Add(Thread.CurrentThread.ManagedThreadId);
                if (string.Equals(p, pathB, StringComparison.Ordinal))
                {
                    bStarted.Set();
                    bGate.Wait(2000);
                }
                return McpToastWindow.LoadThumbnail(p);
            };
            var dismissCount = 0;
            var t01a = new McpToastWindow(CaptureSnapshot(pathA), null, _ => dismissCount++, null, null, null,
                () => new Point(-999, -999), () => true);
            try
            {
                t01a.SetPosition(50, 50);
                t01a.Show();
                var front = Field<Image>(t01a, "_thumbnailImage");
                WaitUntil(() => front.Source != null && string.Equals(t01a.DisplayedThumbnailPath, pathA, StringComparison.Ordinal), 1500);
                var sourceA = front.Source;
                t01a.Update(CaptureSnapshot(pathB));
                if (!bStarted.Wait(1000))
                    throw new Exception("T01.1: B background decode did not start.");
                if (!ReferenceEquals(front.Source, sourceA) || !string.Equals(t01a.DisplayedThumbnailPath, pathA, StringComparison.Ordinal))
                    throw new Exception("T01.1: displayed image/path shifted to B while B was still decoding.");
                ClickThumbnail(t01a);
                if (opened.Count != 1 || !string.Equals(opened[0], pathA, StringComparison.Ordinal))
                    throw new Exception($"T01.1: expected click while A is shown to open A, got [{string.Join(", ", opened)}].");
            }
            finally
            {
                bGate.Set();
                t01a.CloseImmediate();
            }

            // T01.2: Click is locked during the 180 ms cross-fade (Cursor == null, no dismiss/open), then opens B once settled.
            opened.Clear();
            dismissCount = 0;
            bStarted.Reset();
            bGate.Reset();
            var t01b = new McpToastWindow(CaptureSnapshot(pathA), null, _ => dismissCount++, null, null, null,
                () => new Point(-999, -999), () => true);
            try
            {
                t01b.SetPosition(50, 50);
                t01b.Show();
                var host = Field<Border>(t01b, "_thumbnailHost");
                var front = Field<Image>(t01b, "_thumbnailImage");
                var back = Field<Image>(t01b, "_thumbnailBack");
                WaitUntil(() => front.Source != null && string.Equals(t01b.DisplayedThumbnailPath, pathA, StringComparison.Ordinal) && t01b.IsThumbnailClickable, 1500);
                t01b.Update(CaptureSnapshot(pathB));
                if (!bStarted.Wait(1000))
                    throw new Exception("T01.2: B background decode did not start.");
                bGate.Set();
                WaitUntil(() => back.Source != null && !t01b.IsThumbnailClickable, 1000);
                if (t01b.IsThumbnailClickable || host.Cursor != null)
                    throw new Exception("T01.2: thumbnail click/hand cursor must be locked during cross-fade.");
                ClickThumbnail(t01b);
                if (opened.Count != 0 || dismissCount != 0)
                    throw new Exception("T01.2: click during cross-fade must neither open a file nor dismiss the card.");
                WaitUntil(() => t01b.IsThumbnailClickable && back.Source == null, 1000);
                if (!t01b.IsThumbnailClickable || host.Cursor != Cursors.Hand || !string.Equals(t01b.DisplayedThumbnailPath, pathB, StringComparison.Ordinal))
                    throw new Exception("T01.2: settled B thumbnail must restore hand cursor and target B.");
                ClickThumbnail(t01b);
                if (opened.Count != 1 || !string.Equals(opened[0], pathB, StringComparison.Ordinal) || dismissCount != 1)
                    throw new Exception($"T01.2: settled click must open B once and dismiss (opened={opened.Count}, dismiss={dismissCount}).");
            }
            finally
            {
                bGate.Set();
                t01b.CloseImmediate();
            }

            // T01.3 + T02.4: Corrupt, deleted, disallowed, or oversized B never becomes click target and disables open on hide.
            McpToastWindow.ThumbnailLoaderForTests = p =>
            {
                lock (loaderThreads) loaderThreads.Add(Thread.CurrentThread.ManagedThreadId);
                return McpToastWindow.LoadThumbnail(p);
            };
            foreach (var badPath in new[] { corruptPath, missingPath, @"C:\Windows\System32\cmd.exe.png", oversizedPath })
            {
                opened.Clear();
                var badWin = new McpToastWindow(CaptureSnapshot(pathA), null, _ => { }, null, null, null,
                    () => new Point(-999, -999), () => false);
                try
                {
                    badWin.SetPosition(50, 50);
                    badWin.Show();
                    var row = Field<Border>(badWin, "_thumbnailRow");
                    WaitUntil(() => row.Visibility == Visibility.Visible && string.Equals(badWin.DisplayedThumbnailPath, pathA, StringComparison.Ordinal), 1500);
                    badWin.Update(CaptureSnapshot(badPath));
                    WaitUntil(() => row.Visibility == Visibility.Collapsed && badWin.DisplayedThumbnailPath == null, 1500);
                    if (row.Visibility != Visibility.Collapsed || badWin.IsThumbnailClickable || badWin.DisplayedThumbnailPath != null)
                        throw new Exception($"T01.3: bad thumbnail '{badPath}' must hide the row and disable clicks.");
                    ClickThumbnail(badWin);
                    if (opened.Count != 0)
                        throw new Exception($"T01.3: clicking after bad thumbnail '{badPath}' must open nothing.");
                }
                finally { badWin.CloseImmediate(); }
            }

            // T01.4: A -> B -> C with B completing AFTER C keeps C displayed and clickable (never overwritten by stale B).
            opened.Clear();
            bStarted.Reset();
            bGate.Reset();
            var bFinished = new ManualResetEventSlim(false);
            McpToastWindow.ThumbnailLoaderForTests = p =>
            {
                lock (loaderThreads) loaderThreads.Add(Thread.CurrentThread.ManagedThreadId);
                if (string.Equals(p, pathB, StringComparison.Ordinal))
                {
                    bStarted.Set();
                    bGate.Wait(2000);
                    var bmp = McpToastWindow.LoadThumbnail(p);
                    bFinished.Set();
                    return bmp;
                }
                return McpToastWindow.LoadThumbnail(p);
            };
            var t014 = new McpToastWindow(CaptureSnapshot(pathA), null, _ => { }, null, null, null,
                () => new Point(-999, -999), () => false);
            try
            {
                t014.SetPosition(50, 50);
                t014.Show();
                var front = Field<Image>(t014, "_thumbnailImage");
                WaitUntil(() => string.Equals(t014.DisplayedThumbnailPath, pathA, StringComparison.Ordinal), 1500);
                t014.Update(CaptureSnapshot(pathB));
                if (!bStarted.Wait(1000))
                    throw new Exception("T01.4: B decode did not start.");
                t014.Update(CaptureSnapshot(pathC));
                WaitUntil(() => string.Equals(t014.DisplayedThumbnailPath, pathC, StringComparison.Ordinal) && front.Source != null, 1500);
                var sourceC = front.Source;
                bGate.Set();
                bFinished.Wait(1000);
                Pump(120);
                if (!ReferenceEquals(front.Source, sourceC) || !string.Equals(t014.DisplayedThumbnailPath, pathC, StringComparison.Ordinal))
                    throw new Exception("T01.4: stale B completion overwrote C.");
                ClickThumbnail(t014);
                if (opened.Count != 1 || !string.Equals(opened[0], pathC, StringComparison.Ordinal))
                    throw new Exception($"T01.4: expected click to open C, got [{string.Join(", ", opened)}].");
            }
            finally
            {
                bGate.Set();
                t014.CloseImmediate();
            }

            // T01.5: Closing the card while B is decoding discards B completely with zero resurrection or file open.
            opened.Clear();
            bStarted.Reset();
            bGate.Reset();
            bFinished.Reset();
            var t015 = new McpToastWindow(CaptureSnapshot(pathA), null, _ => { }, null, null, null,
                () => new Point(-999, -999), () => true);
            try
            {
                t015.SetPosition(50, 50);
                t015.Show();
                var row = Field<Border>(t015, "_thumbnailRow");
                var front = Field<Image>(t015, "_thumbnailImage");
                WaitUntil(() => string.Equals(t015.DisplayedThumbnailPath, pathA, StringComparison.Ordinal), 1500);
                t015.Update(CaptureSnapshot(pathB));
                if (!bStarted.Wait(1000))
                    throw new Exception("T01.5: B decode did not start.");
                t015.CloseImmediate();
                bGate.Set();
                bFinished.Wait(1000);
                Pump(120);
                if (front.Source != null || t015.DisplayedThumbnailPath != null || t015.IsThumbnailClickable || opened.Count != 0)
                    throw new Exception("T01.5: late decode completion mutated or resurrected a closed toast.");
            }
            finally
            {
                bGate.Set();
                t015.CloseImmediate();
            }

            // T02.2 + T02.3: Remote Desktop (motion disabled via SM_REMOTESESSION) still decodes off UI thread with zero animations.
            var rdpThreads = new List<int>();
            McpToastWindow.RemoteSessionDetectorForTests = () => true;
            McpToastWindow.ThumbnailLoaderForTests = p =>
            {
                lock (rdpThreads) rdpThreads.Add(Thread.CurrentThread.ManagedThreadId);
                return McpToastWindow.LoadThumbnail(p);
            };
            var rdpWin = new McpToastWindow(CaptureSnapshot(pathA), null, _ => { }, null, null, null,
                () => new Point(-999, -999), motionEnabled: null);
            try
            {
                rdpWin.SetPosition(50, 50);
                rdpWin.Show();
                var row = Field<Border>(rdpWin, "_thumbnailRow");
                var host = Field<Border>(rdpWin, "_thumbnailHost");
                var frontFrame = Field<Border>(rdpWin, "_thumbnailImageFrame");
                WaitUntil(() => row.Visibility == Visibility.Visible && string.Equals(rdpWin.DisplayedThumbnailPath, pathA, StringComparison.Ordinal), 1500);
                if (row.HasAnimatedProperties || host.HasAnimatedProperties || frontFrame.HasAnimatedProperties)
                    throw new Exception("T02.3: RDP initial thumbnail must not create animation clocks.");
                rdpWin.Update(CaptureSnapshot(pathB));
                WaitUntil(() => string.Equals(rdpWin.DisplayedThumbnailPath, pathB, StringComparison.Ordinal), 1500);
                if (row.HasAnimatedProperties || host.HasAnimatedProperties || frontFrame.HasAnimatedProperties || !rdpWin.IsThumbnailClickable)
                    throw new Exception("T02.3: RDP updated thumbnail must settle immediately with zero animation clocks.");
                if (rdpThreads.Count < 2 || rdpThreads.Any(id => id == uiThreadId))
                    throw new Exception($"T02.2/T02.3: RDP thumbnail loads must execute off the UI thread (ui={uiThreadId}, seen=[{string.Join(",", rdpThreads)}]).");
            }
            finally { rdpWin.CloseImmediate(); }

            if (loaderThreads.Any(id => id == uiThreadId))
                throw new Exception($"T02.2: at least one thumbnail load ran on UI thread {uiThreadId}.");
        }
        finally
        {
            McpToastWindow.ThumbnailLoaderForTests = prevLoader;
            McpToastWindow.ThumbnailOpenHandlerForTests = prevOpen;
            McpToastWindow.RemoteSessionDetectorForTests = prevRemote;
            foreach (var p in new[] { corruptPath, oversizedPath, missingPath })
                try { if (File.Exists(p)) File.Delete(p); } catch { }
        }
        Console.WriteLine("PASS: T01/T02 thumbnail async decode on worker thread (init/update/RDP), click-target integrity, cross-fade lock, stale/bad-file/close safety");
    }

    private static void RaisePointer(McpToastWindow window, RoutedEvent kind)
    {
        window.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount) { RoutedEvent = kind });
    }

    private static McpToastWindow Create(bool motion = true) => new McpToastWindow(
        new ActivitySnapshot(1, false, 9, 0, 0, "List Rooms", "Done", true, false),
        null, null, null, null, null, () => new Point(-999, -999), () => motion);

    private static T Field<T>(object owner, string name) => (T)owner.GetType()
        .GetField(name, BindingFlags.NonPublic | BindingFlags.Instance).GetValue(owner);

    private static void WaitUntil(Func<bool> condition, int maxMilliseconds)
    {
        var start = Environment.TickCount;
        while (!condition() && unchecked(Environment.TickCount - start) < maxMilliseconds)
            Pump(20);
    }

    private static void Pump(int milliseconds)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(milliseconds) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start(); Dispatcher.PushFrame(frame);
    }
}
