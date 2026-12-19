using System;
using System.Diagnostics;
using System.IO;
using Bimwright.Dwg.Plugin;
using Bimwright.Dwg.Plugin.Export;
using Xunit;

namespace Bimwright.Dwg.Tests
{
    public class ExportPathPolicyTests
    {
        [Fact]
        public void Validate_RejectsRelativePath()
        {
            var result = ExportPathPolicy.ValidateAndNormalize(
                "relative/path/file.dxf",
                ".dxf",
                overwriteExisting: true,
                allowRepoOutput: true,
                out var error);

            Assert.Null(result);
            Assert.Contains("absolute path", error);
        }

        [Fact]
        public void Validate_RejectsMismatchedExtension()
        {
            string tempDir = Path.GetTempPath();
            string path = Path.Combine(tempDir, "file.txt");

            var result = ExportPathPolicy.ValidateAndNormalize(
                path,
                ".dxf",
                overwriteExisting: true,
                allowRepoOutput: true,
                out var error);

            Assert.Null(result);
            Assert.Contains("extension must be .dxf", error);
        }

        [Fact]
        public void Validate_ImageAllowsPngJpgJpegBmp()
        {
            string tempDir = Path.GetTempPath();
            var extensions = new[] { ".png", ".jpg", ".jpeg", ".bmp" };

            foreach (var ext in extensions)
            {
                string path = Path.Combine(tempDir, "file" + ext);
                var result = ExportPathPolicy.ValidateAndNormalize(
                    path,
                    ".image",
                    overwriteExisting: true,
                    allowRepoOutput: true,
                    out var error);

                Assert.NotNull(result);
                Assert.Null(error);
            }

            string badPath = Path.Combine(tempDir, "file.gif");
            var badResult = ExportPathPolicy.ValidateAndNormalize(
                badPath,
                ".image",
                overwriteExisting: true,
                allowRepoOutput: true,
                out var badError);

            Assert.Null(badResult);
            Assert.Contains("extension must be .png, .jpg, .jpeg, or .bmp", badError);
        }

        [Fact]
        public void Validate_RejectsExistingFileWithoutOverwrite()
        {
            string path = Path.GetTempFileName();
            try
            {
                var result = ExportPathPolicy.ValidateAndNormalize(
                    path,
                    Path.GetExtension(path),
                    overwriteExisting: false,
                    allowRepoOutput: true,
                    out var error);

                Assert.Null(result);
                Assert.Contains("already exists", error);
            }
            finally
            {
                if (File.Exists(path)) File.Delete(path);
            }
        }

        [Fact]
        public void Validate_AllowsExistingFileWithOverwrite()
        {
            string path = Path.GetTempFileName();
            try
            {
                var result = ExportPathPolicy.ValidateAndNormalize(
                    path,
                    Path.GetExtension(path),
                    overwriteExisting: true,
                    allowRepoOutput: true,
                    out var error);

                Assert.NotNull(result);
                Assert.Null(error);
            }
            finally
            {
                if (File.Exists(path)) File.Delete(path);
            }
        }

        [Fact]
        public void Validate_RejectsRepoRootOutputByDefault()
        {
            string repoDir = AppContext.BaseDirectory;
            // Let's walk up to find repo root
            while (!string.IsNullOrEmpty(repoDir))
            {
                if (Directory.Exists(Path.Combine(repoDir, ".git")) ||
                    File.Exists(Path.Combine(repoDir, ".git")) ||
                    File.Exists(Path.Combine(repoDir, "Bimwright.Dwg.sln")) ||
                    File.Exists(Path.Combine(repoDir, "src", "Bimwright.Dwg.sln")))
                {
                    break;
                }
                string parent = Path.GetDirectoryName(repoDir);
                if (parent == repoDir) break;
                repoDir = parent;
            }

            Assert.True(Directory.Exists(repoDir), "Repo root must exist for testing.");

            string path = Path.Combine(repoDir, "output.dxf");

            var result = ExportPathPolicy.ValidateAndNormalize(
                path,
                ".dxf",
                overwriteExisting: true,
                allowRepoOutput: false,
                out var error);

            Assert.Null(result);
            Assert.Contains("repository root is rejected", error);
        }

