using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using Bimwright.Dwg.Server;
using Bimwright.Dwg.Server.Bake;
using Bimwright.Dwg.Server.Tools;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Bimwright.Dwg.Tests
{
    [Collection("Script handlers")]
    public class ToolBakerIssueDraftTests
    {
        [Fact]
        public async Task CreateBakeIssueDraft_RedactsCredentialsUrlsPathsAndCadFilenamesWhileKeepingMetadata()
        {
            using var scope = new FixtureScope();
            scope.Db.UpsertSuggestion(new BakeSuggestionRecord
            {
                Id = "sug-redact-1",
                ClusterKey = "cluster-redact-1",
                Source = "preset",
                Title = "Bake update_texts for C:\\Users\\Alice\\Client Alpha\\Tower A.dwg (https://internal.corp.local/title/api?key=urlsecret1) sk-proj-titleSecret123456 Bearer eyJhbGciOiJIUzI1NiJ9.titlePayload.sig1 api_key=title_ak_1 title_floor_plan.dwg",
                Description = "Repeated on \\\\fileserver01\\Shared Folder\\Client Gamma\\Site Plan.dwg and D:/Projects/Client Beta/site_export.dxf. "
                    + "Files: DESC_PLAN.DWG, desc_export.dxf, desc_template.dwt, desc_rules.dws. "
                    + "Auth: Bearer desc-bearer-tok_22, Authorization: Basic dXNlcjpwYXNz, password=\"desc secret pass\", token: desc_tok_2, secret='desc_sec_3', "
                    + "{\"api_key\": \"desc_json_key\", \"password\": \"desc_json_pass\"}, sk-live-descSecret987654, http://10.20.30.40:8080/desc/hook?file=secret.dwg.",
                State = BakeSuggestionStates.Open,
                Score = 4.5,
                CreatedAt = DateTimeOffset.UtcNow.ToString("o"),
                UpdatedAt = DateTimeOffset.UtcNow.ToString("o"),
                PayloadJson = new JObject
                {
                    ["tool"] = "update_texts",
                    ["api_key"] = "sk-ant-payloadSecret555555",
                    ["password"] = "payload-db-password-42",
                    ["token"] = "payload-plain-tok-66",
                    ["secret"] = "payload-plain-sec-55",
                    ["auth_token"] = "payload-auth-tok-88",
                    ["client_secret"] = "payload-client-sec-77",
                    ["authorization"] = "Bearer payload-bearer-tok_33",
                    ["webhook_url"] = "https://hooks.internal.corp/payload/notify?token=urltok2",
                    ["drawing_path"] = @"C:\Users\Alice\Client Alpha\Floor 1.dwg",
                    ["unc_path"] = @"\\nas02.corp.local\Engineering\Client Delta\detail.dxf",
                    ["export_dir"] = @"C:\Users\Alice\Client Secret Folder",
                    ["drawing_name"] = "Client Tower Payload.dwg",
                    ["export_file"] = "payload_export.dxf",
                    ["template_file"] = "payload_std.dwt",
                    ["standards_file"] = "payload_chk.dws",
                    ["nested"] = new JObject
                    {
                        ["note"] = "See C:\\Users\\Bob\\Inner Folder\\nested.dwg and Bearer inline-bearer-99 and sk-live-inlineSecret777 and api_key=\"inline_key_88\"",
                        ["embedded_json"] = "{\"password\":\"embedded_pass_99\",\"path\":\"C:\\\\Users\\\\Carol\\\\embedded.dwg\",\"tool\":\"update_texts\"}"
                    },
                    ["sample"] = new JObject
                    {
                        ["parameter_kinds"] = new JObject
                        {
                            ["layer"] = "string",
                            ["count"] = "number"
                        }
                    }
                }.ToString()
            });

            var response = JObject.Parse(await ToolBakerTools.CreateBakeIssueDraft("sug-redact-1"));

            Assert.True(response.Value<bool>("ok"));
            var title = response["issue"]?.Value<string>("title") ?? string.Empty;
            var body = response["issue"]?.Value<string>("body") ?? string.Empty;
            var combined = title + "\n" + body;

            var forbidden = new[]
            {
                "sk-proj-titleSecret123456",
                "sk-live-descSecret987654",
                "sk-ant-payloadSecret555555",
                "sk-live-inlineSecret777",
                "eyJhbGciOiJIUzI1NiJ9.titlePayload.sig1",
                "desc-bearer-tok_22",
                "payload-bearer-tok_33",
                "inline-bearer-99",
                "dXNlcjpwYXNz",
                "title_ak_1",
                "desc secret pass",
                "desc_tok_2",
                "desc_sec_3",
                "desc_json_key",
                "desc_json_pass",
                "payload-db-password-42",
                "payload-plain-tok-66",
                "payload-plain-sec-55",
                "payload-auth-tok-88",
                "payload-client-sec-77",
                "inline_key_88",
                "embedded_pass_99",
                "internal.corp.local",
                "urlsecret1",
                "10.20.30.40",
                "hooks.internal.corp",
                "urltok2",
                "Client Alpha",
                "Client Beta",
                "Client Gamma",
                "Client Delta",
                "Client Secret Folder",
                "Inner Folder",
                "Alice",
                "Bob",
                "Carol",
                "fileserver01",
                "nas02.corp.local",
                "Tower A.dwg",
                "title_floor_plan.dwg",
                "Site Plan.dwg",
                "site_export.dxf",
                "DESC_PLAN.DWG",
                "desc_export.dxf",
                "desc_template.dwt",
                "desc_rules.dws",
                "Floor 1.dwg",
                "detail.dxf",
                "Client Tower Payload.dwg",
                "payload_export.dxf",
                "payload_std.dwt",
                "payload_chk.dws",
                "nested.dwg",
                "embedded.dwg",
                "http://",
                "https://"
            };

            foreach (var leak in forbidden)
            {
                Assert.DoesNotContain(leak, combined, StringComparison.OrdinalIgnoreCase);
            }

            Assert.StartsWith("[ToolBaker] ", title, StringComparison.Ordinal);
            Assert.Contains("update_texts", title, StringComparison.Ordinal);
            Assert.Contains("- id: `sug-redact-1`", body, StringComparison.Ordinal);
            Assert.Contains("- source: `preset`", body, StringComparison.Ordinal);
            Assert.Contains("- score: `4.5`", body, StringComparison.Ordinal);

            var payload = ExtractPayloadObject(body);
            Assert.Equal("update_texts", payload.Value<string>("tool"));
            Assert.Equal("<secret>", payload.Value<string>("api_key"));
            Assert.Equal("<secret>", payload.Value<string>("password"));
            Assert.Equal("<secret>", payload.Value<string>("token"));
            Assert.Equal("<secret>", payload.Value<string>("secret"));
            Assert.Equal("<secret>", payload.Value<string>("auth_token"));
            Assert.Equal("<secret>", payload.Value<string>("client_secret"));
            Assert.Equal("<secret>", payload.Value<string>("authorization"));
            Assert.Equal("<url>", payload.Value<string>("webhook_url"));
            Assert.Equal("<path>", payload.Value<string>("drawing_path"));
            Assert.Equal("<path>", payload.Value<string>("unc_path"));
            Assert.Equal("<path>", payload.Value<string>("export_dir"));
            Assert.Equal("<drawing>", payload.Value<string>("drawing_name"));
            Assert.Equal("<drawing>", payload.Value<string>("export_file"));
            Assert.Equal("<drawing>", payload.Value<string>("template_file"));
            Assert.Equal("<drawing>", payload.Value<string>("standards_file"));
            Assert.Equal("string", payload["sample"]?["parameter_kinds"]?.Value<string>("layer"));
            Assert.Equal("number", payload["sample"]?["parameter_kinds"]?.Value<string>("count"));

            var embedded = JObject.Parse(payload["nested"]?.Value<string>("embedded_json") ?? "{}");
            Assert.Equal("<secret>", embedded.Value<string>("password"));
            Assert.Equal("<path>", embedded.Value<string>("path"));
            Assert.Equal("update_texts", embedded.Value<string>("tool"));
        }

        [Fact]
        public async Task CreateBakeIssueDraft_MalformedPayloadJson_StillRedactsSensitiveData()
        {
            using var scope = new FixtureScope();
            scope.Db.UpsertSuggestion(new BakeSuggestionRecord
            {
                Id = "sug-malformed-1",
                ClusterKey = "cluster-malformed-1",
                Source = "macro",
                Title = "Macro draft",
                Description = "Repeated macro",
                State = BakeSuggestionStates.Open,
                Score = 3,
                CreatedAt = DateTimeOffset.UtcNow.ToString("o"),
                UpdatedAt = DateTimeOffset.UtcNow.ToString("o"),
                PayloadJson = "{\"tool\": \"update_texts\", \"api_key\": \"raw_secret_key\", \"url\": \"https://intranet.local/a\", \"path\": \"C:\\\\Users\\\\Alice\\\\Client\\\\plan.dwg\", \"unc\": \"\\\\\\\\srv01\\\\share\\\\site.dxf\", \"file\": \"sheet.dwt\" trailing token=raw_trailing_tok"
            });

            var response = JObject.Parse(await ToolBakerTools.CreateBakeIssueDraft("sug-malformed-1"));

            Assert.True(response.Value<bool>("ok"));
            var body = response["issue"]?.Value<string>("body") ?? string.Empty;
            Assert.DoesNotContain("raw_secret_key", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("raw_trailing_tok", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("intranet.local", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Alice", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("srv01", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("plan.dwg", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("site.dxf", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("sheet.dwt", body, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("- id: `sug-malformed-1`", body, StringComparison.Ordinal);
            Assert.Contains("- source: `macro`", body, StringComparison.Ordinal);
            Assert.Contains("\"tool\": \"update_texts\"", body, StringComparison.Ordinal);
        }

        [Fact]
        public async Task CreateBakeIssueDraft_PreservesCleanMetadataAndOrdinaryCadTerms()
        {
            using var scope = new FixtureScope();
            scope.Db.UpsertSuggestion(new BakeSuggestionRecord
            {
                Id = "sug-clean-1",
                ClusterKey = "cluster-clean-1",
                Source = "preset",
                Title = "Bake repeated dwg_update_texts",
                Description = "Repeated DWG workflow detected for Basic layer cleanup (task-1234567890, Bimwright.Dwg.Server, SK-001-REV2).",
                State = BakeSuggestionStates.Open,
                Score = 6,
                CreatedAt = DateTimeOffset.UtcNow.ToString("o"),
                UpdatedAt = DateTimeOffset.UtcNow.ToString("o"),
                PayloadJson = new JObject
                {
                    ["tool"] = "update_texts",
                    ["sequence"] = new JArray("list_layers", "update_texts"),
                    ["output_choices"] = new JArray("mcp_only"),
                    ["sample"] = new JObject
                    {
                        ["parameter_kinds"] = new JObject
                        {
                            ["layer"] = "string",
                            ["apply_unicode_style"] = "bool"
                        }
                    }
                }.ToString()
            });

            var response = JObject.Parse(await ToolBakerTools.CreateBakeIssueDraft("sug-clean-1"));

            Assert.True(response.Value<bool>("ok"));
            var title = response["issue"]?.Value<string>("title") ?? string.Empty;
            var body = response["issue"]?.Value<string>("body") ?? string.Empty;

            Assert.Equal("[ToolBaker] Bake repeated dwg_update_texts", title);
            Assert.Contains(
                "Repeated DWG workflow detected for Basic layer cleanup (task-1234567890, Bimwright.Dwg.Server, SK-001-REV2).",
                body,
                StringComparison.Ordinal);
            Assert.Contains("- id: `sug-clean-1`", body, StringComparison.Ordinal);
            Assert.Contains("- source: `preset`", body, StringComparison.Ordinal);
            Assert.Contains("- score: `6`", body, StringComparison.Ordinal);

            var payload = ExtractPayloadObject(body);
            Assert.Equal("update_texts", payload.Value<string>("tool"));
            Assert.Equal(new[] { "list_layers", "update_texts" }, payload["sequence"].Values<string>());
            Assert.Equal("string", payload["sample"]?["parameter_kinds"]?.Value<string>("layer"));
            Assert.Equal("bool", payload["sample"]?["parameter_kinds"]?.Value<string>("apply_unicode_style"));
        }

        [Theory]
        [InlineData("en-US")]
        [InlineData("vi-VN")]
        [InlineData("ru-RU")]
        [InlineData("es-ES")]
        [InlineData("fr-FR")]
        [InlineData("ar-SA")]
        public async Task CreateBakeIssueDraft_WritesScoreWithDecimalPointUnderEveryRegionalFormat(string culture)
        {
            using var scope = new FixtureScope();
            scope.Db.UpsertSuggestion(new BakeSuggestionRecord
            {
                Id = "sug-score-1",
                ClusterKey = "cluster-score-1",
                Source = "preset",
                Title = "Bake repeated dwg_update_texts",
                Description = "Repeated DWG workflow detected.",
                State = BakeSuggestionStates.Open,
                Score = 4.5,
                CreatedAt = DateTimeOffset.UtcNow.ToString("o"),
                UpdatedAt = DateTimeOffset.UtcNow.ToString("o"),
                PayloadJson = "{}"
            });

            var previous = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
                var response = JObject.Parse(await ToolBakerTools.CreateBakeIssueDraft("sug-score-1"));

                Assert.True(response.Value<bool>("ok"));
                Assert.Contains("- score: `4.5`", response["issue"]?.Value<string>("body") ?? string.Empty, StringComparison.Ordinal);
            }
            finally
            {
                CultureInfo.CurrentCulture = previous;
            }
        }

        [Fact]
        public void BakeIssueDraftRedactor_HandlesParenthesizedFoldersAndNullOrEmptyInputs()
        {
            Assert.Null(BakeIssueDraftRedactor.RedactText(null));
            Assert.Equal(string.Empty, BakeIssueDraftRedactor.RedactText(string.Empty));
            Assert.Equal("{}", BakeIssueDraftRedactor.RedactPayloadJson(null));
            Assert.Equal("{}", BakeIssueDraftRedactor.RedactPayloadJson("   "));

            var redacted = BakeIssueDraftRedactor.RedactText(
                @"Opened (C:\Users\Alice\Project (Acme Corp)\plan.dwg) and saved to C:\Work\a.dwg.");
            Assert.Equal("Opened (<path>) and saved to <path>.", redacted);
            Assert.DoesNotContain("Acme Corp", redacted, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Alice", redacted, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("plan.dwg", redacted, StringComparison.OrdinalIgnoreCase);
        }

        // BW-REDACT-001 FC-RED-03 / FC-RED-05: quoted/JSON bare CAD extensions stay intact; near-miss completes quickly.
        [Theory]
        [InlineData(@"{""error"":""Expected a .dwg""}")]
        [InlineData("Expected a .dwg drawing, '.dxf', or `.dwt`.")]
        public void BakeIssueDraftRedactor_PreservesBareExtensionsInTextAndJson(string message)
        {
            Assert.Equal(message, BakeIssueDraftRedactor.RedactText(message));
        }

        [Fact]
        public void BakeIssueDraftRedactor_PreservesBareExtensionInJsonPayload()
        {
            var payload = BakeIssueDraftRedactor.RedactPayloadJson(@"{""error"":""Expected a .dwg"",""file"":""Client Plan.dwg""}");
            var parsed = JObject.Parse(payload);
            Assert.Equal("Expected a .dwg", parsed.Value<string>("error"));
            Assert.Equal("<drawing>", parsed.Value<string>("file"));
        }

        [Fact]
        public void BakeIssueDraftRedactor_LargeNearMissCompletesQuickly()
        {
            var input = string.Join(" ", System.Linq.Enumerable.Repeat("Drawing", 25000)) + ".dwx";
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var redacted = BakeIssueDraftRedactor.RedactText(input);
            sw.Stop();
            Assert.Equal(input, redacted);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1), $"Redaction took {sw.Elapsed.TotalMilliseconds:N0} ms.");
        }

        private static JObject ExtractPayloadObject(string body)
        {
            const string fenceStart = "```json\n";
            var start = body.IndexOf(fenceStart, StringComparison.Ordinal);
            Assert.True(start >= 0, "Expected JSON payload fence in issue body.");
            var contentStart = start + fenceStart.Length;
            var end = body.IndexOf("\n```", contentStart, StringComparison.Ordinal);
            Assert.True(end >= contentStart, "Expected closing fence in issue body.");
            var json = body.Substring(contentStart, end - contentStart);
            return JObject.Parse(json);
        }

        private sealed class FixtureScope : IDisposable
        {
            private readonly DwgMcpConfig _previousConfig;
            private readonly BakePaths _previousPaths;
            private readonly string _root;

            public BakeDb Db { get; }

            public FixtureScope()
            {
                _previousConfig = ServerState.Config;
                _previousPaths = ToolBakerTools.PathsOverride;
                _root = Path.Combine(Path.GetTempPath(), "dwg-bake-issue-draft-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(_root);
                var paths = new BakePaths(_root);
                Db = new BakeDb(paths);
                Db.Migrate();
                ServerState.Config = new DwgMcpConfig
                {
                    Toolsets = new List<string> { "all" },
                    EnableToolbaker = true
                };
                ToolBakerTools.PathsOverride = paths;
            }

            public void Dispose()
            {
                Db.Dispose();
                ToolBakerTools.PathsOverride = _previousPaths;
                ServerState.Config = _previousConfig;
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                var tempRoot = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (Path.GetFullPath(_root).StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase) && Directory.Exists(_root))
                {
                    try { Directory.Delete(_root, recursive: true); } catch { }
                }
            }
        }
    }
}
