namespace Bimwright.Dwg.Plugin
{
    /// <summary>Pure toast appearance validation, shared by settings.json, the toast and Reports.</summary>
    public static class PreferenceValues
    {
        public const int DefaultToastOpacityPercent = 80;
        public const int MinToastOpacityPercent = 50;
        public const int MaxToastOpacityPercent = 100;
        public const int ToastOpacityStepPercent = 2;
        public const string ToastThemeLight = "light";
        public const string ToastThemeDark = "dark";
        public const string DefaultToastTheme = ToastThemeLight;

        /// <summary>Clamps to 50-100 and snaps to the 2% slider step; a missing value is the default 80.</summary>
        public static int ToastOpacityPercent(int? percent)
        {
            if (!percent.HasValue)
                return DefaultToastOpacityPercent;
            var clamped = percent.Value;
            if (clamped < MinToastOpacityPercent)
                clamped = MinToastOpacityPercent;
            else if (clamped > MaxToastOpacityPercent)
                clamped = MaxToastOpacityPercent;
            var offset = clamped - MinToastOpacityPercent;
            var snapped = MinToastOpacityPercent + ((offset + ToastOpacityStepPercent / 2) / ToastOpacityStepPercent) * ToastOpacityStepPercent;
            return snapped > MaxToastOpacityPercent ? MaxToastOpacityPercent : snapped;
        }

        public static string ToastTheme(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return DefaultToastTheme;
            var normalized = value.Trim().ToLowerInvariant();
            switch (normalized)
            {
                case ToastThemeDark:
                    return ToastThemeDark;
                case ToastThemeLight:
                default:
                    // Legacy "auto" and unknown values fall back cleanly to Light.
                    return DefaultToastTheme;
            }
        }

        public static bool ResolveToastDark(string preference) =>
            string.Equals(ToastTheme(preference), ToastThemeDark, System.StringComparison.Ordinal);
    }
}
