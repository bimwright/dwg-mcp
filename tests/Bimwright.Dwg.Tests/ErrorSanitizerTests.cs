using Bimwright.Dwg.Plugin;
using Xunit;

namespace Bimwright.Dwg.Tests
{
    public class ErrorSanitizerTests
    {
        [Fact]
        public void Sanitize_MasksPathsSecretsAndStackFrames()
        {
            var raw = "failed at C:\\Users\\Admin\\secret\\file.dwg auth_token=abc123\r\n   at Namespace.Type.Method()";

            var sanitized = ErrorSanitizer.Sanitize(raw);

            Assert.DoesNotContain("C:\\Users\\Admin", sanitized);
            Assert.DoesNotContain("abc123", sanitized);
            Assert.DoesNotContain("Namespace.Type.Method", sanitized);
            Assert.Contains("<path>", sanitized);
            Assert.Contains("<secret>", sanitized);
        }

        [Fact]
        public void Sanitize_MasksWindowsPathsWithSpaces()
        {
            var sanitized = ErrorSanitizer.Sanitize(
                @"AutoCAD refs missing at C:\Program Files\Autodesk\AutoCAD 2024\accoremgd.dll");

            Assert.DoesNotContain("Program Files", sanitized);
            Assert.DoesNotContain("AutoCAD 2024", sanitized);
            Assert.Contains("<path>", sanitized);
        }

        [Fact]
        public void Sanitize_MasksUncPathsWithSpaces()
        {
            var sanitized = ErrorSanitizer.Sanitize(
                @"failed at \\server\Shared Folder\Project A\file.dwg");

            Assert.DoesNotContain("Shared Folder", sanitized);
            Assert.DoesNotContain("Project A", sanitized);
            Assert.Contains("<path>", sanitized);
        }

        [Theory]
        [InlineData(@"No file at 'C:\Jobs\Tower A\plan.dwg'. The path must be reachable.", "No file at '<path>'. The path must be reachable.")]
        [InlineData(@"Access to the path 'C:\Jobs\plan.dwg' is denied.", "Access to the path '<path>' is denied.")]
        [InlineData(@"Could not find file '\\server\Shared Folder\plan.dwg'.", "Could not find file '<path>'.")]
        [InlineData(@"'C:\Jobs\O'Brien\plan.dwg' is in use.", "'<path>' is in use.")]
        [InlineData(@"'C:\Jobs\Owners' docs\plan.dwg' is in use.", "'<path>' is in use.")]
        [InlineData(@"'C:\Jobs\Owners' plan.dwg' is in use.", "'<path>' is in use.")]
        [InlineData(@"'C:\Jobs\tool.dll' is not a .NET assembly.", "'<path>' is not a .NET assembly.")]
        public void Sanitize_KeepsTheTextAfterASingleQuotedPath(string raw, string expected)
            => Assert.Equal(expected, ErrorSanitizer.Sanitize(raw));

        // When the closing quote is missing or another path follows, the rest of the line is masked as before.
        [Theory]
        [InlineData(@"cannot open 'C:\Jobs\O'Brien\plan.dwg")]
        [InlineData(@"cannot open 'C:\Jobs\Owners' docs\plan.dwg")]
        [InlineData(@"cannot open 'C:\Jobs\Owners' plan.dwg")]
        [InlineData(@"cannot open 'C:\Jobs\Owners' plan (1).dwg")]
        [InlineData(@"cannot copy 'C:\Jobs\a.dwg' to C:\Jobs\O'Brien docs\plan.dwg")]
        [InlineData(@"cannot copy 'C:\Jobs\a.dwg' to '\\server\O'Brien docs\plan.dwg'")]
        public void Sanitize_NeverLeaksPartOfAQuotedPath(string raw)
        {
            var sanitized = ErrorSanitizer.Sanitize(raw);

            Assert.Contains("<path>", sanitized);
            Assert.DoesNotContain("\\", sanitized);
            Assert.DoesNotContain("Brien", sanitized);
            Assert.DoesNotContain("docs", sanitized);
            Assert.DoesNotContain(".dwg", sanitized);
        }

        // BW-REDACT-001 FC-RED-01 / FC-RED-02: standalone/quoted CAD filenames and forward-slash paths are masked on wire.
        [Theory]
        [InlineData("Failed to save Tower East.dwg after edit.", "Tower East", "<drawing>")]
        [InlineData("Block from 'Site Plan Rev2.dwg' is locked.", "Site Plan", "<drawing>")]
        [InlineData("Exported detail_sheet.dxf failed.", "detail_sheet.dxf", "<drawing>")]
        [InlineData("Cannot read D:/Projects/Client Acme/Floor 1.dwg from disk.", "Client Acme", "<path>")]
        public void Sanitize_MasksStandaloneCadFilenamesAndForwardSlashPaths(string raw, string forbidden, string expectedMarker)
        {
            var sanitized = ErrorSanitizer.Sanitize(raw);

            Assert.DoesNotContain(forbidden, sanitized, System.StringComparison.OrdinalIgnoreCase);
            Assert.Contains(expectedMarker, sanitized);
        }

        // BW-REDACT-001 FC-RED-03: bare CAD extensions survive intact.
        [Theory]
        [InlineData("path must be an absolute drive or UNC path to a .dwg on the machine AutoCAD runs on.")]
        [InlineData("Expected a .dwg drawing. Templates, DXF, URLs and cloud identifiers are not supported.")]
        [InlineData("Output path extension must be .dxf or .dwg.")]
        [InlineData("Filter using (.dwg), '.dxf', `.dwt`, or *.dws.")]
        [InlineData(@"{""error"":""Expected a .dwg""}")]
        public void Sanitize_PreservesBareCadExtensions(string message)
        {
            Assert.Equal(message, ErrorSanitizer.Sanitize(message));
        }

        // BW-REDACT-001 FC-RED-04: bare extension next to real filename.
        [Fact]
        public void Sanitize_KeepsBareExtensionNextToRealCadFilename()
        {
            var sanitized = ErrorSanitizer.Sanitize("No .dwg file named Tower East.dwg; give a .dxf path, not Site Export.dxf.");

            Assert.DoesNotContain("Tower East", sanitized);
            Assert.DoesNotContain("Site Export", sanitized);
            Assert.StartsWith("No .dwg ", sanitized);
            Assert.Contains("; give a .dxf path", sanitized);
            Assert.Contains("<drawing>", sanitized);
        }
    }
}
