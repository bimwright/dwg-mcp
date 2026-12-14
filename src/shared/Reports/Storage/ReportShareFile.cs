using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Bimwright.Dwg.Plugin.Reports.Binding;
using Bimwright.Dwg.Plugin.Reports.Model;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Bimwright.Dwg.Plugin.Reports.Storage
{
    public sealed class ReportExportResult
    {
        public byte[] Bytes { get; set; }
        public string SuggestedFileName { get; set; }
        public ReportShareError Error { get; set; }
        public string Detail { get; set; }
    }

    public sealed class ReportImportResult
    {
        public AgentReport Report { get; set; }
        public ReportShareError Error { get; set; }
        public string SourceHost { get; set; }
        public string Detail { get; set; }
    }

    /// <summary>
    /// Reads and writes .bwreport share files for dwg-mcp (BW-REPORT-001 RC-SHR-01..05, RC-SEC-01..03). Host-free.
    /// </summary>
    public static class ReportShareFile
    {
        public const string Format = "bimwright-report";
        public const int FormatVersion = 1;
        public const string Product = "dwg-mcp";
        public const string Extension = ".bwreport";
        public const long MaxBytes = 2L * 1024 * 1024;
        public const int MaxDepth = 32;
        public const int SharedByLength = 80;
        public const int SharedNoteLength = 500;
        public const int MaxDocuments = 32;

        private static readonly Dictionary<string, string> Hosts = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["rvt-mcp"] = "Revit",
            ["dwg-mcp"] = "AutoCAD",
            ["nwd-mcp"] = "Navisworks",
            ["ipt-mcp"] = "Inventor"
        };

        private static readonly HashSet<string> ReservedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
        };

        /// <summary>Cleans, masks, validates and packs one AutoCAD report into a .bwreport file (RC-SHR-01..03).</summary>
        public static ReportExportResult Export(AgentReport report, string sharedBy, string sharedNote, DateTime utcNow)
        {
            if (report == null) return new ReportExportResult { Error = ReportShareError.Invalid, Detail = "report is missing." };
            var maskedBy = Clean(sharedBy == null ? null : SecretMasker.Mask(sharedBy));
            var maskedNote = Clean(sharedNote == null ? null : SecretMasker.Mask(sharedNote));
            var sourceReportId = !string.IsNullOrWhiteSpace(report.Share?.SourceReportId)
                ? report.Share.SourceReportId
                : report.ReportId;
            var copy = new AgentReport
            {
                SchemaVersion = ReportJson.SchemaVersion,
                ReportId = sourceReportId,
                TaskId = report.TaskId,
                Outcome = report.Outcome,
                Summary = SecretMasker.Mask(report.Summary ?? ""),
                Body = report.Body == null ? null : ReportBuilder.MaskBody(report.Body),
                CreatedUtc = report.CreatedUtc,
                UpdatedUtc = report.UpdatedUtc,
                Source = report.Source == null || report.Source.AcadYear <= 0 ? null : new ReportSource { AcadYear = report.Source.AcadYear },
                Documents = (report.Documents ?? new List<ReportDocument>()).Where(d => d != null).Select(d => new ReportDocument
                {
                    Ref = d.Ref,
                    Title = d.Title,
                    MatchName = string.IsNullOrWhiteSpace(d.MatchName) ? ReportMatchName.ForDrawing(d.Title, d.Path) : d.MatchName.Trim()
                }).ToList(),
                Links = (report.Links ?? new List<ReportLink>()).Where(l => l != null).Select(l => new ReportLink
                {
                    Label = l.Label,
                    Doc = l.Doc,
                    Entities = (l.Entities ?? new List<ReportEntity>()).Where(e => e != null).Select(e => new ReportEntity
                    {
                        Handle = e.Handle,
                        Type = e.Type,
                        Layer = e.Layer,
                        Space = e.Space
                    }).ToList()
                }).ToList(),
                Changes = null,
                Share = null
            };

            var invalid = Validate(copy, maskedBy, maskedNote);
            if (invalid != null) return new ReportExportResult { Error = ReportShareError.Invalid, Detail = invalid };

            JObject reportJson;
            using (var reader = new JsonTextReader(new StringReader(ReportJson.Serialize(copy)))
                { DateParseHandling = DateParseHandling.None, MaxDepth = MaxDepth })
                reportJson = (JObject)JToken.ReadFrom(reader);
            // RC-SHR-03: strip local session fields and drawing tokens/paths even though ReportJson uses NullValueHandling.Include.
            reportJson["source"] = copy.Source == null ? (JToken)JValue.CreateNull() : new JObject { ["acad_year"] = copy.Source.AcadYear };
            if (reportJson["documents"] is JArray docArray)
                foreach (var item in docArray.OfType<JObject>())
                {
                    item.Remove("token");
                    item.Remove("path");
                }

            var envelope = new JObject
            {
                ["format"] = Format,
                ["format_version"] = FormatVersion,
                ["product"] = Product,
                ["exported_utc"] = ReportJson.FormatUtc(utcNow),
                ["shared_by"] = maskedBy,
                ["shared_note"] = maskedNote,
                ["report"] = reportJson
            };
            var bytes = new UTF8Encoding(false).GetBytes(envelope.ToString(Formatting.Indented, Array.Empty<JsonConverter>()));
            if (bytes.LongLength > MaxBytes)
                return new ReportExportResult { Error = ReportShareError.TooLarge, Detail = "shared report exceeds 2 MiB." };

            return new ReportExportResult
            {
                Bytes = bytes,
                SuggestedFileName = FileName(copy.Summary, utcNow.ToLocalTime()),
                Error = ReportShareError.None
            };
        }

        /// <summary>Checks file size before reading (RC-SEC-01), then parses and validates the package.</summary>
        public static ReportImportResult Read(string path, DateTime utcNow)
        {
            if (string.IsNullOrWhiteSpace(path)) return Fail(ReportShareError.ReadFailed);
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    if (stream.CanSeek && stream.Length > MaxBytes) return Fail(ReportShareError.TooLarge);
                    using (var buffer = new MemoryStream())
                    {
                        var chunk = new byte[16384];
                        long total = 0;
                        int read;
                        while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
                        {
                            total += read;
                            if (total > MaxBytes) return Fail(ReportShareError.TooLarge);
                            buffer.Write(chunk, 0, read);
                        }
                        return Parse(buffer.ToArray(), utcNow);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException
                || ex is ArgumentException || ex is NotSupportedException)
            {
                return Fail(ReportShareError.ReadFailed, ex.Message);
            }
        }

        /// <summary>Checks a file's bytes and returns the report to store (RC-SEC-01..03, RC-SHR-05).</summary>
        public static ReportImportResult Parse(byte[] bytes, DateTime utcNow)
        {
            if (bytes == null) return Fail(ReportShareError.InvalidFormat);
            if (bytes.LongLength > MaxBytes) return Fail(ReportShareError.TooLarge);
            JObject root;
            try
            {
                var start = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
                var text = new UTF8Encoding(false, true).GetString(bytes, start, bytes.Length - start);
                using (var reader = new JsonTextReader(new StringReader(text))
                    { DateParseHandling = DateParseHandling.None, MaxDepth = MaxDepth })
                {
                    if (!(JToken.ReadFrom(reader) is JObject obj)) return Fail(ReportShareError.InvalidFormat);
                    while (reader.Read())
                        if (reader.TokenType != JsonToken.Comment) return Fail(ReportShareError.InvalidFormat);
                    root = obj;
                }
            }
            catch (Exception ex) when (ex is JsonException || ex is DecoderFallbackException || ex is ArgumentException)
            {
                return Fail(ReportShareError.InvalidFormat);
            }

            if (Str(root, "format") != Format) return Fail(ReportShareError.InvalidFormat);
            var version = Version(root["format_version"]);
            if (version == null || version < 1) return Fail(ReportShareError.InvalidFormat);
            if (version > FormatVersion) return Fail(ReportShareError.NewerVersion);
            var product = Str(root, "product");
            if (product == null || !Hosts.TryGetValue(product, out var host)) return Fail(ReportShareError.InvalidFormat);
            if (product != Product) return new ReportImportResult { Error = ReportShareError.WrongProduct, SourceHost = host };
            if (!(root["report"] is JObject reportJson)) return Fail(ReportShareError.InvalidFormat);
            var schema = Version(reportJson["schema_version"]);
            if (schema == null || schema < 1) return Fail(ReportShareError.InvalidFormat);
            if (schema > ReportJson.SchemaVersion) return Fail(ReportShareError.NewerVersion);
            if (!IsOptionalString(root["shared_by"]) || !IsOptionalString(root["shared_note"]) || !IsOptionalString(root["exported_utc"]))
                return Fail(ReportShareError.InvalidFormat);

            AgentReport report;
            try
            {
                if (!ReportJson.TryDeserialize(reportJson.ToString(Formatting.None, Array.Empty<JsonConverter>()), out report, out _) || report == null)
                    return Fail(ReportShareError.InvalidFormat);
            }
            catch (Exception ex) when (ex is JsonException || ex is InvalidCastException || ex is FormatException)
            {
                return Fail(ReportShareError.InvalidFormat);
            }

            var sharedBy = Str(root, "shared_by");
            var sharedNote = Str(root, "shared_note");
            var invalid = Validate(report, sharedBy, sharedNote);
            if (invalid != null) return Fail(ReportShareError.Invalid, invalid);

            report.Documents = report.Documents ?? new List<ReportDocument>();
            report.Links = report.Links ?? new List<ReportLink>();
            foreach (var link in report.Links) link.Entities = link.Entities ?? new List<ReportEntity>();
            // Whatever the file says, an imported report carries no session token, drawing path or local call provenance.
            foreach (var document in report.Documents)
            {
                document.Token = null;
                document.Path = null;
                document.MatchName = string.IsNullOrWhiteSpace(document.MatchName) ? ReportMatchName.Normalize(document.Title) : document.MatchName.Trim();
            }
            report.Changes = null;
            report.Source = report.Source == null || report.Source.AcadYear <= 0 ? null : new ReportSource { AcadYear = report.Source.AcadYear };
            report.Share = new ReportShare
            {
                SourceProduct = product,
                SourceReportId = report.ReportId,
                SharedBy = Clean(sharedBy),
                SharedNote = Clean(sharedNote),
                ExportedUtc = Str(root, "exported_utc"),
                ImportedUtc = ReportJson.FormatUtc(utcNow)
            };
            return new ReportImportResult { Report = report };
        }

        /// <summary>
        /// The limits both export and import check (RC-SEC-03): the report tool's own limits, the sharing fields, and
        /// that every link points at a document of the report with valid hex handles. Null when the report passes.
        /// </summary>
        public static string Validate(AgentReport report, string sharedBy, string sharedNote)
        {
            if (report == null) return "report is missing.";
            if (report.ReportId == null || report.ReportId.Length != 32 || !report.ReportId.All(IsAsciiHex))
                return "report_id must be 32 hexadecimal characters.";
            var basic = ReportLimits.Validate(report.TaskId, report.Outcome, report.Summary, report.Body);
            if (basic != null) return basic;
            if (string.IsNullOrWhiteSpace(report.CreatedUtc)) return "created_utc is required.";
            if (sharedBy != null && (sharedBy.Length > SharedByLength || !IsSingleLine(sharedBy)))
                return "shared_by must be one line of at most 80 characters.";
            if (sharedNote != null && sharedNote.Length > SharedNoteLength) return "shared_note must not exceed 500 characters.";

            var documents = report.Documents ?? new List<ReportDocument>();
            if (documents.Count > MaxDocuments) return "a report must not name more than 32 documents.";
            var refs = new HashSet<string>(StringComparer.Ordinal);
            foreach (var document in documents)
            {
                if (document == null || string.IsNullOrEmpty(document.Ref) || !refs.Add(document.Ref))
                    return "every document needs a unique ref.";
                if (document.Title != null && (document.Title.Length > 260 || !IsSingleLine(document.Title)))
                    return "document title must be one line of at most 260 characters.";
                if (document.MatchName != null && (document.MatchName.Length > 260 || !IsSingleLine(document.MatchName)))
                    return "document match_name must be one line of at most 260 characters.";
            }

            var links = report.Links ?? new List<ReportLink>();
            if (links.Count > ReportLimits.Links) return "a report must not have more than 300 links.";
            var total = 0;
            foreach (var link in links)
            {
                if (link == null || link.Doc == null || !refs.Contains(link.Doc)) return "every link must point at a document of the report.";
                var entities = link.Entities ?? new List<ReportEntity>();
                if (entities.Count > ReportLimits.IdsPerLink) return "a link must not have more than 500 entities.";
                total += entities.Count;
                if (total > ReportLimits.TotalIds) return "a report must not link more than 2000 entities.";
                foreach (var entity in entities)
                    if (entity == null || !ReportEntityMatch.IsValidHandle(entity.Handle)) return "every linked entity needs a valid hex handle.";
            }
            return null;
        }

        /// <summary><c>yyyy-MM-dd_&lt;slug&gt;.bwreport</c>, masked and safe as a Windows file name (RC-SHR-02, RC-SHR-03).</summary>
        public static string FileName(string summary, DateTime localDate)
        {
            var masked = SecretMasker.Mask(summary ?? "");
            var invalid = new HashSet<char>(Path.GetInvalidFileNameChars());
            var builder = new StringBuilder();
            foreach (var c in masked)
                builder.Append(invalid.Contains(c) || char.IsControl(c) ? ' ' : c);
            var slug = string.Join(" ", builder.ToString().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries));
            if (slug.Length > 60)
                slug = slug.Substring(0, char.IsHighSurrogate(slug[59]) ? 59 : 60);
            slug = slug.Trim(' ', '.');
            var stem = slug.Split('.')[0].Trim();
            if (slug.Length == 0 || ReservedNames.Contains(stem)) slug = "agent-report";
            return localDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "_" + slug + Extension;
        }

        private static bool IsAsciiHex(char c) =>
            (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');

        private static bool IsSingleLine(string value)
        {
            for (var i = 0; i < value.Length; i++)
            {
                var c = value[i];
                if (char.IsControl(c) || c == '\u2028' || c == '\u2029' || char.GetUnicodeCategory(c) == UnicodeCategory.Format)
                    return false;
            }
            return true;
        }

        private static string Clean(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

        private static string Str(JObject obj, string key) =>
            obj[key] is JValue value && value.Type == JTokenType.String ? (string)value : null;

        private static bool IsOptionalString(JToken token) =>
            token == null || token.Type == JTokenType.Null || token.Type == JTokenType.String;

        private static long? Version(JToken token)
        {
            if (token == null || token.Type != JTokenType.Integer) return null;
            var text = token.ToString(Formatting.None, Array.Empty<JsonConverter>());
            if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)) return number;
            return text.StartsWith("-", StringComparison.Ordinal) ? 0 : long.MaxValue;
        }

        private static ReportImportResult Fail(ReportShareError error, string detail = null) =>
            new ReportImportResult { Error = error, Detail = detail };
    }
}
