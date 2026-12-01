using System.Text.Json.Serialization;

namespace Amr.Config;

/// <summary>How amr authenticates to Redis.</summary>
public enum AuthMode
{
    /// <summary>Pick automatically: connection string, then access key, then Entra ID for Azure hosts.</summary>
    [JsonStringEnumMemberName("auto")] Auto,

    /// <summary>Microsoft Entra ID (OAuth token as the Redis password).</summary>
    [JsonStringEnumMemberName("entra")] Entra,

    /// <summary>Access key (Redis password), optionally with an ACL user.</summary>
    [JsonStringEnumMemberName("key")] Key,

    /// <summary>A full StackExchange.Redis connection string or redis:// URI.</summary>
    [JsonStringEnumMemberName("connection-string")] ConnectionString,

    /// <summary>No authentication (local / development servers).</summary>
    [JsonStringEnumMemberName("none")] None,
}

/// <summary>Which Microsoft Entra ID credential to use when <see cref="AuthMode.Entra"/> is selected.</summary>
public enum EntraCredentialKind
{
    /// <summary>Developer sign-in: Azure CLI, then Azure Developer CLI, then interactive browser.</summary>
    [JsonStringEnumMemberName("auto")] Auto,

    /// <summary>The Azure SDK DefaultAzureCredential chain (env, workload identity, managed identity, dev tools).</summary>
    [JsonStringEnumMemberName("default")] Default,

    [JsonStringEnumMemberName("azure-cli")] AzureCli,
    [JsonStringEnumMemberName("azd")] AzureDeveloperCli,
    [JsonStringEnumMemberName("powershell")] AzurePowerShell,
    [JsonStringEnumMemberName("browser")] Browser,
    [JsonStringEnumMemberName("device-code")] DeviceCode,
    [JsonStringEnumMemberName("managed-identity")] ManagedIdentity,
    [JsonStringEnumMemberName("service-principal")] ServicePrincipal,
    [JsonStringEnumMemberName("workload-identity")] WorkloadIdentity,
    [JsonStringEnumMemberName("environment")] Environment,
}

/// <summary>Output format for command results.</summary>
public enum OutputFormat
{
    /// <summary>Human-friendly text on a terminal, raw when stdout is redirected (like redis-cli).</summary>
    [JsonStringEnumMemberName("auto")] Auto,

    /// <summary>redis-cli style typed output, e.g. <c>(integer) 1</c> and quoted strings.</summary>
    [JsonStringEnumMemberName("text")] Text,

    /// <summary>Bare values, one per line. Best for shell pipelines.</summary>
    [JsonStringEnumMemberName("raw")] Raw,

    /// <summary>One JSON document per command. Best for jq and other tools.</summary>
    [JsonStringEnumMemberName("json")] Json,
}
