using System;

namespace Bimwright.Dwg.Plugin.Reports.Navigation
{
    /// <summary>How a click on a dwg: link sets the view (settings.json reportLinkZoom).</summary>
    public enum ReportLinkZoomMode
    {
        /// <summary>Center the linked entities and keep the user's zoom; zoom out only when they do not fit.</summary>
        Keep,

        /// <summary>Zoom to the linked entities plus a margin (2.2.0 to 2.5.x behavior).</summary>
        Fit,
    }

    /// <summary>
    /// View size for a dwg: link click, in display units. Host-free: the navigator measures the
    /// entities in the current view's display axes and centers the view on them.
    /// </summary>
    public static class ReportLinkZoom
    {
        /// <summary>Margin around the linked entities, as a share of their size.</summary>
        public const double Margin = 0.1;

        /// <summary>Smallest margin, so a point or a horizontal line keeps a visible window.</summary>
        public const double MinPad = 1.0;

        /// <summary>
        /// Keep: the current view size when the padded entities fit, otherwise that size scaled by one
        /// factor until they do, so the aspect ratio stays the viewport's. Fit: the padded entities.
        /// </summary>
        public static (double Width, double Height) Plan(ReportLinkZoomMode mode, double viewWidth, double viewHeight, double boxWidth, double boxHeight)
        {
            var pad = Math.Max(Math.Max(boxWidth, boxHeight) * Margin, MinPad);
            var width = boxWidth + 2 * pad;
            var height = boxHeight + 2 * pad;
            if (mode == ReportLinkZoomMode.Fit || !Usable(viewWidth) || !Usable(viewHeight))
                return (width, height);
            var scale = Math.Max(1.0, Math.Max(width / viewWidth, height / viewHeight));
            return (viewWidth * scale, viewHeight * scale);
        }

        private static bool Usable(double size) => size > 0 && !double.IsInfinity(size);
    }
}
