using Bimwright.Dwg.Plugin;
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

    private const string OneOfTwoItemsApplied =
        "[{\"handle\":\"2A\",\"ok\":true},{\"handle\":\"FF\",\"ok\":false,\"error\":\"handle not found\"}]";

    // FC-B-04 (e) / D12 decision A2: a non-atomic update_texts step that applied some items but reported a per-entity
    // error is a failed step (command_ok:true, ok:false), yet entities changed, so the reminder still counts it as before A2.
    [Fact]
    public void FC_B_04_e_non_atomic_update_texts_step_with_some_items_applied_still_triggers_report_reminder()
    {
        var response = BatchWithRanButFailedStep("update_texts", JArray.Parse(OneOfTwoItemsApplied), atomic: false);
        Assert.Equal(AgentReportReminder.Text, ReportPrompt(response));
    }

    // FC-B-04 (e) / D12 decision A2: an update_texts step where every item failed changed nothing, so no reminder.
    [Fact]
    public void FC_B_04_e_non_atomic_update_texts_step_with_every_item_failed_does_not_trigger_report_reminder()
    {
        var entities = JArray.Parse("[{\"handle\":\"FF\",\"ok\":false,\"error\":\"handle not found\"},{\"handle\":\"FE\",\"ok\":false,\"error\":\"entity is not text\"}]");
        var response = BatchWithRanButFailedStep("update_texts", entities, atomic: false);
        Assert.Null(ReportPrompt(response));
    }

    // FC-B-04 (e): a send_code step whose command ran but whose script failed or reported no boolean status
    // (command_ok:true, ok:false) is not a successful write, so no reminder.
    [Theory]
    [InlineData("{\"ok\":false,\"error\":\"script failed\"}")]
    [InlineData("{\"ok\":\"true\"}")]
    [InlineData("null")]
    public void FC_B_04_e_send_code_step_that_ran_but_did_not_succeed_does_not_trigger_report_reminder(string payload)
    {
        var response = BatchWithRanButFailedStep("send_code", JToken.Parse(payload), atomic: false);
        Assert.Null(ReportPrompt(response));
    }

    // FC-B-04 (e) / D12 decision A2: a non-atomic entity edit with one item error still applied the other items,
    // so the reminder is emitted exactly as it was before A2.
    [Theory]
    [InlineData("move_entities")]
    [InlineData("change_layer")]
    public void FC_B_04_e_non_atomic_entity_edit_step_with_an_item_error_still_triggers_report_reminder(string command)
    {
        var response = BatchWithRanButFailedStep(command, new JObject { ["results"] = JArray.Parse(OneOfTwoItemsApplied) }, atomic: false);
        Assert.Equal(AgentReportReminder.Text, ReportPrompt(response));
    }

    // FC-B-04 (e) / D12 decision A2: the same per-entity failure in an atomic batch rolls everything back, so no reminder.
    [Theory]
    [InlineData("update_texts")]
    [InlineData("move_entities")]
    public void FC_B_04_e_atomic_rolled_back_batch_with_a_per_entity_failed_step_does_not_trigger_report_reminder(string command)
    {
        JToken payload = command == "update_texts"
            ? JArray.Parse(OneOfTwoItemsApplied)
            : new JObject { ["results"] = JArray.Parse(OneOfTwoItemsApplied) };
        var response = BatchWithRanButFailedStep(command, payload, atomic: true);
        Assert.True(JObject.FromObject(response.Result).Value<bool>("rolled_back"));
        Assert.Null(ReportPrompt(response));
    }

    // Runs [get_drawing_info, command, create_line] through the real BatchExecutor so the step shape is the one the
    // plugin sends: the read step succeeds, `command` runs but fails (command_ok:true, ok:false), and create_line is skipped.
    private static McpResponse BatchWithRanButFailedStep(string command, JToken payload, bool atomic)
    {
        var request = new JObject
        {
            ["commands"] = new JArray(
                new JObject { ["cmd"] = "get_drawing_info", ["params"] = new JObject() },
                new JObject { ["cmd"] = command, ["params"] = new JObject() },
                new JObject { ["cmd"] = "create_line", ["params"] = new JObject() })
        };
        if (atomic) request["atomic"] = true;
        var result = BatchExecutor.Run(request,
            (cmd, _) => CommandResult.Success(cmd == command ? payload : new JObject { ["handle"] = "2C" }),
            atomic ? () => new NoTransaction() : null);

        Assert.False(result.Ok);
        var body = JObject.FromObject(result.Result);
        var step = body["results"][1];
        Assert.Equal(command, step.Value<string>("cmd"));
        Assert.True(step.Value<bool>("command_ok"));
        Assert.False(step.Value<bool>("ok"));
        Assert.Equal("skipped", body["results"][2].Value<string>("outcome"));
        return new McpResponse { Ok = result.Ok, Error = result.Error, Result = body };
    }

    private static string ReportPrompt(McpResponse response)
        => JObject.Parse(new AgentReportReminder(() => true).Serialize("batch_execute", response)).Value<string>("_report");

    private sealed class NoTransaction : IBatchTransaction
    {
        public void Commit() { }
        public void Abort() { }
        public void Dispose() { }
    }
}
