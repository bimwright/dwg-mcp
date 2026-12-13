using Bimwright.Dwg.Plugin;
using Xunit;

namespace Bimwright.Dwg.Tests
{
    /// <summary>FC-BUSY-01..03: host busy is HOST_BUSY, says "not started", and names the former ACAD_BUSY for one release.</summary>
    public class HostBusyContractTests
    {
        [Fact]
        public void FC_BUSY_message_starts_with_host_busy_says_not_started_and_names_the_former_code()
        {
            var message = HostBusyContract.Message("a command is in progress", "No drawing was activated.");
            Assert.Equal("HOST_BUSY: AutoCAD is busy (a command is in progress); the command was not started and will not run later " +
                "(formerly ACAD_BUSY). No drawing was activated. Retry when AutoCAD is idle.", message);
            Assert.Equal("HOST_BUSY: AutoCAD is busy (x); the command was not started and will not run later (formerly ACAD_BUSY). " +
                "Retry when AutoCAD is idle.", HostBusyContract.Message("x"));
        }

        [Fact]
        public void FC_BUSY_older_plugin_acad_busy_is_reported_as_host_busy_and_keeps_its_text()
        {
            var mapped = HostBusyContract.Normalize("ACAD_BUSY: AutoCAD has a command in progress. No drawing was activated.");
            Assert.Equal("HOST_BUSY: the command was not started (formerly ACAD_BUSY). AutoCAD has a command in progress. No drawing was activated.", mapped);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("HOST_BUSY: AutoCAD is busy (x); the command was not started and will not run later (formerly ACAD_BUSY). Retry when AutoCAD is idle.")]
        [InlineData("QUEUE_FULL: AutoCAD request queue is full (16 pending); command was not started.")]
        [InlineData("plugin read timeout; host work may still be running. Mentions ACAD_BUSY: later.")]
        [InlineData("acad_busy: lower case is not the code")]
        public void FC_BUSY_other_errors_are_returned_unchanged(string error)
            => Assert.Equal(error, HostBusyContract.Normalize(error));
    }
}