        [Fact]
        public void Validate_AllowsRepoRootOutputIfExplicit()
        {
            string repoDir = AppContext.BaseDirectory;
            // Let's walk up to find repo root
            while (!string.IsNullOrEmpty(repoDir))
            {
                if (Directory.Exists(Path.Combine(repoDir, ".git")) ||
                    File.Exists(Path.Combine(repoDir, ".git")) ||
                    File.Exists(Path.Combine(repoDir, "Bimwright.Dwg.sln")) ||
                    File.Exists(Path.Combine(repoDir, "src", "Bimwright.Dwg.sln")))
                {
                    break;
                }
                string parent = Path.GetDirectoryName(repoDir);
                if (parent == repoDir) break;
                repoDir = parent;
            }

            string path = Path.Combine(repoDir, "output.dxf");

            var result = ExportPathPolicy.ValidateAndNormalize(
                path,
                ".dxf",
                overwriteExisting: true,
                allowRepoOutput: true,
                out var error);

            Assert.NotNull(result);
            Assert.Null(error);
        }

        [Theory]
        [InlineData("C:foo.dxf")]
        [InlineData("\\foo.dxf")]
        public void Validate_RejectsPathRootedButNotFullyQualified(string path)
        {
            var result = ExportPathPolicy.ValidateAndNormalize(
                path,
                ".dxf",
                overwriteExisting: true,
                allowRepoOutput: true,
                out var error);

            Assert.Null(result);
            Assert.Contains("fully qualified", error);
        }

        [Theory]
        [InlineData(@"\\server\share\plan.dxf")]
        [InlineData("//server/share/plan.dxf")]
        [InlineData(@"\\?\C:\temp\plan.dxf")]
        [InlineData(@"\\?\UNC\server\share\plan.dxf")]
        [InlineData(@"\\.\C:\temp\plan.dxf")]
        public void Validate_RejectsUncAndDevicePaths(string path)
        {
            var result = ExportPathPolicy.ValidateAndNormalize(
                path, ".dxf", overwriteExisting: true, allowRepoOutput: true, out var error);

            Assert.Null(result);
            Assert.Contains("UNC", error, StringComparison.OrdinalIgnoreCase);
        }

        [Theory]
        [InlineData(@"C:\temp\plan.dxf:hidden")]
        [InlineData(@"C:\temp\plan*.dxf")]
        [InlineData(@"C:\temp\plan?.dxf")]
        [InlineData(@"C:\temp\plan.dxf.")]
        [InlineData(@" C:\temp\plan.dxf")]
        [InlineData(@"C:\temp\plan.dxf ")]
        public void Validate_RejectsAdsWildcardsAndTrailingDecorations(string path)
        {
            var result = ExportPathPolicy.ValidateAndNormalize(
                path, ".dxf", overwriteExisting: true, allowRepoOutput: true, out var error);

            Assert.Null(result);
            Assert.NotNull(error);
        }

