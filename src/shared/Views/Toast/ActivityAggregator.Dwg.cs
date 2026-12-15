using System;
namespace Bimwright.Dwg.Plugin.Views.Toast
{
    public sealed partial class ActivityAggregator
    {
        // Preserve the AutoCAD completion adapter's explicit capture count, even without a thumbnail:
        // the Capture counter and its filter rows follow hasImage; the thumbnail follows imagePath.
        public bool RecordResult(string title, string body, bool success, bool hasImage,
            bool frameUsable, string imagePath = null, long? durationMs = null, string reportId = null)
            => RecordResultCore(title, body, success, imagePath, hasImage, frameUsable, durationMs, reportId);
    }
}
