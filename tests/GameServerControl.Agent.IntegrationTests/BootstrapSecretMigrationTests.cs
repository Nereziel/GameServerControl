using System.Text.Json.Nodes;
using GameServerControl.Agent.Auth;
using GameServerControl.Agent.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GameServerControl.Agent.IntegrationTests;

public sealed class BootstrapSecretMigrationTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Generating_bootstrap_token_preserves_nested_relay_credentials(bool existingSettings)
    {
        var root = Path.Combine(Path.GetTempPath(), "gsc-bootstrap-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            const string relayToken = "synthetic-relay-credential-0123456789";
            const string certPassword = "synthetic-certificate-password";
            var settingsPath = Path.Combine(root, "appsettings.json");
            var configFile = existingSettings ? settingsPath : settingsPath + ".example";
            File.WriteAllText(configFile, new JsonObject
            {
                ["agent"] = new JsonObject
                {
                    ["apiToken"] = "REPLACE_WITH_32_CHARS+",
                    ["CertPassword"] = certPassword,
                    ["PublicRelay"] = new JsonObject { ["ApiToken"] = relayToken }
                }
            }.ToJsonString());

            var config = new ConfigurationBuilder().SetBasePath(root)
                .AddJsonFile("appsettings.json", optional: true, reloadOnChange: false)
                .Build();
            Assert.True(FirstRunTokenGenerator.EnsureToken(config, root, NullLogger.Instance, out var token));
            Assert.True(token.Length >= 32);
            Assert.Equal(token, config["Agent:ApiToken"]);

            var protector = new SecretProtector(root);
            foreach (var path in new[] { settingsPath, settingsPath + ".bak" })
            {
                var text = File.ReadAllText(path);
                Assert.DoesNotContain(relayToken, text);
                Assert.DoesNotContain(certPassword, text);
                Assert.DoesNotContain(token, text);
                var agent = JsonNode.Parse(text)!["agent"]!;
                Assert.Equal(relayToken, protector.Unprotect(agent["PublicRelay"]!["ApiToken"]!.GetValue<string>()));
                Assert.Equal(certPassword, protector.Unprotect(agent["CertPassword"]!.GetValue<string>()));
            }
            var persisted = JsonNode.Parse(File.ReadAllText(settingsPath))!["agent"]!["apiToken"]!.GetValue<string>();
            Assert.Equal(token, protector.Unprotect(persisted));
            var restarted = new ConfigurationBuilder().SetBasePath(root)
                .AddJsonFile("appsettings.json", optional: false, reloadOnChange: false)
                .Build();
            Assert.False(FirstRunTokenGenerator.EnsureToken(restarted, root, NullLogger.Instance, out var sameToken));
            Assert.Equal(token, sameToken);
            Assert.Equal(relayToken, restarted["Agent:PublicRelay:ApiToken"]);
        }
        finally { Directory.Delete(root, true); }
    }
}
