using System;
using System.IO;
using Bimwright.Dwg.Plugin;
using Bimwright.Dwg.Plugin.Views.Toast;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Bimwright.Dwg.Tests;

[CollectionDefinition("Toast position settings", DisableParallelization = true)]
public sealed class ToastPositionSettingsCollection { }

[Collection("Toast position settings")]
public sealed class ToastPositionSettingsTests
{
    [Fact]
    public void Saved_position_survives_branding_idle_changes_and_reset_preserves_other_keys()
    {
        var folder = Path.Combine(Path.GetTempPath(), "dwg-toast-position-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "settings.json");
        PluginSettings.FilePathOverride = path;
        try
        {
            File.WriteAllText(path, "{\"other\":42,\"enableToast\":false}");
            Assert.True(PluginSettings.SaveToastPosition(new ToastPositionOptions(true, true, true, -140, 20)));
            var read = PluginSettings.LoadToastPosition();
            Assert.True(read.Right && read.Bottom && read.DragEnabled && read.HasOffset);
            Assert.Equal(-140, read.OffsetX);
            Assert.Equal(20, read.OffsetY);
            Assert.True(PluginSettings.SaveShowBranding(true));
            Assert.True(PluginSettings.SaveToastIdleSeconds(30));
            Assert.True(PluginSettings.LoadToastPosition().HasOffset);
            Assert.True(PluginSettings.SaveToastPosition(read.WithOffset(null, null)));
            Assert.False(PluginSettings.LoadToastPosition().HasOffset);
            Assert.Equal(42, (int)JObject.Parse(File.ReadAllText(path))["other"]);
            File.WriteAllText(path, "broken json");
            Assert.False(PluginSettings.LoadToastPosition().HasOffset);
            Assert.False(PluginSettings.SaveToastPosition(read));
            Assert.Equal("broken json", File.ReadAllText(path));
        }
        finally { PluginSettings.FilePathOverride = null; Directory.Delete(folder, true); }
    }

    [Fact]
    public void Inline_capture_keeps_count_and_actual_duration_in_recent_timeline()
    {
        var activity = new ActivityAggregator();
        activity.RecordResult("Capture View", "Returned inline", true, true, true, durationMs: 155);
        var card = activity.TakeRender().Card;
        Assert.Equal(1, card.Images);
        Assert.Equal(155, card.RecentEntries[0].DurationMs);
        Assert.Contains("155 ms", card.RecentEntries[0].TooltipText);
    }

    [Fact]
    public void Malformed_position_values_use_finite_defaults()
    {
        var read = PluginSettings.ReadToastPosition(JObject.Parse("{\"toastHorizontalAlign\":true,\"toastDragEnabled\":\"true\",\"toastDragOffset\":{\"x\":\"NaN\",\"y\":3}}"));
        Assert.False(read.Right || read.Bottom || read.HasOffset);
        Assert.True(read.DragEnabled); // Q11-Toast: drag is on unless the file turns it off with a real boolean
    }

    [Fact]
    public void Drag_is_on_by_default_including_existing_settings_and_only_an_explicit_false_turns_it_off()
    {
        Assert.True(new ToastPositionOptions().DragEnabled);
        var existing = PluginSettings.ReadToastPosition(JObject.Parse("{\"enableToast\":true}"));
        Assert.False(existing.Right || existing.Bottom || existing.HasOffset);
        Assert.True(existing.DragEnabled);
        Assert.False(PluginSettings.ReadToastPosition(JObject.Parse("{\"toastDragEnabled\":false}")).DragEnabled);
    }

    [Theory]
    [InlineData(null, 80)]
    [InlineData(0, 50)]
    [InlineData(30, 50)]
    [InlineData(49, 50)]
    [InlineData(50, 50)]
    [InlineData(51, 52)]
    [InlineData(70, 70)]
    [InlineData(71, 72)]
    [InlineData(88, 88)]
    [InlineData(99, 100)]
    [InlineData(100, 100)]
    [InlineData(150, 100)]
    public void Toast_opacity_clamps_and_snaps_to_2_percent_steps(int? raw, int expected)
    {
        Assert.Equal(expected, PreferenceValues.ToastOpacityPercent(raw));
    }

    [Fact]
    public void Toast_theme_normalizes_to_light_or_dark_and_auto_is_light()
    {
        Assert.Equal("light", PreferenceValues.ToastTheme(null));
        Assert.Equal("light", PreferenceValues.ToastTheme(""));
        Assert.Equal("light", PreferenceValues.ToastTheme("auto"));
        Assert.Equal("light", PreferenceValues.ToastTheme("AUTO"));
        Assert.Equal("light", PreferenceValues.ToastTheme("sepia"));
        Assert.Equal("dark", PreferenceValues.ToastTheme("  DARK "));
        Assert.Equal("light", PreferenceValues.ToastTheme("Light"));

        Assert.False(PreferenceValues.ResolveToastDark(null));
        Assert.False(PreferenceValues.ResolveToastDark("auto"));
        Assert.False(PreferenceValues.ResolveToastDark("light"));
        Assert.True(PreferenceValues.ResolveToastDark("dark"));
    }

    [Fact]
    public void Toast_opacity_and_theme_round_trip_and_keep_other_settings()
    {
        var folder = Path.Combine(Path.GetTempPath(), "dwg-toast-appearance-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "settings.json");
        PluginSettings.FilePathOverride = path;
        try
        {
            Assert.Equal(80, PluginSettings.LoadToastOpacity()); // no file yet
            Assert.Equal("light", PluginSettings.LoadToastTheme());

            File.WriteAllText(path, "{\"showBranding\":true,\"toastTheme\":\"auto\",\"toastOpacity\":\"90\",\"custom\":7}");
            Assert.Equal("light", PluginSettings.LoadToastTheme()); // legacy "auto" reads as light
            Assert.Equal(80, PluginSettings.LoadToastOpacity()); // a string is not an opacity

            Assert.True(PluginSettings.SaveToastOpacity(77));
            Assert.True(PluginSettings.SaveToastTheme("DARK"));
            Assert.Equal(78, PluginSettings.LoadToastOpacity());
            Assert.Equal("dark", PluginSettings.LoadToastTheme());

            var raw = JObject.Parse(File.ReadAllText(path));
            Assert.Equal(78, (int)raw["toastOpacity"]);
            Assert.Equal("dark", (string)raw["toastTheme"]);
            Assert.Equal(7, (int)raw["custom"]);
            Assert.True((bool)raw["showBranding"]);

            File.WriteAllText(path, "broken json");
            Assert.Equal(80, PluginSettings.LoadToastOpacity());
            Assert.Equal("light", PluginSettings.LoadToastTheme());
            Assert.False(PluginSettings.SaveToastTheme("dark"));
            Assert.False(PluginSettings.SaveToastOpacity(90));
            Assert.Equal("broken json", File.ReadAllText(path));
        }
        finally { PluginSettings.FilePathOverride = null; Directory.Delete(folder, true); }
    }
}
