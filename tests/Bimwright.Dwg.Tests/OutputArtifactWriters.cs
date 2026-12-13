using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Bimwright.Dwg.Plugin;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Bimwright.Dwg.Tests
{
    /// <summary>
    /// Entry point of the test assembly. The test host loads the assembly as a library and never calls it; the
    /// cross-process output store test starts this assembly again as writer processes.
    /// </summary>
    internal static class TestAssemblyEntryPoint
    {
        public static int Main(string[] args)
            => args.Length == 3 && args[0] == OutputArtifactWriters.ProcessMode ? OutputArtifactWriters.RunProcess(args[1], args[2]) : 0;
    }

    /// <summary>Concurrent writers to one output store, as threads of this process or as writer processes.</summary>
    internal static class OutputArtifactWriters
    {
        internal const string ProcessMode = "--output-artifact-writer";
        internal const int Rounds = 20, Writers = 12, WritersPerProcess = 6;
        private static readonly DateTime First = new DateTime(2026, 10, 25, 0, 0, 0, DateTimeKind.Utc);

        // Rounds are two days apart, so age retention only removes rounds at least four back, never the round being checked.
        internal static DateTime RoundTime(int round) => First.AddDays(2 * round);

        internal static string Payload(string writer, int round, int index)
            => new JObject { ["writer"] = writer, ["round"] = round, ["index"] = index,
                ["text"] = "Nguyễn-秘密🔐 " + new string((char)('a' + index % 26), 256 * 1024) }.ToString(Formatting.None);

        internal static JObject Write(string root, string writer, int round, int index)
            => OutputArtifactStore.Write(Payload(writer, round, index), "test_result", root, RoundTime(round),
                OutputArtifactStore.MaxFileBytes, OutputArtifactStore.MaxGroupBytes, OutputArtifactStore.MaxFiles);

        /// <summary>Starts all writers together behind one gate. Every wait is bounded.</summary>
        internal static JObject[] RunThreads(int count, Func<int, JObject> write)
        {
            var results = new JObject[count];
            var errors = new ConcurrentQueue<Exception>();
            using (var gate = new Barrier(count))
            {
                var threads = Enumerable.Range(0, count).Select(i => new Thread(() =>
                {
                    try { gate.SignalAndWait(TimeSpan.FromMinutes(1)); results[i] = write(i); }
                    catch (Exception ex) { errors.Enqueue(ex); }
                }) { IsBackground = true }).ToArray();
                foreach (var thread in threads) thread.Start();
                foreach (var thread in threads)
                    if (!thread.Join(TimeSpan.FromMinutes(2))) throw new TimeoutException("A writer thread did not finish within two minutes.");
            }
            if (!errors.IsEmpty) throw new AggregateException(errors);
            return results;
        }

        /// <summary>Writer process: one round number per input line, one JSON array of receipts per output line.</summary>
        internal static int RunProcess(string root, string writer)
        {
            var utf8 = new UTF8Encoding(false);
            using (var input = new StreamReader(Console.OpenStandardInput(), utf8))
            using (var output = new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true })
            {
                output.WriteLine("ready");
                for (var line = input.ReadLine(); line != null; line = input.ReadLine())
                {
                    var round = int.Parse(line, CultureInfo.InvariantCulture);
                    output.WriteLine(new JArray(RunThreads(WritersPerProcess, i => Write(root, writer, round, i))).ToString(Formatting.None));
                }
            }
            return 0;
        }
    }

    /// <summary>A writer process started from this test assembly. It ends when its input closes.</summary>
    internal sealed class OutputArtifactWriterProcess : IAsyncDisposable
    {
        private static readonly TimeSpan ReplyWait = TimeSpan.FromMinutes(2);
        private readonly Process process;
        private readonly Task<string> errors;
        internal string Writer { get; }

        private OutputArtifactWriterProcess(Process process, string writer)
        {
            this.process = process; Writer = writer;
            errors = process.StandardError.ReadToEndAsync();
        }

        internal static OutputArtifactWriterProcess Start(string root, string writer)
        {
            var start = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = new UTF8Encoding(false)
            };
            foreach (var argument in new[] { typeof(OutputArtifactWriters).Assembly.Location, OutputArtifactWriters.ProcessMode, root, writer })
                start.ArgumentList.Add(argument);
            return new OutputArtifactWriterProcess(Process.Start(start), writer);
        }

        internal Task<string> ReadyAsync() => ReadLineAsync();

        internal async Task<JObject[]> RoundAsync(int round)
        {
            await process.StandardInput.WriteLineAsync(round.ToString(CultureInfo.InvariantCulture));
            await process.StandardInput.FlushAsync();
            return JArray.Parse(await ReadLineAsync()).Cast<JObject>().ToArray();
        }

        private async Task<string> ReadLineAsync()
        {
            var line = await process.StandardOutput.ReadLineAsync().WaitAsync(ReplyWait);
            if (line != null) return line;
            throw new InvalidOperationException("Writer process " + Writer + " ended early: " + await errors.WaitAsync(ReplyWait));
        }

        public async ValueTask DisposeAsync()
        {
            try { process.StandardInput.Close(); } catch (IOException) { }
            // Only this test's own writer process is ever stopped here, and only if it ignores the end of its input.
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30)); }
            catch (TimeoutException) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30)); }
            process.Dispose();
        }
    }
}
