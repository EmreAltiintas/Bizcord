using Microsoft.Extensions.Logging;

namespace Bizcord.ApiGateway.Vault;

public static class VaultConfigurationExtensions
{
    /// <summary>
    /// Reads the JWT signing key from Vault and exposes it as <c>AuthenticationProviderKey</c>.
    /// The token comes from <c>VAULT_TOKEN</c>, or from the file named by <c>VAULT_TOKEN_FILE</c>.
    /// </summary>
    public static ConfigurationManager AddVaultSecrets(this ConfigurationManager configuration)
    {
        var options = configuration.GetSection(VaultOptions.SectionName).Get<VaultOptions>() ?? new VaultOptions();
        if (!options.Enabled)
        {
            return configuration;
        }

        var address = configuration["VAULT_ADDR"]
            ?? throw new InvalidOperationException("VAULT_ADDR is required to read secrets from Vault.");
        var token = configuration["VAULT_TOKEN"];
        var tokenFile = configuration["VAULT_TOKEN_FILE"];
        if (string.IsNullOrWhiteSpace(token) && !string.IsNullOrWhiteSpace(tokenFile))
        {
            token = File.ReadAllText(tokenFile).Trim();
        }

        if (string.IsNullOrWhiteSpace(token))
        {
            throw new InvalidOperationException("VAULT_TOKEN or VAULT_TOKEN_FILE is required to read secrets from Vault.");
        }

        using var http = new HttpClient
        {
            BaseAddress = new Uri(address.TrimEnd('/') + "/"),
            Timeout = options.Timeout
        };

        var value = new VaultSecretClient(http, token, options).GetSecretAsync().GetAwaiter().GetResult();
        configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["AuthenticationProviderKey"] = value });

        using var loggerFactory = LoggerFactory.Create(logging => logging.AddConsole());
        loggerFactory.CreateLogger("Vault").LogInformation(
            "Loaded AuthenticationProviderKey from Vault path {SecretPath}", options.SecretPath);

        return configuration;
    }
}
