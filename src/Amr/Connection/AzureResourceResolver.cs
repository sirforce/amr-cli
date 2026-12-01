using Azure;
using Azure.Core;
using Azure.ResourceManager;
using Azure.ResourceManager.Redis;
using Azure.ResourceManager.RedisEnterprise;
using Azure.ResourceManager.RedisEnterprise.Models;
using Azure.ResourceManager.Resources;

namespace Amr.Connection;

/// <summary>What Azure Resource Manager reports about a cache.</summary>
public sealed record AzureCacheInfo(
    string Name,
    string Kind,
    string ResourceGroup,
    string Subscription,
    string Location,
    string Host,
    int Port,
    bool Tls,
    bool? AccessKeysEnabled,
    string? ClusteringPolicy,
    string? Sku,
    ResourceIdentifier Id);

/// <summary>
/// Looks up Azure Managed Redis (Microsoft.Cache/redisEnterprise) and Azure Cache for Redis
/// (Microsoft.Cache/redis) resources with the signed-in Entra identity, so users can connect by
/// resource name and, when access keys are enabled, without copying keys around.
/// </summary>
public sealed class AzureResourceResolver(TokenCredential credential)
{
    public const string ManagedRedisKind = "Azure Managed Redis";
    public const string CacheForRedisKind = "Azure Cache for Redis";

    private readonly ArmClient _arm = new(credential);

    public async Task<AzureCacheInfo> ResolveAsync(AzureResourceRef r, CancellationToken ct)
    {
        await foreach (var cache in ListAsync(r.Subscription, r.ResourceGroup, r.Database, ct).ConfigureAwait(false))
        {
            if (string.Equals(cache.Name, r.Name, StringComparison.OrdinalIgnoreCase))
            {
                return cache;
            }
        }

        var scope = r.ResourceGroup is not null ? $"resource group '{r.ResourceGroup}'"
            : r.Subscription is not null ? $"subscription '{r.Subscription}'"
            : "any subscription you can access";
        throw new AmrException($"No Azure Managed Redis or Azure Cache for Redis named '{r.Name}' was found in {scope}.", ExitCodes.Connection);
    }

    public async IAsyncEnumerable<AzureCacheInfo> ListAsync(
        string? subscription,
        string? resourceGroup,
        string? database,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var sub in SubscriptionsAsync(subscription, ct).ConfigureAwait(false))
        {
            var subId = sub.Data.SubscriptionId;

            await foreach (var cluster in sub.GetRedisEnterpriseClustersAsync(ct).ConfigureAwait(false))
            {
                if (resourceGroup is not null && !string.Equals(cluster.Id.ResourceGroupName, resourceGroup, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                yield return await DescribeManagedAsync(cluster, subId, database, ct).ConfigureAwait(false);
            }

            await foreach (var cache in sub.GetAllRedisAsync(ct).ConfigureAwait(false))
            {
                if (resourceGroup is not null && !string.Equals(cache.Id.ResourceGroupName, resourceGroup, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var d = cache.Data;
                var nonTls = d.EnableNonSslPort == true && d.SslPort is null;
                yield return new AzureCacheInfo(
                    d.Name, CacheForRedisKind, cache.Id.ResourceGroupName ?? "", subId, d.Location.DisplayName ?? d.Location.Name,
                    d.HostName, nonTls ? d.Port ?? 6379 : d.SslPort ?? 6380, !nonTls,
                    d.IsAccessKeyAuthenticationDisabled is { } disabled ? !disabled : null,
                    null, d.Sku?.Name.ToString(), cache.Id);
            }
        }
    }

    /// <summary>Fetches the primary access key (requires permission to list keys, e.g. Contributor).</summary>
    public async Task<string> GetAccessKeyAsync(AzureCacheInfo cache, string? database, CancellationToken ct)
    {
        try
        {
            if (cache.Kind == ManagedRedisKind)
            {
                var db = _arm.GetRedisEnterpriseDatabaseResource(
                    RedisEnterpriseDatabaseResource.CreateResourceIdentifier(cache.Subscription, cache.ResourceGroup, cache.Name, database ?? "default"));
                var keys = await db.GetKeysAsync(ct).ConfigureAwait(false);
                return keys.Value.PrimaryKey;
            }

            var redis = _arm.GetRedisResource(cache.Id);
            var classic = await redis.GetKeysAsync(ct).ConfigureAwait(false);
            return classic.Value.PrimaryKey;
        }
        catch (RequestFailedException ex)
        {
            var hint = cache.AccessKeysEnabled == false
                ? " Access keys are disabled on this cache; use --auth entra instead."
                : " Your identity may lack permission to list keys (Microsoft.Cache/*/listKeys/action).";
            throw new AmrException($"Could not retrieve the access key for '{cache.Name}': {ex.ErrorCode ?? ex.Status.ToString(System.Globalization.CultureInfo.InvariantCulture)}.{hint}", ExitCodes.Connection, ex);
        }
    }

    private async IAsyncEnumerable<SubscriptionResource> SubscriptionsAsync(
        string? subscription,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        if (subscription is not null)
        {
            if (Guid.TryParse(subscription, out _))
            {
                yield return await _arm.GetSubscriptionResource(SubscriptionResource.CreateResourceIdentifier(subscription))
                    .GetAsync(ct).ConfigureAwait(false);
                yield break;
            }

            // Allow subscription display names too.
            await foreach (var s in _arm.GetSubscriptions().GetAllAsync(ct).ConfigureAwait(false))
            {
                if (string.Equals(s.Data.DisplayName, subscription, StringComparison.OrdinalIgnoreCase))
                {
                    yield return s;
                    yield break;
                }
            }

            throw new AmrException($"Subscription '{subscription}' was not found or is not accessible.", ExitCodes.Connection);
        }

        await foreach (var s in _arm.GetSubscriptions().GetAllAsync(ct).ConfigureAwait(false))
        {
            yield return s;
        }
    }

    private static async Task<AzureCacheInfo> DescribeManagedAsync(
        RedisEnterpriseClusterResource cluster, string subscription, string? database, CancellationToken ct)
    {
        var d = cluster.Data;
        int port = 10000;
        bool tls = true;
        bool? keysEnabled = null;
        string? policy = null;
        try
        {
            var db = await cluster.GetRedisEnterpriseDatabaseAsync(database ?? "default", ct).ConfigureAwait(false);
            port = db.Value.Data.Port ?? port;
            tls = db.Value.Data.ClientProtocol != RedisEnterpriseClientProtocol.PlainText;
            keysEnabled = db.Value.Data.AccessKeysAuthentication is { } a ? a == AccessKeysAuthentication.Enabled : null;
            policy = db.Value.Data.ClusteringPolicy?.ToString();
        }
        catch (RequestFailedException)
        {
            // Database details are optional for listing; fall back to the AMR defaults.
        }

        return new AzureCacheInfo(
            d.Name, ManagedRedisKind, cluster.Id.ResourceGroupName ?? "", subscription, d.Location.DisplayName ?? d.Location.Name,
            d.HostName, port, tls, keysEnabled, policy, d.Sku?.Name.ToString(), cluster.Id);
    }
}
