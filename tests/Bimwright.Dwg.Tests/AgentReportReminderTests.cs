using Bimwright.Dwg.Server;
using ModelContextProtocol.Protocol;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Bimwright.Dwg.Tests;

public class AgentReportReminderTests
{
    [Fact]
    public void Full_reminder_is_retried_until_delivered_then_shortens_until_a_report_succeeds()
    {
        var reminder = new AgentReportReminder(() => true);
        string Write(string payload = "created") => reminder.Serialize("create_line", new McpResponse { Ok = true, Result = payload });
        static CallToolResult Reply(string text) => new() { Content = new[] { new TextContentBlock { Text = text } } };
        static string Prompt(string text) => JObject.Parse(text).Value<string>("_report");

        var withoutReminder = Reply(reminder.Serialize("get_drawing_info", new McpResponse { Ok = true, Result = new string('x', 5000) }));
        var cap = ResponseBudget.Measure(withoutReminder);
        var first = Write(new string('x', 5000));
        Assert.Equal(AgentReportReminder.Text, Prompt(first));
        var delivered = ResponseBudget.Apply(Reply(first), new DwgMcpConfig { ResponseBudgetBytes = cap }, false, "dwg_create_line");
        var deliveredText = Assert.IsType<TextContentBlock>(Assert.Single(delivered.Content)).Text;
        Assert.Null(Prompt(deliveredText));
        reminder.RecordDelivery(deliveredText);

        var second = Write();
        Assert.Equal(AgentReportReminder.Text, Prompt(second));
        reminder.RecordDelivery(second);
        Assert.Equal(AgentReportReminder.ShortText, Prompt(Write()));

        reminder.Serialize("report_task_result", new McpResponse { Ok = false });
        Assert.Equal(AgentReportReminder.ShortText, Prompt(Write()));
        Assert.Null(Prompt(reminder.Serialize("report_task_result", new McpResponse { Ok = true })));
        Assert.Equal(AgentReportReminder.Text, Prompt(Write()));
    }

    // FC-B-04 (e): a non-atomic batch where step 0 wrote and step 1 failed still emits _report even with outer ok:false;
    // an atomic rollback or a batch with no successful write step does not.
    [Fact]
    public void FC_B_04_e_failed_non_atomic_batch_with_earlier_write_still_triggers_report_reminder()
    {
        var reminder = new AgentReportReminder(() => true);
        static string Prompt(string text) => JObject.Parse(text).Value<string>("_report");

        var partialWrite = new McpResponse
        {
            Ok = false,
            Error = "BATCH_STEP_FAILED: step 1 ('create_circle') failed; 1 step did not run.",
            Result = new JObject
            {
                ["transactional"] = false,
                ["partial_failure"] = true,
                ["results"] = new JArray(
                    new JObject { ["index"] = 0, ["cmd"] = "create_line", ["ok"] = true, ["outcome"] = "succeeded", ["mutation_applied"] = JValue.CreateNull() },
                    new JObject { ["index"] = 1, ["cmd"] = "create_circle", ["ok"] = false, ["outcome"] = "failed", ["mutation_applied"] = JValue.CreateNull() },
                    new JObject { ["index"] = 2, ["cmd"] = "erase_entities", ["ok"] = false, ["outcome"] = "skipped", ["mutation_applied"] = false })
            }
        };
        Assert.Equal(AgentReportReminder.Text, Prompt(reminder.Serialize("batch_execute", partialWrite)));

        var atomicRolledBack = new McpResponse
        {
            Ok = false,
            Error = "BATCH_ROLLED_BACK: step 1 ('create_circle') failed; transaction rolled back; 1 step did not run.",
            Result = new JObject
            {
                ["transactional"] = true,
                ["rolled_back"] = true,
                ["partial_failure"] = true,
                ["results"] = new JArray(
                    new JObject { ["index"] = 0, ["cmd"] = "create_line", ["ok"] = false, ["outcome"] = "rolled_back", ["mutation_applied"] = false },
                    new JObject { ["index"] = 1, ["cmd"] = "create_circle", ["ok"] = false, ["outcome"] = "failed", ["mutation_applied"] = false })
            }
        };
        Assert.Null(Prompt(reminder.Serialize("batch_execute", atomicRolledBack)));

        var failedAtFirstStep = new McpResponse
        {
            Ok = false,
            Error = "BATCH_STEP_FAILED: step 0 ('create_line') failed; 1 step did not run.",
            Result = new JObject
            {
                ["transactional"] = false,
                ["partial_failure"] = true,
                ["results"] = new JArray(
                    new JObject { ["index"] = 0, ["cmd"] = "create_line", ["ok"] = false, ["outcome"] = "failed", ["mutation_applied"] = JValue.CreateNull() },
                    new JObject { ["index"] = 1, ["cmd"] = "create_circle", ["ok"] = false, ["outcome"] = "skipped", ["mutation_applied"] = false })
            }
        };
        Assert.Null(Prompt(reminder.Serialize("batch_execute", failedAtFirstStep)));

        var preflightRefused = new McpResponse { Ok = false, Error = "INVALID_ARGUMENT: too many commands" };
        Assert.Null(Prompt(reminder.Serialize("batch_execute", preflightRefused)));
    }
}