        [Fact]
        public void Validate_RejectsProtectedDirectoriesAndAllowsGeneratedDefaultCaptureExactPath()
        {
            var bimwrightDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Bimwright", "dwg-mcp");
            var configTarget = Path.Combine(bimwrightDir, "dwgmcp.config.json");
            var errConfig = ExportPathPolicy.ValidateWriteFilePath(configTarget, "output_path", new[] { ".json" }, requireParentExists: false);
            Assert.NotNull(errConfig);
            Assert.Contains("protected", errConfig, StringComparison.OrdinalIgnoreCase);

            var startupDir = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
            if (!string.IsNullOrEmpty(startupDir))
            {
                var startupDxf = Path.Combine(startupDir, "payload.dxf");
                var resStartup = ExportPathPolicy.ValidateAndNormalize(
                    startupDxf, ".dxf", overwriteExisting: true, allowRepoOutput: true, out var startupErr);
                Assert.Null(resStartup);
                Assert.Contains("protected", startupErr, StringComparison.OrdinalIgnoreCase);
            }

            var capturesDir = PathAllowlist.CapturesDirectory;
            Directory.CreateDirectory(capturesDir);
            var generatedCapture = Path.Combine(capturesDir, "dwg-capture-test-" + Guid.NewGuid().ToString("N") + ".png");

            // Caller-supplied path under Bimwright/captures without explicit allowedExactPaths is blocked.
            var blocked = ExportPathPolicy.ValidateAndNormalize(
                generatedCapture, ".image", overwriteExisting: true, allowRepoOutput: true, out var blockedErr);
            Assert.Null(blocked);
            Assert.Contains("protected", blockedErr, StringComparison.OrdinalIgnoreCase);

            // Generated default capture path explicitly authorized via allowedExactPaths succeeds.
            var allowed = ExportPathPolicy.ValidateAndNormalize(
                generatedCapture, ".image", overwriteExisting: true, allowRepoOutput: true, out var allowedErr,
                allowedExactPaths: new[] { generatedCapture });
            Assert.NotNull(allowed);
            Assert.Null(allowedErr);
        }

        [Fact]
        public void Validate_RejectsDirectoryJunctionForWriteReadAndAttachImage()
        {
            if (!OperatingSystem.IsWindows()) return;
            var root = Path.Combine(Path.GetTempPath(), "dwg-junction-test-" + Guid.NewGuid().ToString("N"));
            var target = Path.Combine(root, "real");
            var link = Path.Combine(root, "link");
            Directory.CreateDirectory(target);
            try
            {
                using (var proc = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                }))
                {
                    Assert.NotNull(proc);
                    Assert.True(proc.WaitForExit(5000));
                    Assert.Equal(0, proc.ExitCode);
                }

                var throughLink = Path.Combine(link, "out.dxf");
                var resWrite = ExportPathPolicy.ValidateAndNormalize(
                    throughLink, ".dxf", overwriteExisting: true, allowRepoOutput: true, out var writeErr);
                Assert.Null(resWrite);
                Assert.Contains("junction", writeErr, StringComparison.OrdinalIgnoreCase);

                var readErr = ExportPathPolicy.ValidateReadFilePath(
                    Path.Combine(link, "script.lsp"), "file", new[] { ".lsp" }, requireExists: false);
                Assert.NotNull(readErr);
                Assert.Contains("junction", readErr, StringComparison.OrdinalIgnoreCase);

                var attachErr = ExportPathPolicy.ValidateNoAdsOrReparsePoint(
                    Path.Combine(link, "plan.png"), "path");
                Assert.NotNull(attachErr);
                Assert.Contains("junction", attachErr, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                try { if (Directory.Exists(link)) Directory.Delete(link); } catch { }
                try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
            }
        }

        [Theory]
        [InlineData(@"\\?\UNC\localhost\C$\Users\test\file.dxf", @"C:\Users\test\file.dxf")]
        [InlineData(@"\\?\UNC\127.0.0.1\D$\proj\file.dxf", @"D:\proj\file.dxf")]
        [InlineData(@"\\?\C:\Temp\file.dxf", @"C:\Temp\file.dxf")]
        public void NormalizeFinalPathPrefix_TranslatesLoopbackAdminSharesAndExtendedPrefixes(string input, string expected)
        {
            Assert.Equal(expected, ExportPathPolicy.NormalizeFinalPathPrefix(input));
        }

