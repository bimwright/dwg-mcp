using Bimwright.Dwg.Plugin;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Bimwright.Dwg.Tests
{
    public class SecretMaskerTests
    {
        [Fact]
        public void Mask_HidesKnownSecretPatterns()
        {
            var masked = SecretMasker.Mask("auth_token=abc123 password: hunter2 Bearer token-value");

            Assert.DoesNotContain("abc123", masked);
            Assert.DoesNotContain("hunter2", masked);
            Assert.DoesNotContain("token-value", masked);
            Assert.Contains("<secret>", masked);
        }

        [Theory]
        [InlineData("PRIVATE KEY")]
        [InlineData("RSA PRIVATE KEY")]
        [InlineData("EC PRIVATE KEY")]
        [InlineData("OPENSSH PRIVATE KEY")]
        [InlineData("ENCRYPTED PRIVATE KEY")]
        public void Mask_masks_entire_multiline_pem_private_key_block(string label)
        {
            var input =
                $"prefix\n-----BEGIN {label}-----\n" +
                "MIIEvQIBADANBgkqhkiG9w0BAQEFAASCBKcwggSjAgEAAoIBAQC7synthetic1\n" +
                "SecondBase64BodyLineOfPrivateKeyData+/==\n" +
                $"-----END {label}-----\nsuffix";

            var masked = SecretMasker.Mask(input);

            Assert.Equal("prefix\n<secret>\nsuffix", masked);
            Assert.DoesNotContain("MIIEvQIBADANBgkqhkiG9w0BAQEFAASCBKcwggSjAgEAAoIBAQC7synthetic1", masked);
            Assert.DoesNotContain("SecondBase64BodyLineOfPrivateKeyData", masked);
            Assert.DoesNotContain("END " + label, masked);
            Assert.Equal(masked, SecretMasker.Mask(masked));
        }

        [Fact]
        public void Mask_masks_escaped_json_and_truncated_pem_private_key_blocks()
        {
            var jsonPem = JsonConvert.SerializeObject(new
            {
                key = "-----BEGIN RSA PRIVATE KEY-----\nMIIEpAIBAAKCAQEA0Z3VS5synthetic\n-----END RSA PRIVATE KEY-----",
                ok = true
            });
            var maskedJson = SecretMasker.Mask(jsonPem);
            Assert.DoesNotContain("MIIEpAIBAAKCAQEA0Z3VS5synthetic", maskedJson);
            var parsed = JObject.Parse(maskedJson);
            Assert.Equal("<secret>", parsed.Value<string>("key"));
            Assert.True(parsed.Value<bool>("ok"));

            var truncated =
                "Error reading key:\n-----BEGIN RSA PRIVATE KEY-----\n" +
                "Proc-Type: 4,ENCRYPTED\n" +
                "MIIEpAIBAAKCAQEA0Z3VS5syntheticLine1\n" +
                "SecondSyntheticBase64Line+/==\n" +
                "Next normal diagnostic line";
            var maskedTruncated = SecretMasker.Mask(truncated);
            Assert.DoesNotContain("MIIEpAIBAAKCAQEA0Z3VS5syntheticLine1", maskedTruncated);
            Assert.DoesNotContain("SecondSyntheticBase64Line", maskedTruncated);
            Assert.Contains("Error reading key:\n<secret>\nNext normal diagnostic line", maskedTruncated);
        }

        [Theory]
        [InlineData("{\"password\":\"abc123def456\"}", "{\"password\":\"<secret>\"}")]
        [InlineData("{\\\"password\\\":\\\"abc123def456\\\"}", "{\\\"password\\\":\\\"<secret>\\\"}")]
        [InlineData("password=synthetic-pass-123", "password=<secret>")]
        [InlineData("password: synthetic-pass-123", "password: <secret>")]
        [InlineData("https://example.test/v1?password=synthetic123&format=json",
            "https://example.test/v1?password=<secret>&format=json")]
        public void Mask_masks_json_escaped_and_unquoted_passwords(string input, string expected)
        {
            Assert.Equal(expected, SecretMasker.Mask(input));
        }

        [Theory]
        [InlineData("var password = GetPassword();")]
        [InlineData("if (password == expected) return;")]
        public void Mask_leaves_spaced_code_assignments_unchanged(string input)
        {
            Assert.Equal(input, SecretMasker.Mask(input));
        }
    }
}
