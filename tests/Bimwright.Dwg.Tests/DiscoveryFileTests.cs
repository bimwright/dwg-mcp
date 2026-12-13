using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Bimwright.Dwg.Server;
using Newtonsoft.Json;
using Xunit;

namespace Bimwright.Dwg.Tests
{
    public class DiscoveryFileTests
    {
        [Fact]
        public void Resolve_RefusesAmbiguousAutomaticSelection()
        {
            using var temp = new TempDiscoveryRoot();
            temp.WriteJson("2022", port: 2222, token: "old");
            temp.WriteJson("2027", port: 2727, token: "new");

            var error = Assert.Throws<InvalidOperationException>(() => AuthToken.Resolve(null, temp.Root));
            Assert.Contains("AMBIGUOUS_TARGET", error.Message);
        }

        [Fact]
        public void Resolve_HonorsPinnedTarget()
        {
            using var temp = new TempDiscoveryRoot();
            temp.WriteJson("2024", port: 2424, token: "pin");
            temp.WriteJson("2026", port: 2626, token: "newer");

            var info = AuthToken.Resolve("2024", temp.Root);

            Assert.Equal("2024", info.Target);
            Assert.Equal(2424, info.Port);
            Assert.Equal("pin", info.Token);
        }

        [Theory]
        [InlineData("R24")]
        [InlineData("acad24")]
        [InlineData("2028")]
        public void Resolve_RejectsInvalidTarget(string target)
        {
            using var temp = new TempDiscoveryRoot();

            var ex = Assert.Throws<ArgumentException>(() => AuthToken.Resolve(target, temp.Root));

            Assert.Contains("4-digit AutoCAD year", ex.Message);
        }

        [Fact]
        public void ListAvailable_DeletesStalePidFiles()
        {
            using var temp = new TempDiscoveryRoot();
            var stalePath = temp.WriteJson("2026", port: 2626, token: "stale", pid: int.MaxValue);
            temp.WriteJson("2025", port: 2525, token: "live");

            var available = AuthToken.ListAvailable(temp.Root).ToArray();

            Assert.Single(available);
            Assert.Equal("2025", available[0].Target);
            Assert.False(File.Exists(stalePath));
        }

        [Fact]
        public void Resolve_IgnoresUnsupportedTransportAndFallsBack()
        {
            using var temp = new TempDiscoveryRoot();
            var badPath = temp.WriteJson("2027", port: 2727, token: "bad", transport: "udp");
            temp.WriteJson("2026", port: 2626, token: "good");

            var info = AuthToken.Resolve(null, temp.Root);

            Assert.Equal("2026", info.Target);
            Assert.Equal(2626, info.Port);
            Assert.False(File.Exists(badPath));
        }

        [Fact]
        public void Resolve_ParsesNamedPipeDiscovery()
        {
            using var temp = new TempDiscoveryRoot();
            temp.WriteJson("2025", transport: "pipe", pipeName: @"\\.\pipe\bimwright-dwg-2025", token: "pipe-token");

            var info = AuthToken.Resolve("2025", temp.Root);

            Assert.Equal("2025", info.Target);
            Assert.Equal("pipe", info.Transport);
            Assert.Equal("bimwright-dwg-2025", info.PipeName);
            Assert.Equal("pipe-token", info.Token);
        }

        [Fact]
        public void Resolve_ParsesPipeDiscoveryWithLiteralNullPort()
        {
            // Regression test: the real plugin's PipeTransportServer writes
            // "port": null for AutoCAD 2025-2027 (named pipe transport). Before
            // the fix, deserializing that into a non-nullable int threw inside
            // TryReadJson's try/catch, so the file was treated as invalid and
            // deleted on every single resolve attempt, permanently breaking pipe
            // discovery.
            using var temp = new TempDiscoveryRoot();
            var path = Path.Combine(temp.Root, "dwg-mcp", "acad-2025.json");
            File.WriteAllText(path, @"{
  ""schema_version"": 2,
  ""acad_year"": 2025,
  ""transport"": ""pipe"",
  ""port"": null,
  ""pipe_name"": ""BimwrightDwg-2025-12345"",
  ""auth_token"": ""abc123"",
  ""pid"": " + Process.GetCurrentProcess().Id + @",
  ""process_name"": ""acad"",
  ""started_at_utc"": ""2026-01-01T00:00:00Z""
}");

            var info = AuthToken.Resolve("2025", temp.Root);

            Assert.Equal("2025", info.Target);
            Assert.Equal("pipe", info.Transport);
            Assert.Equal("BimwrightDwg-2025-12345", info.PipeName);
            Assert.Equal("abc123", info.Token);
            Assert.True(File.Exists(path), "the discovery file must survive a literal null port");
        }

