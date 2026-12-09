using System.IO;
using System;
using System.Linq;
using System.Diagnostics;
using System.Threading.Tasks;
using Bimwright.Dwg.Server;
using Bimwright.Dwg.Server.Tools;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Bimwright.Dwg.Tests
{
    public class LispSecurityScannerTests
    {
        [Fact]
        public void Blank_lines_do_not_cause_quadratic_scan_time()
        {
            // Warm up compiled patterns; leave a broad margin for slower CI hosts.
            LispSecurityScanner.ScanText("(princ)");
            var code = new string('\n', 200_000) + "(princ)";
            var watch = Stopwatch.StartNew();
            var report = LispSecurityScanner.ScanText(code);
            watch.Stop();
            Assert.Equal("clean", report.Verdict);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"Blank-line scan took {watch.Elapsed}.");
        }

        [Fact]
        public async Task Inspection_file_errors_hide_paths_and_secrets_at_the_tool_boundary()
        {
            var directory = @"C:\dwg-inspect-missing-" + Guid.NewGuid();
            var path = directory + @"\password=probe-private-value.lsp";
            var response = JObject.Parse(await QueryTools.InspectLisp(file: path));
            Assert.False((bool)response["ok"]);
            var error = (string)response["error"];
            Assert.Contains("cannot read file", error);
            Assert.DoesNotContain(directory, error);
            Assert.DoesNotContain("probe-private-value", error);
        }

        [Fact]
        public void Finding_limit_does_not_hide_later_high_severity_rules()
        {
            var code = string.Concat(Enumerable.Repeat("; (arxunload \"unused\")\n", 200))
                + "(vl-file-delete \"C:/never-executed.dwg\")";
            var report = LispSecurityScanner.ScanText(code);
            Assert.Equal("dangerous", report.Verdict);
            Assert.True(report.High > 0);
            Assert.True(report.Findings.Count <= 200);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Incomplete_scan_is_refused_for_inline_and_file_inputs(bool useFile)
        {
            var code = new string(' ', LispSecurityScanner.MaxScanChars)
                + "(vl-file-delete \"C:/never-executed.dwg\")";
            var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".lsp");
            try
            {
                if (useFile) File.WriteAllText(path, code);
                var report = useFile
                    ? LispSecurityScanner.ScanFile(path, out _)
                    : LispSecurityScanner.ScanText(code);
                Assert.Equal("dangerous", report.Verdict);
                Assert.Contains(report.Findings, f => (string)f["category"] == "truncated");
            }
            finally { if (File.Exists(path)) File.Delete(path); }
        }

        [Fact]
        public void Clean_lisp_returns_clean()
        {
            var rep = LispSecurityScanner.ScanText("(defun c:HELLO () (princ \"hi\") (princ))");
            Assert.Equal("clean", rep.Verdict);
            Assert.Empty(rep.Findings);
        }

        [Theory]
        [InlineData("(startapp \"calc.exe\")")]
        [InlineData("(shell \"dir\")")]
        [InlineData("(vl-file-delete \"c:/x.dwg\")")]
        [InlineData("(vl-registry-write key \"val\" \"data\")")]
        [InlineData("(arxload \"evil.arx\")")]
        [InlineData("(vlax-create-object \"WScript.Shell\")")]
        [InlineData("(setq f (open \"acaddoc.lsp\" \"w\"))")]
        public void Dangerous_tokens_verdict_dangerous(string code)
        {
            var rep = LispSecurityScanner.ScanText(code);
            Assert.Equal("dangerous", rep.Verdict);
            Assert.True(rep.High > 0);
        }

        [Theory]
        [InlineData("SHELL notepad.exe")]
        [InlineData("_.shell\nnotepad.exe")]
        [InlineData("(princ)\n'SHELL notepad.exe")]
        [InlineData("\r\n\r\n\t _.SHELL notepad.exe")]
        [InlineData("(\n\tshell \"dir\")")]
        [InlineData("(command \"_.SHELL\" \"notepad.exe\")")]
        [InlineData("(command-s \".SHELL\" \"notepad.exe\")")]
        [InlineData("(vl-cmdf \"_SHELL\" \"notepad.exe\")")]
        public void Shell_command_forms_are_flagged_without_execution(string code)
        {
            var report = LispSecurityScanner.ScanText(code);
            Assert.Equal("dangerous", report.Verdict);
            Assert.Contains(report.Findings, f => (string)f["category"] == "process-exec");
        }

        [Fact]
        public void Clean_report_does_not_authorize_execution_or_certify_safety()
        {
            var json = LispSecurityScanner.ToJson(LispSecurityScanner.ScanText("(+ 1 2)"), "code");
            Assert.Equal("clean", (string)json["verdict"]);
            Assert.Equal(false, (bool?)json["execution_authorized"]);
            Assert.Equal(false, (bool?)json["safety_assured"]);
            Assert.Contains("not a sandbox", (string)json["limitations"]);
        }

        [Theory]
        [InlineData("(load \"helpers.lsp\")")]
        [InlineData("(eval (read expr))")]
        [InlineData("(vl-file-copy a b)")]
        [InlineData("(vl-registry-read key)")]
        public void Caution_tokens_verdict_caution(string code)
        {
            var rep = LispSecurityScanner.ScanText(code);
            Assert.Equal("caution", rep.Verdict);
            Assert.Equal(0, rep.High);
            Assert.True(rep.Medium + rep.Low > 0);
        }

        [Fact]
        public void Findings_carry_line_numbers()
        {
            var rep = LispSecurityScanner.ScanText("(princ 1)\n(startapp \"x\")\n");
            var finding = rep.Findings[0];
            Assert.Equal(2, (int)finding["line"]);
            Assert.Equal("high", (string)finding["severity"]);
            Assert.Equal("process-exec", (string)finding["category"]);
        }

        [Fact]
        public void Compiled_fas_is_opaque_dangerous()
        {
            var path = Path.Combine(Path.GetTempPath(), "scan-test.fas");
            File.WriteAllBytes(path, new byte[] { 1, 2, 3 });
            try
            {
                var rep = LispSecurityScanner.ScanFile(path, out var err);
                Assert.Null(err);
                Assert.True(rep.Opaque);
                Assert.Equal("dangerous", rep.Verdict);
            }
            finally { File.Delete(path); }
        }

        [Fact]
        public void Missing_file_fails_closed()
        {
            var rep = LispSecurityScanner.ScanFile(@"C:\no\such\file-xyz.lsp", out var err);
            Assert.Null(rep);
            Assert.Contains("cannot read file", err);
        }

        [Fact]
        public void Absorb_merges_worst_verdict()
        {
            var a = LispSecurityScanner.ScanText("(load \"x.lsp\")");       // caution
            var b = LispSecurityScanner.ScanText("(startapp \"x\")");      // dangerous
            LispSecurityScanner.AbsorbInto(a, b);
            Assert.Equal("dangerous", a.Verdict);
            Assert.True(a.Findings.Count >= 2);
        }

        [Fact]
        public void Word_boundary_avoids_read_line_false_positive()
        {
            var rep = LispSecurityScanner.ScanText("(setq l (read-line f))");
            Assert.Equal("clean", rep.Verdict);
        }

        [Theory]
        [InlineData(@"\\attacker.example\share\evil.lsp")]
        [InlineData("//attacker.example/share/evil.lsp")]
        [InlineData(@"\\?\UNC\attacker.example\share\evil.lsp")]
        [InlineData(@"\\.\C:\evil.lsp")]
        [InlineData(@"C:\temp\evil.lsp:stream")]
        [InlineData(@"C:\temp\secret.txt")]
        [InlineData("relative\\evil.lsp")]
        public async Task Inspect_lisp_rejects_unc_device_ads_and_non_lisp_file_paths(string path)
        {
            var rep = LispSecurityScanner.ScanFile(path, out var err);
            Assert.Null(rep);
            Assert.NotNull(err);

            var response = JObject.Parse(await QueryTools.InspectLisp(file: path));
            Assert.False((bool)response["ok"]);
            Assert.False(string.IsNullOrWhiteSpace((string)response["error"]));
        }

        [Fact]
        public void Inspect_lisp_rejects_directory_junction_paths()
        {
            if (!OperatingSystem.IsWindows()) return;
            var root = Path.Combine(Path.GetTempPath(), "dwg-lisp-junction-" + Guid.NewGuid().ToString("N"));
            var target = Path.Combine(root, "real");
            var link = Path.Combine(root, "link");
            Directory.CreateDirectory(target);
            File.WriteAllText(Path.Combine(target, "safe.lsp"), "(princ)");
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

                var rep = LispSecurityScanner.ScanFile(Path.Combine(link, "safe.lsp"), out var err);
                Assert.Null(rep);
                Assert.Contains("junction", err, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                try { if (Directory.Exists(link)) Directory.Delete(link); } catch { }
                try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
            }
        }
    }
}
