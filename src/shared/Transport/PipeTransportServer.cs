using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using Newtonsoft.Json.Linq;

namespace Bimwright.Dwg.Plugin
{
    public class PipeTransportServer : ITransportServer
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CancelIoEx(SafeHandle handle, IntPtr overlapped);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        private static extern bool GetNamedPipeClientComputerNameW(SafePipeHandle pipe, StringBuilder clientComputerName, uint clientComputerNameLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool PeekNamedPipe(SafePipeHandle hNamedPipe, IntPtr lpBuffer, uint nBufferSize, IntPtr lpBytesRead, out uint lpTotalBytesAvail, IntPtr lpBytesLeftThisMessage);

        private const int ErrorPipeLocal = 229;
        internal static readonly TimeSpan PreAuthIdleLimit = TimeSpan.FromSeconds(15);
        internal static readonly TimeSpan UnauthorizedWriteLimit = TimeSpan.FromMilliseconds(250);

        private readonly string _target, _pipeName;
        private readonly TimeSpan _preAuthIdleLimit;
        private readonly object _gate = new object();
        private readonly CancellationTokenSource _stopCts = new CancellationTokenSource();
        private int _stopCtsDisposed;
        private volatile bool _running;
        private bool _started, _stopped;
        private Thread _acceptThread;
        private CommandDispatcher _dispatcher;
        private NamedPipeServerStream _activeServer;
        private TransportDiscovery _discovery;

        public PipeTransportServer(string target, string pipeName = null)
            : this(target, pipeName, null)
        {
        }

        internal PipeTransportServer(string target, string pipeName, TimeSpan? preAuthIdleLimit)
        {
            _target = string.IsNullOrWhiteSpace(target) ? "2025" : target;
            _pipeName = string.IsNullOrWhiteSpace(pipeName)
                ? "BimwrightDwg-" + _target + "-" + Process.GetCurrentProcess().Id : pipeName;
            _preAuthIdleLimit = preAuthIdleLimit ?? PreAuthIdleLimit;
        }

        public int? Port => null;
        public string PipeName => _pipeName;
        public string AuthToken { get; private set; }
        public bool IsRunning => _running;
        internal bool IsAcceptThreadAlive => _acceptThread?.IsAlive ?? false;
        public bool IsClientConnected
        {
            get { lock (_gate) { try { return _activeServer?.IsConnected ?? false; } catch { return false; } } }
        }
        public DateTime? LastCommandTime { get; private set; }
        public TransportKind Kind => TransportKind.Pipe;
        public string ConnectionInfo => $"Pipe:{_pipeName}";

        public void Start()
        {
            lock (_gate)
            {
                if (_started || _stopped) throw new InvalidOperationException("Create a new DWG transport for each listener lifetime.");
                _started = true;
                AuthToken = TransportAuth.GenerateToken();
                _dispatcher = new CommandDispatcher(AuthToken, () => _running);
                _discovery = new TransportDiscovery(_target, AuthToken);
                try
                {
                    _activeServer = CreatePipe(_pipeName); // Reserve synchronously before advertising readiness.
                    _discovery.Publish("pipe", null, _pipeName);
                    _running = true;
                    _acceptThread = new Thread(AcceptLoop) { IsBackground = true, Name = "BimwrightDwg-PipeAccept" };
                    _acceptThread.Start();
                }
                catch
                {
                    _running = false; _stopped = true;
                    try { _activeServer?.Dispose(); } catch { }
                    _activeServer = null;
                    try { _discovery.Close(); } catch { }
                    throw;
                }
            }
        }

        public void Stop()
        {
            Thread thread;
            lock (_gate)
            {
                _running = false; _stopped = true;
                try { _stopCts.Cancel(); } catch { }
                try { if (_activeServer != null && RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) CancelIoEx(_activeServer.SafePipeHandle, IntPtr.Zero); } catch { }
                try { _activeServer?.Dispose(); } catch { }
                _activeServer = null;
                thread = _acceptThread;
            }
            try { _discovery?.Close(); } catch { }
            // Dispatch may be waiting for this UI thread; never join a running CAD operation.
            var joined = thread == null || (thread != Thread.CurrentThread && thread.Join(250));
            if (joined) DisposeStopCts();
        }

        private void DisposeStopCts()
        {
            if (Interlocked.Exchange(ref _stopCtsDisposed, 1) == 0)
            {
                try { _stopCts.Dispose(); } catch { }
            }
        }

        // CurrentUserOnly restricts the pipe DACL to the current Windows user and FirstPipeInstance
        // prevents local pipe squatting on .NET 8+/10+ (AutoCAD 2025-2027).
        internal static NamedPipeServerStream CreatePipe(string pipeName) => new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
#if NET
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | PipeOptions.FirstPipeInstance
#else
            PipeOptions.Asynchronous
#endif
        );

