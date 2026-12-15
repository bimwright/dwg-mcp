using System.Linq;
using System.Text.RegularExpressions;

namespace Bimwright.Dwg.Server.Bake
{
    /// <summary>
    /// Q9 / 9.2: saved code module source must not carry credentials. Ported from rvt-mcp
    /// CodeModuleStore.CheckPersistence and its SecretMasker patterns, which keep ordinary identifiers such as
    /// <c>var token = cancellationToken;</c> and long API names storable. Matching text is refused, never
    /// rewritten, so a stored helper is exactly what the user submitted. User skills have no such check (as rvt-mcp).
    /// </summary>
    internal static class SourcePersistencePolicy
    {
        private static readonly Regex[] CredentialPatterns =
        {
            new Regex(@"sk-[A-Za-z0-9_\-]{10,}", RegexOptions.CultureInvariant),
            new Regex(@"\b(?:AKIA|ASIA)[0-9A-Z]{16}\b", RegexOptions.CultureInvariant),
            new Regex(@"\b(?:gh[pousr]_[A-Za-z0-9_]{20,}|github_pat_[A-Za-z0-9_]{20,})\b", RegexOptions.CultureInvariant),
            new Regex(@"-----BEGIN (?:[A-Z0-9]+ )?PRIVATE KEY-----", RegexOptions.CultureInvariant),
            new Regex(@"(?i)bearer\s+[A-Za-z0-9_\-\.=]+", RegexOptions.CultureInvariant),
            new Regex(@"(?i)""authorization""\s*:\s*""[^""]+""", RegexOptions.CultureInvariant),
            new Regex(@"(?i)""api[_\-]?key""\s*:\s*""[^""]+""", RegexOptions.CultureInvariant),
            new Regex(@"(?i)""password""\s*:\s*""[^""]+""", RegexOptions.CultureInvariant),
            new Regex(@"(?i)""(?:auth_token|token|access_token|refresh_token|secret|client_secret)""\s*:\s*""(?:\\.|[^""\\\r\n])+""", RegexOptions.CultureInvariant),
            new Regex(@"(?i)\\""(?:auth_token|token|access_token|refresh_token|secret|client_secret)\\""\s*:\s*\\""(?:\\[^""\r\n]|[^""\\\r\n])+\\""", RegexOptions.CultureInvariant),
            new Regex(@"(?i)\b(?:auth_token|access_token|refresh_token|client_secret|api_key)\b(?::(?!:)[ \t]*|=(?!=))[^\s,&;'""()\[\]{}<>\\]+", RegexOptions.CultureInvariant),
        };

        private static readonly Regex CredentialAssignment = new Regex(
            @"(?i)\b(?:password|api_?key|access_?token|client_?secret|authorization)\b\s*=\s*@?""[^""]+""", RegexOptions.CultureInvariant);

        internal static bool IsStorable(string text)
        {
            if (string.IsNullOrEmpty(text)) return true;
            var policyText = text.Replace("\\\"", "\"").Replace("\"\"", "\"");
            return !CredentialPatterns.Any(pattern => pattern.IsMatch(policyText)) && !CredentialAssignment.IsMatch(text);
        }
    }
}
