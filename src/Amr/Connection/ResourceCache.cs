using System.Text.Json;
using System.Text.Json.Serialization;
using Amr.Config;
using Azure.Core;

namespace Amr.Connection;

/// <summary>A remembered Azure Resource Manager lookup (endpoint metadata only, never keys).</summary>
public sealed record CachedResource(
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
    string Id,
    DateTimeOffset ResolvedAt)
{
    public static CachedResource From(AzureCacheInfo i, DateTimeOffset now) => new(
        i.Name, i.Kind, i.ResourceGroup, i.Subscription, i.Location, i.Host, i.Port, i.Tls,
        i.AccessKeysEnabled, i.ClusteringPolicy, i.Sku, i.Id.ToString(), now);

    public AzureCacheInfo ToInfo() => new(
        Name, Kind, ResourceGroup, Subscription, Location, Host, Port, Tls, AccessKeysEnabled, ClusteringPolicy, Sku,
        new ResourceIdentifier(Id));
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Dictionary<string, CachedResource>))]
internal sealed partial class ResourceCacheJsonContext : JsonSerializerContext;

/// <summary>
/// Caches resource-name → endpoint lookups so <c>amr -R mycache</c> does not query every subscription on each run.
/// Entries expire after <see cref="DefaultMaxAge"/>, are bypassed with <c>--refresh</c>, and are dropped
/// automatically when connecting to a cached endpoint fails.
/// </summary>
public sealed class ResourceCache(string path, TimeProvider? time = null)
{
    public static readonly TimeSpan DefaultMaxAge = TimeSpan.FromDays(7);

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public static ResourceCache Default => new(System.IO.Path.Combine(AppPaths.StateDirectory, "azure-resources.json"));

    public string Path { get; } = path;

    public static string KeyFor(AzureResourceRef r) =>
        $"{r.Subscription ?? "*"}/{r.ResourceGroup ?? "*"}/{r.Name}/{r.Database ?? "default"}".ToLowerInvariant();

    public AzureCacheInfo? Get(AzureResourceRef r, TimeSpan? maxAge = null)
    {
        var entries = Load();
        return entries.TryGetValue(KeyFor(r), out var e) && _time.GetUtcNow() - e.ResolvedAt <= (maxAge ?? DefaultMaxAge)
            ? e.ToInfo()
            : null;
    }

    public void Put(AzureResourceRef r, AzureCacheInfo info)
    {
        var entries = Load();
        entries[KeyFor(r)] = CachedResource.From(info, _time.GetUtcNow());
        Save(entries);
    }

    public bool Remove(AzureResourceRef r)
    {
        var entries = Load();
        if (!entries.Remove(KeyFor(r)))
        {
            return false;
        }

        Save(entries);
        return true;
    }

    public void Clear()
    {
        if (File.Exists(Path))
        {
            File.Delete(Path);
        }
    }

    private Dictionary<string, CachedResource> Load()
    {
        try
        {
            return File.Exists(Path)
                ? JsonSerializer.Deserialize(File.ReadAllText(Path), ResourceCacheJsonContext.Default.DictionaryStringCachedResource) ?? []
                : [];
        }
        catch (Exception ex) when (ex is JsonException or IOException or UriFormatException)
        {
            return []; // A corrupt cache is never fatal; it is rebuilt on the next lookup.
        }
    }

    private void Save(Dictionary<string, CachedResource> entries)
    {
        try
        {
            SecureFile.WriteAllText(Path, JsonSerializer.Serialize(entries, ResourceCacheJsonContext.Default.DictionaryStringCachedResource));
        }
        catch (IOException)
        {
            // Caching is an optimization only.
        }
    }
}