        [Theory]
        [InlineData(0x9000001Au, true)]
        [InlineData(0x9000101Au, true)]
        [InlineData(0x9000F01Au, true)]
        [InlineData(0xA0000003u, false)]
        [InlineData(0xA000000Cu, false)]
        [InlineData(0x90000018u, false)]
        public void IsCloudPlaceholderReparseTag_MatchesOnlyCloudPlaceholderSubtypes(uint tag, bool expected)
        {
            Assert.Equal(expected, ExportPathPolicy.IsCloudPlaceholderReparseTag(tag));
        }

        [Fact]
        public void Validate_RejectsMappedNetworkDriveAndPostResolutionUncPath()
        {
            if (!OperatingSystem.IsWindows()) return;

            var prevDrive = ExportPathPolicy.DriveTypeOverride.Value;
            var prevResolver = ExportPathPolicy.CanonicalResolverOverride.Value;
            try
            {
                // 1. Mapped network drive (DriveType.Network) rejected across export, write, and read validators.
                ExportPathPolicy.DriveTypeOverride.Value = root =>
                    root.StartsWith("Z:", StringComparison.OrdinalIgnoreCase) ? DriveType.Network : DriveType.Fixed;

                var exportNet = ExportPathPolicy.ValidateAndNormalize(
                    @"Z:\share\plan.dxf", ".dxf", overwriteExisting: true, allowRepoOutput: true, out var netErr);
                Assert.Null(exportNet);
                Assert.Contains("mapped network", netErr, StringComparison.OrdinalIgnoreCase);

                var writeNetErr = ExportPathPolicy.ValidateWriteFilePath(
                    @"Z:\share\plan.dwg", "output_path", new[] { ".dwg" }, requireParentExists: false);
                Assert.NotNull(writeNetErr);
                Assert.Contains("mapped network", writeNetErr, StringComparison.OrdinalIgnoreCase);

                var readNetErr = ExportPathPolicy.ValidateReadFilePath(
                    @"Z:\share\script.lsp", "file", new[] { ".lsp" }, requireExists: false);
                Assert.NotNull(readNetErr);
                Assert.Contains("mapped network", readNetErr, StringComparison.OrdinalIgnoreCase);

                // 2. Drive-letter path that resolves to a UNC path via GetFinalPathNameByHandleW is re-rejected.
                ExportPathPolicy.DriveTypeOverride.Value = _ => DriveType.Fixed;
                var target = Path.Combine(Path.GetTempPath(), "mapped-unc-" + Guid.NewGuid().ToString("N") + ".dxf");
                ExportPathPolicy.CanonicalResolverOverride.Value = p =>
                    string.Equals(p, target, StringComparison.OrdinalIgnoreCase)
                        ? @"\\fileserver\share\mapped.dxf"
                        : p;

                var exportUnc = ExportPathPolicy.ValidateAndNormalize(
                    target, ".dxf", overwriteExisting: true, allowRepoOutput: true, out var uncErr);
                Assert.Null(exportUnc);
                Assert.Contains("UNC", uncErr, StringComparison.OrdinalIgnoreCase);

                var readUncErr = ExportPathPolicy.ValidateReadFilePath(
                    target, "file", new[] { ".dxf" }, requireExists: false);
                Assert.NotNull(readUncErr);
                Assert.Contains("UNC", readUncErr, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                ExportPathPolicy.DriveTypeOverride.Value = prevDrive;
                ExportPathPolicy.CanonicalResolverOverride.Value = prevResolver;
            }
        }

        [Theory]
        [InlineData(Environment.SpecialFolder.ApplicationData, "Claude")]
        [InlineData(Environment.SpecialFolder.LocalApplicationData, @"Claude-Data\claude_test")]
        public void ClaudeDesktopConfig_IsProtected(Environment.SpecialFolder root, string folder)
        {
            var path = Path.Combine(Environment.GetFolderPath(root), folder, "claude_desktop_config.json");
            var err = ExportPathPolicy.ValidateWriteFilePath(path, "output_path", new[] { ".json" }, requireParentExists: false);
            Assert.Contains("protected", err, StringComparison.OrdinalIgnoreCase);
        }
    }
}