        [Fact]
        public void Resolve_FallsBackToLegacyAcad24Discovery()
        {
            using var temp = new TempDiscoveryRoot();
            File.WriteAllText(
                Path.Combine(temp.Root, "portAcad24.txt"),
                "2424\nlegacy-token\n" + Process.GetCurrentProcess().Id + "\n");

            var info = AuthToken.Resolve("2024", temp.Root);

            Assert.Equal("2024", info.Target);
            Assert.Equal(2424, info.Port);
            Assert.Equal("legacy-token", info.Token);
        }

        [Fact]
        public void TryReadLegacy_PreservesElevatedPortAcad24OnWin32AccessDenied()
        {
            using var temp = new TempDiscoveryRoot();
            var legacyPath = Path.Combine(temp.Root, "portAcad24.txt");
            File.WriteAllText(legacyPath, "2424\nelevated-token\n" + Process.GetCurrentProcess().Id + "\n");

            var previous = AuthToken.ProcessStartLookupOverride.Value;
            try
            {
                // Simulates an unelevated gateway querying StartTime on an elevated AutoCAD 2024 process.
                AuthToken.ProcessStartLookupOverride.Value = _ => throw new System.ComponentModel.Win32Exception(5, "Access is denied.");

                AuthToken.CleanupLegacyDiscoveryFiles(temp.Root);
                Assert.True(File.Exists(legacyPath), "Elevated portAcad24.txt must not be deleted on Win32Exception.");

                var available = AuthToken.ListAvailable(temp.Root);
                Assert.Empty(available);
                Assert.True(File.Exists(legacyPath), "ListAvailable must preserve elevated portAcad24.txt on Win32Exception.");
            }
            finally
            {
                AuthToken.ProcessStartLookupOverride.Value = previous;
            }
        }

        [Fact]
        public async System.Threading.Tasks.Task Concurrent_16_Readers_And_Continuous_Writer_Drop_Zero_Targets()
        {
            using var temp = new TempDiscoveryRoot();
            var token = Bimwright.Dwg.Plugin.TransportAuth.GenerateToken();
            var publisher = new Bimwright.Dwg.Plugin.TransportDiscovery("2027", token, temp.Root);
            publisher.Publish("pipe", null, "dwg-stress-pipe");
            try
            {
                using var stopWriter = new System.Threading.CancellationTokenSource();
                // Use dedicated OS threads (LongRunning) so synchronous mutex/file loops never
                // starve the shared .NET ThreadPool on low-core CI runners.
                var writerTask = System.Threading.Tasks.Task.Factory.StartNew(() =>
                {
                    var i = 0;
                    while (!stopWriter.IsCancellationRequested)
                    {
                        publisher.Publish("pipe", null, "dwg-stress-pipe-" + (i++));
                    }
                }, System.Threading.CancellationToken.None, System.Threading.Tasks.TaskCreationOptions.LongRunning, System.Threading.Tasks.TaskScheduler.Default);

                try
                {
                    var readerTasks = Enumerable.Range(0, 16).Select(_ => System.Threading.Tasks.Task.Factory.StartNew(() =>
                    {
                        var dropped = 0;
                        for (var iter = 0; iter < 40; iter++)
                        {
                            var found = AuthToken.ListAvailable(temp.Root);
                            if (found.Count != 1 || found[0].Target != "2027")
                                dropped++;
                        }
                        return dropped;
                    }, System.Threading.CancellationToken.None, System.Threading.Tasks.TaskCreationOptions.LongRunning, System.Threading.Tasks.TaskScheduler.Default)).ToArray();

                    var results = await System.Threading.Tasks.Task.WhenAll(readerTasks);
                    Assert.Equal(0, results.Sum());
                }
                finally
                {
                    stopWriter.Cancel();
                    await writerTask;
                }
            }
            finally
            {
                publisher.Close();
            }
        }

