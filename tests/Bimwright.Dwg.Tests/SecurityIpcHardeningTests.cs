using System;
using System.IO;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Bimwright.Dwg.Plugin;
using Bimwright.Dwg.Server;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Bimwright.Dwg.Tests
{
    [Collection("Issue22 transport")]
    public class SecurityIpcHardeningTests
    {
        [Fact]
        public void TransportAuth_generates_32_byte_csprng_tokens_and_verifies_constant_time()
        {
            var token1 = TransportAuth.GenerateToken();
            var token2 = TransportAuth.GenerateToken();

            Assert.NotEqual(token1, token2);
            Assert.DoesNotContain("\n", token1, StringComparison.Ordinal);
            Assert.DoesNotContain("\r", token1, StringComparison.Ordinal);
            Assert.Equal(TransportAuth.TokenByteLength, Convert.FromBase64String(token1).Length);
            Assert.Equal(TransportAuth.TokenByteLength, Convert.FromBase64String(token2).Length);

            Assert.True(TransportAuth.Verify(token1, token1));
            Assert.False(TransportAuth.Verify(token1, token2));
            Assert.False(TransportAuth.Verify(token1, null));
            Assert.False(TransportAuth.Verify(token1, ""));
            Assert.False(TransportAuth.Verify(token1, token1.Substring(0, token1.Length - 1)));
            var flipped = (token1[0] == 'A' ? 'B' : 'A') + token1.Substring(1);
            Assert.False(TransportAuth.Verify(token1, flipped));
        }

        [Fact]
        public void Discovery_publish_restricts_file_acl_to_current_user_only()
        {
            if (Path.DirectorySeparatorChar != '\\')
                return;

            using var root = new TempDiscoveryRoot();
            var token = TransportAuth.GenerateToken();
            var publisher = new TransportDiscovery("2025", token);
            try
            {
                publisher.Publish("pipe", null, "dwg-acl-test-" + Guid.NewGuid().ToString("N"));
                Assert.True(TransportDiscovery.TryGetCanonicalCurrentUserFullControlAce(out var expectedAce, out var sidErr), "sidErr=" + sidErr);

                var dir = Path.Combine(Environment.GetEnvironmentVariable("LOCALAPPDATA"), "Bimwright", "dwg-mcp");
                var aliasPath = Path.Combine(dir, "acad-2025.json");
                var pidPath = Path.Combine(dir, "acad-2025-" + Environment.ProcessId + ".json");

                foreach (var file in new[] { aliasPath, pidPath })
                {
                    Assert.True(File.Exists(file));
                    Assert.True(TransportDiscovery.TryReadFileDaclSddl(file, out var sddl));
                    Assert.StartsWith("D:P", sddl, StringComparison.Ordinal);
                    Assert.Contains(expectedAce, sddl, StringComparison.OrdinalIgnoreCase);
                    // Exactly one ACE in the protected DACL: only the current Windows user SID.
                    var aceCount = sddl.Split('(').Length - 1;
                    Assert.Equal(1, aceCount);
                }

                // Republishing over an existing file must preserve the single-user protected DACL.
                publisher.Publish("pipe", null, "dwg-acl-test-2-" + Guid.NewGuid().ToString("N"));
                Assert.True(TransportDiscovery.TryReadFileDaclSddl(aliasPath, out var replacedSddl));
                Assert.StartsWith("D:P", replacedSddl, StringComparison.Ordinal);
                Assert.Contains(expectedAce, replacedSddl, StringComparison.OrdinalIgnoreCase);
                Assert.Equal(1, replacedSddl.Split('(').Length - 1);
            }
            finally
            {
                publisher.Close();
            }
        }

        [Fact]
        public void Discovery_publish_2024_tcp_restricts_legacy_portAcad24_acl_on_create_and_replace()
        {
            if (Path.DirectorySeparatorChar != '\\')
                return;

            using var root = new TempDiscoveryRoot();
            var token = TransportAuth.GenerateToken();
            var publisher = new TransportDiscovery("2024", token);
            try
            {
                publisher.Publish("tcp", 54321, null);
                Assert.True(TransportDiscovery.TryGetCanonicalCurrentUserFullControlAce(out var expectedAce, out var sidErr), "sidErr=" + sidErr);

                var bimwrightDir = Path.Combine(Environment.GetEnvironmentVariable("LOCALAPPDATA"), "Bimwright");
                var legacyPath = Path.Combine(bimwrightDir, "portAcad24.txt");
                var aliasPath = Path.Combine(bimwrightDir, "dwg-mcp", "acad-2024.json");
                var pidPath = Path.Combine(bimwrightDir, "dwg-mcp", "acad-2024-" + Environment.ProcessId + ".json");

                foreach (var file in new[] { legacyPath, aliasPath, pidPath })
                {
                    Assert.True(File.Exists(file), "Missing discovery file: " + file);
                    Assert.True(TransportDiscovery.TryReadFileDaclSddl(file, out var sddl));
                    Assert.StartsWith("D:P", sddl, StringComparison.Ordinal);
                    Assert.Contains(expectedAce, sddl, StringComparison.OrdinalIgnoreCase);
                    Assert.Equal(1, sddl.Split('(').Length - 1);
                }

                // Republishing over existing portAcad24.txt via File.Replace must keep single-user protected DACL.
                publisher.Publish("tcp", 54322, null);
                Assert.True(TransportDiscovery.TryReadFileDaclSddl(legacyPath, out var replacedSddl));
                Assert.StartsWith("D:P", replacedSddl, StringComparison.Ordinal);
                Assert.Contains(expectedAce, replacedSddl, StringComparison.OrdinalIgnoreCase);
                Assert.Equal(1, replacedSddl.Split('(').Length - 1);
            }
            finally
            {
                publisher.Close();
            }
        }

        [Fact]
        public void Ipc_mutex_names_use_local_session_namespace_and_enforce_mutual_exclusion()
        {
            var tempDir = Path.Combine(Path.GetTempPath(), "dwg-mutex-" + Guid.NewGuid().ToString("N"));
            var discoveryPath = Path.Combine(tempDir, "acad-2027.json");
            var logPath = Path.Combine(tempDir, "mcp-calls.jsonl");
            var discoveryMutex = TransportDiscovery.MutexName(discoveryPath);
            var logMutex = BoundedLogFile.MutexName(logPath);

            Assert.DoesNotContain(@"Global\", discoveryMutex, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(@"Global\", logMutex, StringComparison.OrdinalIgnoreCase);

            if (Path.DirectorySeparatorChar == '\\')
            {
                Assert.StartsWith(@"Local\Bimwright.Dwg.Discovery.", discoveryMutex, StringComparison.Ordinal);
                Assert.StartsWith(@"Local\Bimwright.Dwg.Log.", logMutex, StringComparison.Ordinal);
                Assert.Equal(discoveryMutex, TransportDiscovery.MutexName(discoveryPath.ToUpperInvariant()));
                Assert.Equal(logMutex, BoundedLogFile.MutexName(logPath.ToUpperInvariant()));
            }

            var ran = false;
            TransportDiscovery.RunLocked(discoveryPath, () => ran = true);
            Assert.True(ran);
            Assert.Equal(42, BoundedLogFile.WithLock(logPath, () => 42));

            using var held = new ManualResetEventSlim(false);
            using var release = new ManualResetEventSlim(false);
            var holder = new Thread(() =>
            {
                using var external = new Mutex(false, logMutex);
                var owned = external.WaitOne(2000);
                try
                {
                    if (owned)
                    {
                        held.Set();
                        release.Wait(5000);
                    }
                }
                finally
                {
                    if (owned) external.ReleaseMutex();
                }
            }) { IsBackground = true };
            holder.Start();
            try
            {
                Assert.True(held.Wait(2000));
                Assert.Throws<TimeoutException>(() => BoundedLogFile.WithLock(logPath, () => 1, timeoutMilliseconds: 50));
            }
            finally
            {
                release.Set();
                Assert.True(holder.Join(5000));
            }
        }

        [Fact]
        public async Task Pipe_security_verifies_local_client_server_pid_and_refuses_pid_mismatch()
        {
            Assert.True(PluginClient.ClientPipeOptions.HasFlag(PipeOptions.CurrentUserOnly));
            Assert.True(PluginClient.ClientPipeOptions.HasFlag(PipeOptions.Asynchronous));

            var pipeName = "dwgmcp-pidcheck-" + Guid.NewGuid().ToString("N");
            using var serverPipe = PipeTransportServer.CreatePipe(pipeName);
            using var clientPipe = PluginClient.CreatePipeClient(pipeName);

            var acceptTask = serverPipe.WaitForConnectionAsync();
            await clientPipe.ConnectAsync(3000);
            await acceptTask.WaitAsync(TimeSpan.FromSeconds(3));

            Assert.True(PipeTransportServer.IsLocalPipeClient(serverPipe.SafePipeHandle));
            Assert.True(PluginClient.VerifyPipeServerPid(clientPipe, Environment.ProcessId, out var actualPid));
            Assert.Equal((uint)Environment.ProcessId, actualPid);
            Assert.False(PluginClient.VerifyPipeServerPid(clientPipe, Environment.ProcessId + 1, out _));

            var accessDenied = PluginClient.FormatPipeAccessDeniedError(pipeName);
            Assert.StartsWith("TARGET_UNAVAILABLE:", accessDenied, StringComparison.Ordinal);
            Assert.Contains("UAC", accessDenied, StringComparison.Ordinal);
            Assert.Contains("elevation", accessDenied, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task SendPipeAsync_RefusesMismatchedServerPidBeforeWriting()
        {
            var pipeName = "dwgmcp-pidmismatch-" + Guid.NewGuid().ToString("N");
            var wrote = false;
            using var serverPipe = PipeTransportServer.CreatePipe(pipeName);
            var acceptTask = serverPipe.WaitForConnectionAsync();

            var discovery = new DiscoveryInfo
            {
                Transport = "pipe",
                PipeName = pipeName,
                Pid = Environment.ProcessId + 1,
                Token = "tok"
            };
            var response = await PluginClient.SendPipeAsync(
                discovery,
                "req-1",
                "{}",
                TimeSpan.FromSeconds(3),
                "get_drawing_info",
                async action => { wrote = true; await action(); },
                verifyServerPid: true);

            await acceptTask.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(wrote);
            Assert.False(response.Ok);
            Assert.StartsWith("TARGET_UNAVAILABLE:", response.Error, StringComparison.Ordinal);
            Assert.Contains("PID", response.Error, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Transport_drops_connection_immediately_on_non_json_and_unauthorized_frames(bool usePipe)
        {
            using var root = new TempDiscoveryRoot();
            var pipeName = "dwg-sec-" + Guid.NewGuid().ToString("N");
            ITransportServer server = usePipe ? new PipeTransportServer("2027", pipeName) : new TcpTransportServer("2024");
            try
            {
                server.Start();

                // 1. Non-JSON frame drops immediately with EOF (no reply).
                using (var s1 = await ConnectAsync(server))
                using (var reader = new StreamReader(s1, Encoding.UTF8, true, 1024, true))
                {
                    var nonJson = Encoding.UTF8.GetBytes("POST / HTTP/1.1\n");
                    await s1.WriteAsync(nonJson, 0, nonJson.Length);
                    await s1.FlushAsync();
                    var line = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(3));
                    Assert.Null(line);
                }

                // 2. Wrong auth token returns unauthorized and then closes connection immediately.
                using (var s2 = await ConnectAsync(server))
                using (var reader = new StreamReader(s2, Encoding.UTF8, true, 1024, true))
                {
                    var badAuth = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new { id = "bad", auth = "wrong-token", cmd = "ping" }) + "\n");
                    await s2.WriteAsync(badAuth, 0, badAuth.Length);
                    await s2.FlushAsync();
                    var first = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(3));
                    Assert.NotNull(first);
                    var reply = JObject.Parse(first);
                    Assert.False(reply.Value<bool>("ok"));
                    Assert.Equal("unauthorized", reply.Value<string>("error"));

                    var eof = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(3));
                    Assert.Null(eof);
                }
            }
            finally
            {
                server.Stop();
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Transport_disconnect_watcher_cancels_queued_dispatch_token_when_peer_drops(bool usePipe)
        {
            using var root = new TempDiscoveryRoot();
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var canceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            CommandDispatcher.OverrideWithCancellation = (_, ct) =>
            {
                entered.TrySetResult(true);
                try
                {
                    ct.WaitHandle.WaitOne(5000);
                    if (ct.IsCancellationRequested)
                    {
                        canceled.TrySetResult(true);
                        throw new OperationCanceledException(ct);
                    }
                    return "{}";
                }
                finally
                {
                    if (ct.IsCancellationRequested) canceled.TrySetResult(true);
                }
            };

            var pipeName = "dwg-disc-" + Guid.NewGuid().ToString("N");
            ITransportServer server = usePipe ? new PipeTransportServer("2027", pipeName) : new TcpTransportServer("2024");
            try
            {
                server.Start();
                var stream = await ConnectAsync(server);
                try
                {
                    var bytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new { id = "1", auth = server.AuthToken, cmd = "wait" }) + "\n");
                    await stream.WriteAsync(bytes, 0, bytes.Length);
                    await stream.FlushAsync();
                    await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
                }
                finally
                {
                    stream.Dispose(); // Peer disconnects while dispatch is queued/waiting.
                }

                Assert.True(await canceled.Task.WaitAsync(TimeSpan.FromSeconds(3)));
            }
            finally
            {
                CommandDispatcher.OverrideWithCancellation = null;
                server.Stop();
            }
        }

        [Fact]
        public async Task DwgApiExecutor_cancels_queued_work_without_running_it_but_completes_started_work()
        {
            var gate = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var firstStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var queuedRan = false;

            using var firstCts = new CancellationTokenSource();
            using var queuedCts = new CancellationTokenSource();

            var first = DwgApiExecutor.InvokeAsync(async () =>
            {
                firstStarted.TrySetResult(true);
                return await gate.Task;
            }, firstCts.Token);

            await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

            var queued = DwgApiExecutor.InvokeAsync(() =>
            {
                queuedRan = true;
                return 99;
            }, queuedCts.Token);

            // Cancel both: queued must cancel immediately and never run; first is already started and must finish.
            queuedCts.Cancel();
            firstCts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued.WaitAsync(TimeSpan.FromSeconds(3)));
            gate.TrySetResult(42);
            Assert.Equal(42, await first.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.False(queuedRan);
        }

        [Fact]
        public async Task Pipe_server_keeps_accepting_after_dropping_client_that_keeps_handle_open()
        {
            using var root = new TempDiscoveryRoot();
            var pipeName = "dwg-reuse-" + Guid.NewGuid().ToString("N");
            var server = new PipeTransportServer("2027", pipeName);
            try
            {
                server.Start();

                // Client 1 sends non-JSON and keeps its handle open while client 2 connects.
                using var heldBadClient = await ConnectAsync(server);
                var badBytes = Encoding.UTF8.GetBytes("POST / HTTP/1.1\n");
                await heldBadClient.WriteAsync(badBytes, 0, badBytes.Length);
                await heldBadClient.FlushAsync();
                using (var badReader = new StreamReader(heldBadClient, Encoding.UTF8, true, 1024, leaveOpen: true))
                {
                    Assert.Null(await badReader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(3)));
                }

                // Server must stay alive and immediately serve client 2 while client 1 still holds its handle.
                Assert.True(server.IsRunning);
                using var goodClient = await ConnectAsync(server);
                using var goodReader = new StreamReader(goodClient, Encoding.UTF8, true, 1024, leaveOpen: true);
                var goodBytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new { id = "ok-2", auth = server.AuthToken, cmd = "ping" }) + "\n");
                await goodClient.WriteAsync(goodBytes, 0, goodBytes.Length);
                await goodClient.FlushAsync();
                var line = await goodReader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(3));
                Assert.NotNull(line);
                var reply = JObject.Parse(line);
                Assert.True(reply.Value<bool>("ok"));
                Assert.Equal("pong", reply.Value<string>("result"));
            }
            finally
            {
                server.Stop();
            }
        }

        [Fact]
        public async Task Pipe_server_keeps_serving_after_preauth_idle_timeout_while_stalled_client_holds_handle()
        {
            using var root = new TempDiscoveryRoot();
            var pipeName = "dwg-preauth-timeout-" + Guid.NewGuid().ToString("N");
            var server = new PipeTransportServer("2027", pipeName, TimeSpan.FromMilliseconds(150));
            try
            {
                server.Start();

                // Client 1 connects, sends nothing (triggers pre-auth idle timeout), and keeps its handle open.
                using var stalledClient = await ConnectAsync(server);
                await Task.Delay(350);

                // Server must have cancelled overlapped I/O without disposing the FirstPipeInstance handle,
                // disconnected client 1, and remained ready for client 2.
                Assert.True(server.IsRunning);
                using var goodClient = await ConnectAsync(server);
                using var goodReader = new StreamReader(goodClient, Encoding.UTF8, true, 1024, leaveOpen: true);
                var goodBytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new { id = "ok-after-timeout", auth = server.AuthToken, cmd = "ping" }) + "\n");
                await goodClient.WriteAsync(goodBytes, 0, goodBytes.Length);
                await goodClient.FlushAsync();
                var line = await goodReader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(3));
                Assert.NotNull(line);
                var reply = JObject.Parse(line);
                Assert.True(reply.Value<bool>("ok"));
                Assert.Equal("pong", reply.Value<string>("result"));
            }
            finally
            {
                server.Stop();
            }
        }

        [Fact]
        public async Task Pipe_server_unauthorized_bounded_drain_does_not_hang_on_silent_client()
        {
            using var root = new TempDiscoveryRoot();
            var pipeName = "dwg-unauth-drain-" + Guid.NewGuid().ToString("N");
            var server = new PipeTransportServer("2027", pipeName);
            try
            {
                server.Start();

                // Client 1 sends a wrong token and deliberately never reads the unauthorized reply.
                using var silentClient = await ConnectAsync(server);
                var badBytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new { id = "bad-silent", auth = "wrong-token", cmd = "ping" }) + "\n");
                await silentClient.WriteAsync(badBytes, 0, badBytes.Length);
                await silentClient.FlushAsync();

                // Bounded drain (~150 ms) must abort and allow client 2 to connect promptly.
                using var goodClient = await ConnectAsync(server);
                using var goodReader = new StreamReader(goodClient, Encoding.UTF8, true, 1024, leaveOpen: true);
                var goodBytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new { id = "ok-after-drain", auth = server.AuthToken, cmd = "ping" }) + "\n");
                await goodClient.WriteAsync(goodBytes, 0, goodBytes.Length);
                await goodClient.FlushAsync();
                var line = await goodReader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(3));
                Assert.NotNull(line);
                var reply = JObject.Parse(line);
                Assert.True(reply.Value<bool>("ok"));
                Assert.Equal("pong", reply.Value<string>("result"));
            }
            finally
            {
                server.Stop();
            }
        }

        [Fact]
        public async Task DwgApiExecutor_disposed_cancellation_token_does_not_deadlock_queue()
        {
            var cts = new CancellationTokenSource();
            var token = cts.Token;
            cts.Dispose();

            // Calling with a token from a disposed CTS must never deadlock _tail or leak _pendingRequests.
            try
            {
                await DwgApiExecutor.InvokeAsync(() => 1, token).WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (ObjectDisposedException)
            {
                // Expected on .NET Framework 4.8 where CancellationToken.Register throws on disposed CTS.
            }

            var next = await DwgApiExecutor.InvokeAsync(() => 42).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(42, next);
        }

        [Fact]
        public async Task DwgApiExecutor_synchronous_blocking_work_does_not_block_queued_cancellation()
        {
            using var entered = new ManualResetEventSlim(false);
            using var release = new ManualResetEventSlim(false);
            var queuedRan = false;

            var first = Task.Run(() => DwgApiExecutor.Invoke(() =>
            {
                entered.Set();
                release.Wait(5000);
                return 7;
            }));
            Assert.True(entered.Wait(3000));

            using var cts = new CancellationTokenSource();
            var queued = DwgApiExecutor.InvokeAsync(() =>
            {
                queuedRan = true;
                return 99;
            }, cts.Token);

            // Cancel while first is still synchronously blocked; queued must cancel promptly without waiting for release.
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.False(first.IsCompleted);

            release.Set();
            Assert.Equal(7, await first.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.False(queuedRan);
        }

#pragma warning disable xUnit1031
        [Fact]
        public void MainThreadExecutor_cancels_queued_work_before_idle_without_running_it()
        {
            var executor = new MainThreadExecutor(waitMilliseconds: 5000);
            var ran = false;
            using var cts = new CancellationTokenSource();

            var task = Task.Run(() => executor.Invoke(() => { ran = true; return 1; }, cts.Token));
            Thread.Sleep(50);
            cts.Cancel();

            Assert.ThrowsAny<OperationCanceledException>(() => task.GetAwaiter().GetResult());
            executor.RunPending();
            Assert.False(ran);
        }
#pragma warning restore xUnit1031

        [Theory]
        [InlineData(false, "{\"auth\":[]}")]
        [InlineData(true, "{\"auth\":[]}")]
        [InlineData(false, "{\"id\":{}}")]
        [InlineData(true, "{\"id\":{}}")]
        [InlineData(false, "{\"id\":[],\"auth\":123}")]
        [InlineData(true, "{\"id\":[],\"auth\":123}")]
        public async Task Transport_rejects_non_string_auth_and_id_without_toast_or_auth_promotion(bool usePipe, string payload)
        {
            using var root = new TempDiscoveryRoot();
            var notifyCalls = 0;
            CommandDispatcher.TestNotifyCompleted = (_, _, _, _, _, _, _) => Interlocked.Increment(ref notifyCalls);
            var pipeName = "dwg-nonstring-auth-" + Guid.NewGuid().ToString("N");
            ITransportServer server = usePipe ? new PipeTransportServer("2027", pipeName) : new TcpTransportServer("2024");
            try
            {
                server.Start();

                using (var stream = await ConnectAsync(server))
                using (var reader = new StreamReader(stream, Encoding.UTF8, true, 1024, leaveOpen: true))
                {
                    var bytes = Encoding.UTF8.GetBytes(payload + "\n");
                    await stream.WriteAsync(bytes, 0, bytes.Length);
                    await stream.FlushAsync();

                    var first = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(3));
                    Assert.NotNull(first);
                    var reply = JObject.Parse(first);
                    Assert.False(reply.Value<bool>("ok"));
                    Assert.Equal("unauthorized", reply.Value<string>("error"));
                    Assert.Equal("", reply.Value<string>("id"));

                    // Connection must drop immediately (never promoted to authenticated=true).
                    var eof = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(3));
                    Assert.Null(eof);
                }

                Assert.Equal(0, Volatile.Read(ref notifyCalls));

                // Listener stays healthy for a subsequent valid authenticated connection.
                using var good = await ConnectAsync(server);
                using var goodReader = new StreamReader(good, Encoding.UTF8, true, 1024, leaveOpen: true);
                var goodBytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new { id = "ok", auth = server.AuthToken, cmd = "ping" }) + "\n");
                await good.WriteAsync(goodBytes, 0, goodBytes.Length);
                await good.FlushAsync();
                var goodLine = await goodReader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(3));
                Assert.True(JObject.Parse(goodLine).Value<bool>("ok"));
            }
            finally
            {
                CommandDispatcher.TestNotifyCompleted = null;
                server.Stop();
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Transport_rejects_non_object_runtime_and_latches_monotonic_policy_across_frames(bool usePipe)
        {
            using var root = new TempDiscoveryRoot();
            var writeExecutions = 0;
            var sendCodeExecutions = 0;
            var applyBakeExecutions = 0;
            var readExecutions = 0;
            CommandDispatcher.TestCheckInstance = (_, _) => { };
            CommandDispatcher.TestExtraCommands = new System.Collections.Generic.Dictionary<string, IAcadCommand>(StringComparer.Ordinal)
            {
                ["create_line"] = new DelegateTestCommand("create_line", () => { Interlocked.Increment(ref writeExecutions); return CommandResult.Success("created"); }),
                ["send_code"] = new DelegateTestCommand("send_code", () => { Interlocked.Increment(ref sendCodeExecutions); return CommandResult.Success("ran"); }),
                ["apply_bake"] = new DelegateTestCommand("apply_bake", () => { Interlocked.Increment(ref applyBakeExecutions); return CommandResult.Success("baked"); }),
                ["list_layers"] = new DelegateTestCommand("list_layers", () => { Interlocked.Increment(ref readExecutions); return CommandResult.Success("layers"); })
            };
            CommandDispatcher.SetSendCodeEnabled(true);

            var pipeName = "dwg-runtime-latch-" + Guid.NewGuid().ToString("N");
            ITransportServer server = usePipe ? new PipeTransportServer("2027", pipeName) : new TcpTransportServer("2024");
            try
            {
                server.Start();

                // 1. Non-object runtime ("runtime": true) must be rejected instead of silently treated as null.
                using (var s1 = await ConnectAsync(server))
                using (var reader = new StreamReader(s1, Encoding.UTF8, true, 1024, leaveOpen: true))
                {
                    var badRuntime = Encoding.UTF8.GetBytes(
                        "{\"id\":\"r-bad\",\"auth\":" + JsonConvert.SerializeObject(server.AuthToken) + ",\"cmd\":\"create_line\",\"runtime\":true}\n");
                    await s1.WriteAsync(badRuntime, 0, badRuntime.Length);
                    await s1.FlushAsync();

                    var reply = JObject.Parse(await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(3)));
                    Assert.False(reply.Value<bool>("ok"));
                    Assert.Contains("INVALID_RUNTIME_POLICY", reply.Value<string>("error"));
                    Assert.Equal(0, writeExecutions);
                }

                // 2. Monotonic read_only latching across frames on the SAME connection.
                using (var s2 = await ConnectAsync(server))
                using (var reader = new StreamReader(s2, Encoding.UTF8, true, 1024, leaveOpen: true))
                {
                    var f1 = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new
                    {
                        id = "f1", auth = server.AuthToken, cmd = "list_layers",
                        runtime = new { read_only = true }
                    }) + "\n");
                    await s2.WriteAsync(f1, 0, f1.Length);
                    await s2.FlushAsync();
                    var r1 = JObject.Parse(await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(3)));
                    Assert.True(r1.Value<bool>("ok"), r1.ToString());
                    Assert.Equal(1, readExecutions);

                    // Frame 2 attempts to relax read_only back to false.
                    var f2 = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new
                    {
                        id = "f2", auth = server.AuthToken, cmd = "create_line",
                        runtime = new { read_only = false }
                    }) + "\n");
                    await s2.WriteAsync(f2, 0, f2.Length);
                    await s2.FlushAsync();
                    var r2 = JObject.Parse(await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(3)));
                    Assert.False(r2.Value<bool>("ok"));
                    Assert.Contains("read-only", r2.Value<string>("error"), StringComparison.OrdinalIgnoreCase);

                    // Frame 3 attempts to relax by omitting runtime entirely.
                    var f3 = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new
                    {
                        id = "f3", auth = server.AuthToken, cmd = "create_line"
                    }) + "\n");
                    await s2.WriteAsync(f3, 0, f3.Length);
                    await s2.FlushAsync();
                    var r3 = JObject.Parse(await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(3)));
                    Assert.False(r3.Value<bool>("ok"));
                    Assert.Contains("read-only", r3.Value<string>("error"), StringComparison.OrdinalIgnoreCase);
                    Assert.Equal(0, writeExecutions);
                }

                // 3. Monotonic latching for enable_send_code, enable_toolbaker, and toolsets.
                using (var s3 = await ConnectAsync(server))
                using (var reader = new StreamReader(s3, Encoding.UTF8, true, 1024, leaveOpen: true))
                {
                    var f1 = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new
                    {
                        id = "p1", auth = server.AuthToken, cmd = "list_layers",
                        runtime = new { enable_send_code = false, enable_toolbaker = false, toolsets = new[] { "query" } }
                    }) + "\n");
                    await s3.WriteAsync(f1, 0, f1.Length);
                    await s3.FlushAsync();
                    Assert.True(JObject.Parse(await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(3))).Value<bool>("ok"));

                    var f2 = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new
                    {
                        id = "p2", auth = server.AuthToken, cmd = "send_code",
                        runtime = new { enable_send_code = true, toolsets = new[] { "all" } }
                    }) + "\n");
                    await s3.WriteAsync(f2, 0, f2.Length);
                    await s3.FlushAsync();
                    var r2 = JObject.Parse(await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(3)));
                    Assert.False(r2.Value<bool>("ok"));
                    Assert.Contains("disabled", r2.Value<string>("error"), StringComparison.OrdinalIgnoreCase);

                    var f3 = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new
                    {
                        id = "p3", auth = server.AuthToken, cmd = "apply_bake",
                        runtime = new { enable_toolbaker = true, toolsets = new[] { "toolbaker" } }
                    }) + "\n");
                    await s3.WriteAsync(f3, 0, f3.Length);
                    await s3.FlushAsync();
                    var r3 = JObject.Parse(await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(3)));
                    Assert.False(r3.Value<bool>("ok"));
                    Assert.Contains("TOOLBAKER_DISABLED", r3.Value<string>("error"));

                    var f4 = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new
                    {
                        id = "p4", auth = server.AuthToken, cmd = "create_line",
                        runtime = new { toolsets = new[] { "query", "modify" } }
                    }) + "\n");
                    await s3.WriteAsync(f4, 0, f4.Length);
                    await s3.FlushAsync();
                    var r4 = JObject.Parse(await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(3)));
                    Assert.False(r4.Value<bool>("ok"));
                    Assert.Contains("TOOL_DISABLED", r4.Value<string>("error"));
                    Assert.Equal(0, writeExecutions);
                    Assert.Equal(0, sendCodeExecutions);
                    Assert.Equal(0, applyBakeExecutions);
                }
            }
            finally
            {
                CommandDispatcher.TestExtraCommands = null;
                CommandDispatcher.TestCheckInstance = null;
                server.Stop();
            }
        }

        [Fact]
        public void CommandDispatcher_rethrows_OperationCanceledException_when_canceled_without_notifying()
        {
            var notifyCalls = 0;
            var commands = new System.Collections.Generic.Dictionary<string, IAcadCommand>(StringComparer.Ordinal)
            {
                ["list_layers"] = new DelegateTestCommand("list_layers", () => CommandResult.Success("ok"))
            };
            using var cts = new CancellationTokenSource();
            var dispatcher = CommandDispatcher.CreateForTest(
                "secret-token",
                commands,
                notifyCompleted: (_, _, _, _, _, _, _) => Interlocked.Increment(ref notifyCalls),
                invokeDocument: (_, _, _, _, _, ct) =>
                {
                    cts.Cancel();
                    throw new OperationCanceledException(ct);
                });

            var frame = JsonConvert.SerializeObject(new { id = "c1", auth = "secret-token", cmd = "list_layers" });
            Assert.Throws<OperationCanceledException>(() => dispatcher.Dispatch(frame, cts.Token));
            Assert.Equal(0, notifyCalls);

            // Already-canceled token before Dispatch enters try block also throws OperationCanceledException.
            Assert.Throws<OperationCanceledException>(() => dispatcher.Dispatch(frame, cts.Token));
            Assert.Equal(0, notifyCalls);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Transport_canceled_real_dispatch_rethrows_and_exits_without_socket_write(bool usePipe)
        {
            using var root = new TempDiscoveryRoot();
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var canceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var notifyCalls = 0;

            CommandDispatcher.TestNotifyCompleted = (_, _, _, _, _, _, _) => Interlocked.Increment(ref notifyCalls);
            CommandDispatcher.TestBeforeInvoke = ct =>
            {
                entered.TrySetResult(true);
                ct.WaitHandle.WaitOne(5000);
                if (ct.IsCancellationRequested)
                {
                    canceled.TrySetResult(true);
                    throw new OperationCanceledException(ct);
                }
            };

            var pipeName = "dwg-real-cancel-" + Guid.NewGuid().ToString("N");
            ITransportServer server = usePipe ? new PipeTransportServer("2027", pipeName) : new TcpTransportServer("2024");
            try
            {
                server.Start();
                var stream = await ConnectAsync(server);
                try
                {
                    var bytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new { id = "1", auth = server.AuthToken, cmd = "ping" }) + "\n");
                    await stream.WriteAsync(bytes, 0, bytes.Length);
                    await stream.FlushAsync();
                    await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
                }
                finally
                {
                    stream.Dispose();
                }

                Assert.True(await canceled.Task.WaitAsync(TimeSpan.FromSeconds(3)));
                if (server is TcpTransportServer tcp)
                {
                    Assert.True(SpinWait.SpinUntil(() => tcp.ActiveWorkers == 0, 3000));
                }
                else
                {
                    CommandDispatcher.TestBeforeInvoke = null;
                    using var good = await ConnectAsync(server);
                    using var reader = new StreamReader(good, Encoding.UTF8, true, 1024, leaveOpen: true);
                    var bytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new { id = "2", auth = server.AuthToken, cmd = "ping" }) + "\n");
                    await good.WriteAsync(bytes, 0, bytes.Length);
                    await good.FlushAsync();
                    Assert.True(JObject.Parse(await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(3))).Value<bool>("ok"));
                }

                Assert.Equal(usePipe ? 1 : 0, Volatile.Read(ref notifyCalls));
            }
            finally
            {
                CommandDispatcher.TestBeforeInvoke = null;
                CommandDispatcher.TestNotifyCompleted = null;
                server.Stop();
            }
        }

        [Fact]
        public void CommandDispatcher_rejects_whitespace_padded_activate_document_and_create_line()
        {
            var sessionInvoked = 0;
            string sessionGuardedCmd = null;
            var docInvoked = 0;
            string docCmd = null;

            var commands = new System.Collections.Generic.Dictionary<string, IAcadCommand>(StringComparer.Ordinal)
            {
                ["activate_document"] = new DelegateSessionTestCommand("activate_document", () => CommandResult.Success("activated")),
                ["create_line"] = new DelegateTestCommand("create_line", () => CommandResult.Success("created"))
            };

            var dispatcher = CommandDispatcher.CreateForTest(
                "tok",
                commands,
                invokeSession: (cmd, p, accepting, observe, expected, guarded, ct) =>
                {
                    sessionInvoked++;
                    sessionGuardedCmd = guarded;
                    return cmd.ExecuteSession(p);
                },
                invokeDocument: (action, accepting, expected, command, observe, ct) =>
                {
                    docInvoked++;
                    docCmd = command;
                    return action(new Autodesk.AutoCAD.ApplicationServices.Document());
                });

            var wsActivate = JObject.Parse(dispatcher.Dispatch(JsonConvert.SerializeObject(new
            {
                id = "w1", auth = "tok", cmd = " activate_document ", @params = new { document_id = "d1" }
            })));
            Assert.False(wsActivate.Value<bool>("ok"));
            Assert.Contains("unknown command", wsActivate.Value<string>("error"), StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, sessionInvoked);

            var wsCreate = JObject.Parse(dispatcher.Dispatch(JsonConvert.SerializeObject(new
            {
                id = "w2", auth = "tok", cmd = " create_line ", change_capture_version = 1, @params = new { }
            })));
            Assert.False(wsCreate.Value<bool>("ok"));
            Assert.Contains("unknown command", wsCreate.Value<string>("error"), StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, docInvoked);

            var wsLisp = JObject.Parse(dispatcher.Dispatch(JsonConvert.SerializeObject(new
            {
                id = "w3", auth = "tok", cmd = " run_lisp ", @params = new { }
            })));
            Assert.False(wsLisp.Value<bool>("ok"));
            Assert.Contains("LISP execution is blocked", wsLisp.Value<string>("error"));

            // Exact unpadded commands execute with full guard & command name propagation.
            var okActivate = JObject.Parse(dispatcher.Dispatch(JsonConvert.SerializeObject(new
            {
                id = "ok1", auth = "tok", cmd = "activate_document", @params = new { document_id = "d1" }
            })));
            Assert.True(okActivate.Value<bool>("ok"), okActivate.ToString());
            Assert.Equal(1, sessionInvoked);
            Assert.Equal("activate_document", sessionGuardedCmd);

            var okCreate = JObject.Parse(dispatcher.Dispatch(JsonConvert.SerializeObject(new
            {
                id = "ok2", auth = "tok", cmd = "create_line", @params = new { }
            })));
            Assert.True(okCreate.Value<bool>("ok"), okCreate.ToString());
            Assert.Equal(1, docInvoked);
            Assert.Equal("create_line", docCmd);
        }

        private sealed class DelegateTestCommand : IAcadCommand
        {
            private readonly Func<CommandResult> _execute;
            public DelegateTestCommand(string name, Func<CommandResult> execute) { Name = name; _execute = execute; }
            public string Name { get; }
            public string Description => Name;
            public CommandSchema Schema => null;
            public CommandResult Execute(Autodesk.AutoCAD.ApplicationServices.Document doc, JToken parameters) => _execute();
        }

        private sealed class DelegateSessionTestCommand : IAcadSessionCommand
        {
            private readonly Func<CommandResult> _execute;
            public DelegateSessionTestCommand(string name, Func<CommandResult> execute) { Name = name; _execute = execute; }
            public string Name { get; }
            public string Description => Name;
            public CommandSchema Schema => null;
            public CommandResult Execute(Autodesk.AutoCAD.ApplicationServices.Document doc, JToken parameters) => _execute();
            public CommandResult ExecuteSession(JToken parameters) => _execute();
        }

        private static async Task<Stream> ConnectAsync(ITransportServer server)
        {
            if (server.Kind == TransportKind.Pipe)
            {
                var pipe = PluginClient.CreatePipeClient(server.PipeName);
                await pipe.ConnectAsync(3000);
                return pipe;
            }
            var client = new TcpClient();
            await client.ConnectAsync("127.0.0.1", server.Port.Value);
            return client.GetStream();
        }

        private sealed class TempDiscoveryRoot : IDisposable
        {
            private readonly string _previous = Environment.GetEnvironmentVariable("LOCALAPPDATA");
            private readonly string _previousDiagnostics = DiagnosticLog.LocalAppDataOverride;
            private readonly string _path = Path.Combine(Path.GetTempPath(), "dwg-ipc-sec-" + Guid.NewGuid().ToString("N"));

            internal TempDiscoveryRoot()
            {
                Directory.CreateDirectory(_path);
                Environment.SetEnvironmentVariable("LOCALAPPDATA", _path);
                DiagnosticLog.LocalAppDataOverride = _path;
            }

            public void Dispose()
            {
                DiagnosticLog.Flush();
                DiagnosticLog.LocalAppDataOverride = _previousDiagnostics;
                Environment.SetEnvironmentVariable("LOCALAPPDATA", _previous);
                try { Directory.Delete(_path, true); } catch { }
            }
        }
    }
}
