using System.Text.Json;
using System.Text.Json.Serialization;

namespace Amr.Config;

/// <summary>
/// A saved, named connection. Profiles never contain secrets: access keys and connection
/// strings are referenced by environment variable name, fetched from Azure, or prompted for.
/// </summary>
public sealed class ConnectionProfile
{
    public string? Host { get; set; }
    public int? Port { get; set; }
    public bool? Tls { get; set; }
    public AuthMode? Auth { get; set; }
    public EntraCredentialKind? Credential { get; set; }
    public string? TenantId { get; set; }
    public string? ClientId { get; set; }
    public string? ClientCertificatePath { get; set; }
    public string? User { get; set; }

    /// <summary>Name of an environment variable holding the access key.</summary>
    public string? AccessKeyEnv { get; set; }

    /// <summary>Whether the access key is stored in the OS credential store (see <c>amr profile set-key</c>).</summary>
    public bool? AccessKeyInKeychain { get; set; }

    /// <summary>Name of an environment variable holding the connection string.</summary>
    public string? ConnectionStringEnv { get; set; }

    public string? Subscription { get; set; }
    public string? ResourceGroup { get; set; }
    public string? Resource { get; set; }
    public string? AzureDatabase { get; set; }
    public int? Db { get; set; }
    public int? Resp { get; set; }
    public int? TimeoutSeconds { get; set; }
    public bool? ReadOnly { get; set; }
    public OutputFormat? Output { get; set; }
    public string? Description { get; set; }
}

public sealed class AmrConfig
{
    public string? DefaultProfile { get; set; }

    public Dictionary<string, ConnectionProfile> Profiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(AmrConfig))]
internal sealed partial class ConfigJsonContext : JsonSerializerContext;

public sealed class ProfileStore(string path)
{
    public static ProfileStore Default => new(AppPaths.ConfigFile);

    public string Path { get; } = path;

    public AmrConfig Load()
    {
        if (!File.Exists(Path))
        {
            return new AmrConfig();
        }

        try
        {
            var config = JsonSerializer.Deserialize(File.ReadAllText(Path), ConfigJsonContext.Default.AmrConfig) ?? new AmrConfig();
            // Re-wrap so lookups stay case-insensitive after deserialization.
            config.Profiles = new Dictionary<string, ConnectionProfile>(config.Profiles, StringComparer.OrdinalIgnoreCase);
            return config;
        }
        catch (JsonException ex)
        {
            throw new AmrException($"Could not read config file '{Path}': {ex.Message}", ExitCodes.Usage);
        }
    }

    public void Save(AmrConfig config)
    {
        SecureFile.WriteAllText(Path, JsonSerializer.Serialize(config, ConfigJsonContext.Default.AmrConfig) + Environment.NewLine);
    }

    public ConnectionProfile? Find(string name) => Load().Profiles.GetValueOrDefault(name);
}
