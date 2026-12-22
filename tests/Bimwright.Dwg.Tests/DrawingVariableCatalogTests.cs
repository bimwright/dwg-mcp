using System;
using System.Globalization;
using Bimwright.Dwg.Plugin.Drawing;
using Xunit;

namespace Bimwright.Dwg.Tests
{
    public class DrawingVariableCatalogTests
    {
        [Fact]
        public void Allowlist_ExposesExactlyPlan4Variables()
        {
            var readables = new[] { "CLAYER", "INSUNITS", "LUNITS", "DIMSCALE", "TEXTSIZE", "OSMODE", "ORTHOMODE" };
            var writables = new[] { "CLAYER", "DIMSCALE", "TEXTSIZE", "OSMODE", "ORTHOMODE" };
            var unreadables = new[] { "FILEDIA", "SAVETIME", "BOGUS" };

            foreach (var r in readables)
            {
                Assert.True(SystemVariableCatalog.IsReadable(r), $"Should be readable: {r}");
                Assert.True(SystemVariableCatalog.IsReadable(r.ToLowerInvariant()), $"Case-insensitive should be readable: {r}");
            }

            foreach (var w in writables)
            {
                Assert.True(SystemVariableCatalog.IsWritable(w), $"Should be writable: {w}");
            }

            foreach (var ur in unreadables)
            {
                Assert.False(SystemVariableCatalog.IsReadable(ur), $"Should not be readable: {ur}");
                Assert.False(SystemVariableCatalog.IsWritable(ur), $"Should not be writable: {ur}");
            }

            Assert.False(SystemVariableCatalog.IsWritable("INSUNITS"), "INSUNITS should be read-only.");
            Assert.False(SystemVariableCatalog.IsWritable("LUNITS"), "LUNITS should be read-only.");
        }

        [Theory]
        [InlineData("CLAYER", "0", "0")]
        [InlineData("CLAYER", 123, "123")]
        [InlineData("DIMSCALE", 1, 1.0d)]
        [InlineData("DIMSCALE", "2.5", 2.5d)]
        [InlineData("OSMODE", "3", 3)]
        [InlineData("OSMODE", 16384.0d, 16384)]
        public void Coerce_SuccessfullyCoercesValidValues(string name, object input, object expected)
        {
            var success = SystemVariableCatalog.TryCoerceValue(name, input, out var coerced, out var error);

            Assert.True(success, error);
            Assert.Equal(expected, coerced);
            Assert.Null(error);
        }

        [Fact]
        public void Coerce_RejectsUnknownVariables()
        {
            var success = SystemVariableCatalog.TryCoerceValue("BOGUS", "value", out var coerced, out var error);

            Assert.False(success);
            Assert.Null(coerced);
            Assert.Contains("unknown system variable", error);
        }

        [Fact]
        public void Coerce_RejectsInvalidCoercions()
        {
            var success = SystemVariableCatalog.TryCoerceValue("DIMSCALE", "not-a-number", out var coerced, out var error);

            Assert.False(success);
            Assert.Null(coerced);
            Assert.Contains("cannot be coerced", error);
        }

        [Theory]
        [InlineData("en-US")]
        [InlineData("vi-VN")]
        [InlineData("ru-RU")]
        [InlineData("es-ES")]
        [InlineData("fr-FR")]
        [InlineData("ar-SA")]
        public void Coerce_ReadsDecimalPointTheSameUnderEveryRegionalFormat(string culture)
        {
            InCulture(culture, () =>
            {
                AssertCoerces("DIMSCALE", "2.5", 2.5d);
                AssertCoerces("TEXTSIZE", "0.5", 0.5d);
                AssertCoerces("DIMSCALE", 2.5d, 2.5d);
                AssertCoerces("DIMSCALE", 1L, 1d);
            });
        }

        [Theory]
        [InlineData("en-US")]
        [InlineData("vi-VN")]
        [InlineData("ru-RU")]
        [InlineData("es-ES")]
        [InlineData("fr-FR")]
        [InlineData("ar-SA")]
        public void Coerce_RefusesDecimalCommaUnderEveryRegionalFormat(string culture)
        {
            InCulture(culture, () => AssertRefuses("DIMSCALE", "2,5", "value '2,5' cannot be coerced to variable type Double"));
        }

        [Theory]
        [InlineData("en-US")]
        [InlineData("vi-VN")]
        [InlineData("ru-RU")]
        [InlineData("es-ES")]
        [InlineData("fr-FR")]
        [InlineData("ar-SA")]
        public void Coerce_IntegerVariablesNeverDropSeparatorsUnderAnyRegionalFormat(string culture)
        {
            InCulture(culture, () =>
            {
                AssertCoerces("OSMODE", "16384", 16384);
                AssertRefuses("OSMODE", "16.384", "value '16.384' cannot be coerced to variable type Int");
                AssertRefuses("OSMODE", "16,384", "value '16,384' cannot be coerced to variable type Int");
            });
        }

        [Theory]
        [InlineData("en-US")]
        [InlineData("vi-VN")]
        [InlineData("ru-RU")]
        [InlineData("es-ES")]
        [InlineData("fr-FR")]
        [InlineData("ar-SA")]
        public void Coerce_WritesNumbersAsTextWithDecimalPointUnderEveryRegionalFormat(string culture)
        {
            InCulture(culture, () =>
            {
                AssertCoerces("CLAYER", 2.5d, "2.5");
                AssertRefuses("OSMODE", 3000000000.5d, "value '3000000000.5' cannot be coerced to variable type Int");
            });
        }

        private static void AssertCoerces(string name, object input, object expected)
        {
            var success = SystemVariableCatalog.TryCoerceValue(name, input, out var coerced, out var error);

            Assert.True(success, error);
            Assert.Equal(expected, coerced);
        }

        private static void AssertRefuses(string name, object input, string expectedError)
        {
            var success = SystemVariableCatalog.TryCoerceValue(name, input, out var coerced, out var error);

            Assert.False(success, $"{name} accepted '{input}' as {coerced}");
            Assert.Null(coerced);
            Assert.Equal(expectedError, error);
        }

        private static void InCulture(string name, Action action)
        {
            var previous = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(name);
                action();
            }
            finally
            {
                CultureInfo.CurrentCulture = previous;
            }
        }
    }
}
