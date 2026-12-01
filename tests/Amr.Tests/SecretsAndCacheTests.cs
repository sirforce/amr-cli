using Amr.Config;
using Amr.Connection;
using Amr.Security;
using Azure.Core;

namespace Amr.Tests;

public sealed class KeychainResolutionTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("amr-keys-").FullName;
    private readonly Dictionary<string, string> _env = [];
    private readonly FakeSecretStore _secrets = new();

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private ProfileStore Store => new(Path.Combine(_dir, "config.json"));

    private ConnectionSettings Resolve(CliConnectionOptions o) =>
        new SettingsResolver(n => _env.GetValueOrDefault(n), Store, _secrets).Resolve(o);

    private void SaveProfile(ConnectionProfile p) => Store.Save(new AmrConfig { Profiles = { ["prod"] = p } });

    [Fact]
    public void Keychain_key_is_used_and_selects_key_auth()
    {
        SaveProfile(new ConnectionProfile { Host = "prod.eastus.redis.azure.net", AccessKeyInKeychain = true });
        _secrets.Set(SecretNames.ProfileAccessKey("prod"), "from-keychain");

        var s = Resolve(new() { Profile = "prod" });
        Assert.Equal((AuthMode.Key, "from-keychain"), (s.Auth, s.AccessKey));
    }

    [Fact]
    public void Command_line_and_environment_keys_win_over_keychain()
    {
        SaveProfile(new ConnectionProfile { Host = "h.redis.azure.net", AccessKeyInKeychain = true });
        _secrets.Set(SecretNames.ProfileAccessKey("prod"), "from-keychain");

        Assert.Equal("cli", Resolve(new() { Profile = "prod", AccessKey = "cli" }).AccessKey);
        _env["AMR_ACCESS_KEY"] = "env";
        Assert.Equal("env", Resolve(new() { Profile = "prod" }).AccessKey);
        Assert.Equal(0, _secrets.Reads);
    }

    [Fact]
    public void Keychain_is_not_read_when_entra_is_requested()
    {
        SaveProfile(new ConnectionProfile { Host = "h.redis.azure.net", AccessKeyInKeychain = true });
        var s = Resolve(new() { Profile = "prod", Auth = AuthMode.Entra });
        Assert.Equal(AuthMode.Entra, s.Auth);
        Assert.Equal(0, _secrets.Reads);
    }

    [Fact]
    public void Missing_keychain_entry_explains_how_to_fix()
    {
        SaveProfile(new ConnectionProfile { Host = "h.redis.azure.net", AccessKeyInKeychain = true });
        var ex = Assert.Throws<AmrException>(() => Resolve(new() { Profile = "prod" }));
        Assert.Contains("amr profile set-key prod", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Ask_key_skips_keychain()
    {
        SaveProfile(new ConnectionProfile { Host = "h.redis.azure.net", AccessKeyInKeychain = true });
        var s = Resolve(new() { Profile = "prod", AskKey = true });
        Assert.Equal(AuthMode.Key, s.Auth);
        Assert.Null(s.AccessKey);
        Assert.Equal(0, _secrets.Reads);
    }

    [Fact]
    public void Secret_names_are_case_insensitive_per_profile() =>
        Assert.Equal(SecretNames.ProfileAccessKey("Prod"), SecretNames.ProfileAccessKey("prod"));

    /// <summary>Writes to the real OS credential store; opt in with AMR_TEST_KEYCHAIN=1.</summary>
    [Fact]
    public void Os_secret_store_round_trips()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("AMR_TEST_KEYCHAIN") == "1", "Set AMR_TEST_KEYCHAIN=1 to test the real OS credential store.");
        var name = $"amr-test:{Guid.NewGuid():N}";
        var store = OsSecretStore.Instance;
        try
        {
            store.Set(name, "s3cret ✓");
            Assert.Equal("s3cret ✓", store.Get(name));
            store.Set(name, "rotated");
            Assert.Equal("rotated", store.Get(name));
        }
        finally
        {
            Assert.True(store.Remove(name));
        }

        Assert.Null(store.Get(name));
        Assert.False(store.Remove(name));
    }
}

public sealed class ResourceCacheTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("amr-cache-").FullName;
    private readonly ManualTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private ResourceCache Cache => new(Path.Combine(_dir, "cache.json"), _time);

    private static readonly AzureResourceRef Ref = new("MyCache", "rg", null, null);

    private static AzureCacheInfo Info(string host = "mycache.eastus.redis.azure.net") => new(
        "mycache", AzureResourceResolver.ManagedRedisKind, "rg", "00000000-0000-0000-0000-000000000001", "East US",
        host, 10000, true, false, "OSSCluster", "Balanced_B1",
        new ResourceIdentifier("/subscriptions/00000000-0000-0000-0000-000000000001/resourceGroups/rg/providers/Microsoft.Cache/redisEnterprise/mycache"));

    [Fact]
    public void Round_trips_entries_including_resource_id()
    {
        Cache.Put(Ref, Info());
        var hit = Cache.Get(Ref);
        Assert.NotNull(hit);
        Assert.Equal(Info().Host, hit.Host);
        Assert.Equal(Info().Id, hit.Id);
        Assert.Equal(false, hit.AccessKeysEnabled);
    }

    [Fact]
    public void Lookups_are_case_insensitive() =>
        Assert.Equal(ResourceCache.KeyFor(Ref), ResourceCache.KeyFor(Ref with { Name = "mycache", ResourceGroup = "RG" }));

    [Fact]
    public void Different_scopes_do_not_collide()
    {
        Cache.Put(Ref, Info());
        Assert.Null(Cache.Get(Ref with { ResourceGroup = "other" }));
        Assert.Null(Cache.Get(Ref with { Database = "db2" }));
    }

    [Fact]
    public void Entries_expire()
    {
        Cache.Put(Ref, Info());
        _time.Now += ResourceCache.DefaultMaxAge - TimeSpan.FromMinutes(1);
        Assert.NotNull(Cache.Get(Ref));
        _time.Now += TimeSpan.FromMinutes(2);
        Assert.Null(Cache.Get(Ref));
    }

    [Fact]
    public void Remove_and_clear()
    {
        Cache.Put(Ref, Info());
        Assert.True(Cache.Remove(Ref));
        Assert.False(Cache.Remove(Ref));
        Cache.Put(Ref, Info());
        Cache.Clear();
        Assert.Null(Cache.Get(Ref));
    }

    [Fact]
    public void Corrupt_cache_is_ignored()
    {
        File.WriteAllText(Cache.Path, "{ not json");
        Assert.Null(Cache.Get(Ref));
        Cache.Put(Ref, Info());
        Assert.NotNull(Cache.Get(Ref));
    }

    [Fact]
    public void Cache_never_contains_secrets()
    {
        Cache.Put(Ref, Info());
        var json = File.ReadAllText(Cache.Path);
        Assert.DoesNotContain("key", json.Replace("accessKeysEnabled", "", StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase);
    }
}
