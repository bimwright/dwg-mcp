using Bimwright.Dwg.Plugin;
using Bimwright.Dwg.Plugin.Reports.Navigation;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Bimwright.Dwg.Tests;

// View size for a click on a dwg: link in the Reports window, in display units.
public sealed class ReportLinkZoomTests
{
    [Fact]
    public void Keep_mode_keeps_the_current_view_size_when_the_padded_entities_fit()
    {
        // A 600 x 600 column seen in a 20000 x 10000 view: only the center moves.
        Assert.Equal((20000d, 10000d), ReportLinkZoom.Plan(ReportLinkZoomMode.Keep, 20000, 10000, 600, 600));
    }

    [Fact]
    public void Keep_mode_zooms_out_with_the_same_aspect_ratio_when_the_entities_do_not_fit()
    {
        // 24000 x 12000 padded by 10 % is 28800 x 16800; a 1000 x 500 view must grow 33.6 times.
        var (width, height) = ReportLinkZoom.Plan(ReportLinkZoomMode.Keep, 1000, 500, 24000, 12000);
        Assert.Equal(33600d, width, 6);
        Assert.Equal(16800d, height, 6);
        Assert.True(width >= 28800 && height >= 16800);
        Assert.Equal(2d, width / height, 9);
    }

    [Fact]
    public void Keep_mode_never_zooms_in_on_a_point()
    {
        Assert.Equal((5000d, 2500d), ReportLinkZoom.Plan(ReportLinkZoomMode.Keep, 5000, 2500, 0, 0));
    }

    [Fact]
    public void Keep_mode_gives_the_same_size_on_a_second_click()
    {
        var first = ReportLinkZoom.Plan(ReportLinkZoomMode.Keep, 1000, 500, 24000, 12000);
        Assert.Equal(first, ReportLinkZoom.Plan(ReportLinkZoomMode.Keep, first.Width, first.Height, 24000, 12000));
    }

    [Theory]
    [InlineData(0, 500)]
    [InlineData(1000, 0)]
    [InlineData(double.NaN, 500)]
    [InlineData(1000, double.PositiveInfinity)]
    public void Keep_mode_falls_back_to_fit_when_the_current_view_size_is_unusable(double viewWidth, double viewHeight)
    {
        Assert.Equal((720d, 720d), ReportLinkZoom.Plan(ReportLinkZoomMode.Keep, viewWidth, viewHeight, 600, 600));
    }

    [Theory]
    [InlineData(600, 600, 720, 720)]     // 10 % margin on each side
    [InlineData(100, 0, 120, 20)]        // a horizontal line keeps a visible window
    [InlineData(0, 0, 2, 2)]             // a point gets the minimum margin of 1
    public void Fit_mode_keeps_the_2_2_0_padded_window(double boxWidth, double boxHeight, double width, double height)
    {
        Assert.Equal((width, height), ReportLinkZoom.Plan(ReportLinkZoomMode.Fit, 20000, 10000, boxWidth, boxHeight));
    }

    [Theory]
    [InlineData("\"fit\"", ReportLinkZoomMode.Fit)]
    [InlineData("\"FIT\"", ReportLinkZoomMode.Fit)]
    [InlineData("\"keep\"", ReportLinkZoomMode.Keep)]
    [InlineData("\"zoom\"", ReportLinkZoomMode.Keep)]
    [InlineData("1", ReportLinkZoomMode.Keep)]
    [InlineData("null", ReportLinkZoomMode.Keep)]
    public void Settings_reportLinkZoom_is_keep_unless_it_says_fit(string json, ReportLinkZoomMode expected)
        => Assert.Equal(expected, PluginSettings.NormalizeReportLinkZoom(JToken.Parse(json)));

    [Fact]
    public void Settings_without_reportLinkZoom_keep_the_zoom()
        => Assert.Equal(ReportLinkZoomMode.Keep, PluginSettings.NormalizeReportLinkZoom(null));
}