        [Fact]
        public void Publish_RetriesSwapOnUnableToRemoveReplaced_AndWritesNewContent()
        {
            using var temp = new TempDiscoveryRoot();
            var token = Bimwright.Dwg.Plugin.TransportAuth.GenerateToken();
            var publisher = new Bimwright.Dwg.Plugin.TransportDiscovery("2027", token, temp.Root);
            publisher.Publish("pipe", null, "dwg-retry-pipe-1");
            var previous = Bimwright.Dwg.Plugin.TransportDiscovery.ReplaceFileOverride.Value;
            try
            {
                var dir = Path.Combine(temp.Root, "dwg-mcp");
                var pidPath = Path.Combine(dir, "acad-2027-" + Process.GetCurrentProcess().Id + ".json");
                var aliasPath = Path.Combine(dir, "acad-2027.json");

                var pidAttempts = 0;
                Bimwright.Dwg.Plugin.TransportDiscovery.ReplaceFileOverride.Value = (tmp, dst) =>
                {
                    if (string.Equals(dst, pidPath, StringComparison.OrdinalIgnoreCase) && ++pidAttempts < 3)
                        throw new IOException("Unable to remove the file to be replaced.", unchecked((int)0x80070497));
                    File.Replace(tmp, dst, null);
                };

                publisher.Publish("pipe", null, "dwg-retry-pipe-2");

                Assert.Equal(3, pidAttempts);
                Assert.Equal("dwg-retry-pipe-2", Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(pidPath)).Value<string>("pipe_name"));
                Assert.Equal("dwg-retry-pipe-2", Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(aliasPath)).Value<string>("pipe_name"));
                Assert.Empty(Directory.GetFiles(dir, "*.tmp-*"));
            }
            finally
            {
                Bimwright.Dwg.Plugin.TransportDiscovery.ReplaceFileOverride.Value = previous;
                publisher.Close();
            }
        }

        [Fact]
        public void Publish_ReChecksFileExistenceOnRetry_AndFallsBackToMoveWhenDeleted()
        {
            using var temp = new TempDiscoveryRoot();
            var token = Bimwright.Dwg.Plugin.TransportAuth.GenerateToken();
            var publisher = new Bimwright.Dwg.Plugin.TransportDiscovery("2027", token, temp.Root);
            publisher.Publish("pipe", null, "dwg-deleted-pipe-1");
            var previous = Bimwright.Dwg.Plugin.TransportDiscovery.ReplaceFileOverride.Value;
            try
            {
                var dir = Path.Combine(temp.Root, "dwg-mcp");
                var pidPath = Path.Combine(dir, "acad-2027-" + Process.GetCurrentProcess().Id + ".json");
                var aliasPath = Path.Combine(dir, "acad-2027.json");

                var pidReplaceCalls = 0;
                Bimwright.Dwg.Plugin.TransportDiscovery.ReplaceFileOverride.Value = (tmp, dst) =>
                {
                    if (string.Equals(dst, pidPath, StringComparison.OrdinalIgnoreCase))
                    {
                        pidReplaceCalls++;
                        File.Delete(pidPath);
                        throw new IOException("Unable to remove the file to be replaced.", unchecked((int)0x80070497));
                    }
                    File.Replace(tmp, dst, null);
                };

                publisher.Publish("pipe", null, "dwg-deleted-pipe-2");

                Assert.Equal(1, pidReplaceCalls);
                Assert.Equal("dwg-deleted-pipe-2", Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(pidPath)).Value<string>("pipe_name"));
                Assert.Equal("dwg-deleted-pipe-2", Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(aliasPath)).Value<string>("pipe_name"));
                Assert.Empty(Directory.GetFiles(dir, "*.tmp-*"));
            }
            finally
            {
                Bimwright.Dwg.Plugin.TransportDiscovery.ReplaceFileOverride.Value = previous;
                publisher.Close();
            }
        }

        [Fact]
        public void Publish_ThrowsOriginalUnableToRemoveReplacedAfterAllRetries()
        {
            using var temp = new TempDiscoveryRoot();
            var token = Bimwright.Dwg.Plugin.TransportAuth.GenerateToken();
            var publisher = new Bimwright.Dwg.Plugin.TransportDiscovery("2027", token, temp.Root);
            publisher.Publish("pipe", null, "dwg-stuck-497-1");
            var previous = Bimwright.Dwg.Plugin.TransportDiscovery.ReplaceFileOverride.Value;
            try
            {
                var dir = Path.Combine(temp.Root, "dwg-mcp");
                var pidPath = Path.Combine(dir, "acad-2027-" + Process.GetCurrentProcess().Id + ".json");
                var aliasPath = Path.Combine(dir, "acad-2027.json");

                var attempts = 0;
                Bimwright.Dwg.Plugin.TransportDiscovery.ReplaceFileOverride.Value = (tmp, dst) =>
                {
                    if (string.Equals(dst, pidPath, StringComparison.OrdinalIgnoreCase))
                    {
                        attempts++;
                        throw new IOException("Unable to remove the file to be replaced.", unchecked((int)0x80070497));
                    }
                    File.Replace(tmp, dst, null);
                };

                var caught = Assert.Throws<IOException>(() => publisher.Publish("pipe", null, "dwg-stuck-497-2"));

                Assert.Equal(unchecked((int)0x80070497), caught.HResult);
                Assert.Equal(5, attempts);
                Assert.Equal("dwg-stuck-497-1", Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(pidPath)).Value<string>("pipe_name"));
                Assert.Equal("dwg-stuck-497-1", Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(aliasPath)).Value<string>("pipe_name"));
                Assert.Empty(Directory.GetFiles(dir, "*.tmp-*"));
            }
            finally
            {
                Bimwright.Dwg.Plugin.TransportDiscovery.ReplaceFileOverride.Value = previous;
                publisher.Close();
            }
        }

        [Fact]
        public void Publish_ThrowsIOExceptionWhenDescriptorHandleRemainsOpen()
        {
            if (!OperatingSystem.IsWindows()) return;

            using var temp = new TempDiscoveryRoot();
            var token = Bimwright.Dwg.Plugin.TransportAuth.GenerateToken();
            var publisher = new Bimwright.Dwg.Plugin.TransportDiscovery("2027", token, temp.Root);
            publisher.Publish("pipe", null, "dwg-stuck-pipe-1");
            try
            {
                var dir = Path.Combine(temp.Root, "dwg-mcp");
                var pidPath = Path.Combine(dir, "acad-2027-" + Process.GetCurrentProcess().Id + ".json");
                var aliasPath = Path.Combine(dir, "acad-2027.json");

                using (new FileStream(pidPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    Assert.Throws<IOException>(() => publisher.Publish("pipe", null, "dwg-stuck-pipe-2"));
                }

                Assert.Equal("dwg-stuck-pipe-1", Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(pidPath)).Value<string>("pipe_name"));
                Assert.Equal("dwg-stuck-pipe-1", Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(aliasPath)).Value<string>("pipe_name"));
                Assert.Empty(Directory.GetFiles(dir, "*.tmp-*"));
            }
            finally
            {
                publisher.Close();
            }
        }

        private sealed class TempDiscoveryRoot : IDisposable
        {
            public string Root { get; } = Path.Combine(Path.GetTempPath(), "dwg-discovery-" + Guid.NewGuid().ToString("N"));

            public TempDiscoveryRoot()
            {
                Directory.CreateDirectory(Path.Combine(Root, "dwg-mcp"));
            }

            public string WriteJson(
                string target,
                int port = 0,
                string token = "token",
                int? pid = null,
                string transport = "tcp",
                string pipeName = null)
            {
                var info = new DiscoveryInfo
                {
                    SchemaVersion = 2,
                    Target = target,
                    Version = target,
                    Transport = transport,
                    Host = "127.0.0.1",
                    Port = port == 0 ? (int?)null : port,
                    PipeName = pipeName,
                    Token = token,
                    Pid = pid ?? Process.GetCurrentProcess().Id,
                    ProcessName = "acad.exe",
                    StartedAtUtc = DateTime.UtcNow
                };
                var path = Path.Combine(Root, "dwg-mcp", "acad-" + target + ".json");
                File.WriteAllText(path, JsonConvert.SerializeObject(info));
                return path;
            }

            public void Dispose()
            {
                try { Directory.Delete(Root, recursive: true); } catch { }
            }
        }
    }
}