        internal static bool IsLocalPipeClient(SafePipeHandle handle)
        {
            if (handle == null || handle.IsInvalid || handle.IsClosed) return false;
            var name = new StringBuilder(256);
            if (!GetNamedPipeClientComputerNameW(handle, name, (uint)name.Capacity))
                return Marshal.GetLastWin32Error() == ErrorPipeLocal;
            return false;
        }

        internal static bool IsUnauthorizedResponse(string response)
        {
            if (string.IsNullOrWhiteSpace(response)) return false;
            try
            {
                var obj = JObject.Parse(response);
                if (obj.Value<bool?>("ok") != false) return false;
                return string.Equals(obj.Value<string>("error"), "unauthorized", StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private void AcceptLoop()
        {
            NamedPipeServerStream pipe;
            lock (_gate) { pipe = _activeServer; }
            var backoffMs = 50;
            try
            {
                while (_running)
                {
                    if (pipe == null)
                    {
                        try
                        {
                            var replacement = CreatePipe(_pipeName);
                            lock (_gate)
                            {
                                if (!_running) { replacement.Dispose(); return; }
                                pipe = _activeServer = replacement;
                            }
                            backoffMs = 50;
                        }
                        catch (Exception ex) when (_running && (ex is IOException || ex is UnauthorizedAccessException))
                        {
                            // Previous client handle may still be closing; retry without terminating listener.
                            if (_stopCts.Token.WaitHandle.WaitOne(backoffMs)) return;
                            backoffMs = Math.Min(backoffMs * 2, 1000);
                            continue;
                        }
                    }

                    var faulted = false;
                    try
                    {
                        // Keep the single pipe instance reserved across clients (no squatting gap or
                        // FirstPipeInstance collision when dropping a client before it closes its handle).
                        pipe.WaitForConnectionAsync(_stopCts.Token).GetAwaiter().GetResult();
                        if (!_running) return;
                        HandleClient(pipe);
                        backoffMs = 50;
                    }
                    catch (IOException) { faulted = true; }
                    catch (ObjectDisposedException) { faulted = true; }
                    catch (OperationCanceledException) { if (!_running) return; faulted = true; }
                    finally
                    {
                        if (faulted || !_running)
                        {
                            try { pipe.Dispose(); } catch { }
                            lock (_gate) { if (ReferenceEquals(_activeServer, pipe)) _activeServer = null; }
                            pipe = null;
                        }
                        else
                        {
                            try
                            {
                                // Unconditionally reset the single FirstPipeInstance handle for the next client,
                                // including when PipeStream.State transitioned to Broken (where IsConnected is false).
                                pipe.Disconnect();
                            }
                            catch
                            {
                                try { pipe.Dispose(); } catch { }
                                lock (_gate) { if (ReferenceEquals(_activeServer, pipe)) _activeServer = null; }
                                pipe = null;
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                PluginLog.Debug("Pipe listener stopped: " + ex.Message);
            }
            finally
            {
                _running = false;
                if (pipe != null)
                {
                    try { pipe.Dispose(); } catch { }
                    lock (_gate) { if (ReferenceEquals(_activeServer, pipe)) _activeServer = null; }
                }
                try { _discovery.Close(); } catch { }
                DisposeStopCts();
            }
        }

        private void HandleClient(NamedPipeServerStream pipe)
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) && !IsLocalPipeClient(pipe.SafePipeHandle))
            {
                PluginLog.Debug("Rejected remote pipe client.");
                return;
            }

            // Cancel pending overlapped pipe I/O on read/write timeouts WITHOUT disposing the single
            // FirstPipeInstance server handle so AcceptLoop can cleanly Disconnect() and keep serving.
            Action cancelPipeIo = () =>
            {
                try
                {
                    if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                        CancelIoEx(pipe.SafePipeHandle, IntPtr.Zero);
                }
                catch { }
            };

            var reader = new TransportFraming.BoundedLineReader(pipe);
            var authenticated = false;
            var connectionPolicy = new ConnectionRuntimePolicy();
            while (_running)
            {
                string line;
                var readTimeout = authenticated ? TransportFraming.InputTimeout : _preAuthIdleLimit;
                try { line = TransportFraming.ReadAsync(reader, TransportFraming.RequestBytes, readTimeout, cancelPipeIo).GetAwaiter().GetResult(); }
                catch (TimeoutException) { return; }
                catch (InvalidDataException) { return; }
                if (line == null) return;

                try { _ = JObject.Parse(line); }
                catch
                {
                    PluginLog.Debug("Dropped pipe connection after non-JSON frame.");
                    return;
                }

                lock (_gate) { if (!_running) return; LastCommandTime = DateTime.UtcNow; }
                string response;
                using (var dispatchCts = new CancellationTokenSource())
                using (StartDisconnectWatcher(pipe, dispatchCts))
                {
                    try { response = _dispatcher.Dispatch(line, dispatchCts.Token, connectionPolicy); }
                    catch (OperationCanceledException) when (dispatchCts.IsCancellationRequested) { return; }
                    catch (Exception ex) { response = CommandDispatcher.ErrorJson(null, "dispatch error: " + ex.Message); }
                }
                if (!_running) return;
                var isUnauthorized = IsUnauthorizedResponse(response);
                // CreatePipe uses a zero-byte kernel buffer so WriteAsync rendezvouses with the
                // client's ReadFile (preventing DisconnectNamedPipe from discarding an unread
                // unauthorized frame). Bound unauthorized writes tightly so a silent peer cannot
                // stall the single-instance pipe for the full 30 s WriteTimeout.
                var writeTimeout = isUnauthorized ? UnauthorizedWriteLimit : TransportFraming.WriteTimeout;
                try { TransportFraming.WriteAsync(pipe, response, TransportFraming.ResponseBytes, writeTimeout, cancelPipeIo).GetAwaiter().GetResult(); }
                catch (TimeoutException) { return; }
                catch (InvalidDataException) { return; }

                if (isUnauthorized) return;
                authenticated = true;
            }
        }

        private Timer StartDisconnectWatcher(NamedPipeServerStream pipe, CancellationTokenSource cts)
        {
            return new Timer(_ =>
            {
                if (!_running || !IsPipePeerConnected(pipe))
                {
                    try { cts.Cancel(); } catch { }
                }
            }, null, 50, 50);
        }

        private static bool IsPipePeerConnected(NamedPipeServerStream pipe)
        {
            try
            {
                if (pipe == null || !pipe.IsConnected) return false;
                var handle = pipe.SafePipeHandle;
                if (handle == null || handle.IsInvalid || handle.IsClosed) return false;
                if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return true;
                return PeekNamedPipe(handle, IntPtr.Zero, 0, IntPtr.Zero, out _, IntPtr.Zero);
            }
            catch
            {
                return false;
            }
        }
    }
}
