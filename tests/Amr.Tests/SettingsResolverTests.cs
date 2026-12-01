using Amr.Config;
using Amr.Connection;

namespace Amr.Tests;

public sealed class SettingsResolverTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("amr-tests-").FullName;
    private readonly Dictionary<string, string> _env = [];

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private ProfileStore Store => new(Path.Combine(_dir, "config.json"));

    private ConnectionSettings Resolve(CliConnectionOptions o) =>
        new SettingsResolver(name => _env.GetValueOrDefault(name), Store).Resolve(o);

    [Fact]
    public void Azure_managed_redis_defaults_to_tls_port_10000_and_entra()
    {
        var s = Resolve(new() { Host = "mycache.eastus.redis.azure.net" });
        Assert.Equal(10000, s.Port);
        Assert.True(s.Tls);
        Assert.Equal(AuthMode.Entra, s.Auth);
        Assert.Equal("mycache.eastus.redis.azure.net", s.DisplayName);
    }

    [Fact]
    public void Azure_cache_for_redis_defaults_to_tls_port_6380()
    {
        var s = Resolve(new() { Host = "legacy.redis.cache.windows.net" });
        Assert.Equal((6380, true, AuthMode.Entra), (s.Port, s.Tls, s.Auth));
    }

    [Fact]
    public void Local_host_defaults_to_plain_6379_without_auth()
    {
        var s = Resolve(new() { Host = "localhost" });
        Assert.Equal((6379, false, AuthMode.None), (s.Port, s.Tls, s.Auth));
    }

    [Fact]
    public void Host_port_suffix_is_honoured()
    {
        var s = Resolve(new() { Host = "localhost:6399" });
        Assert.Equal(("localhost", 6399), (s.Host, s.Port));
        Assert.Equal("localhost:6399", s.DisplayName);
    }

    [Fact]
    public void Access_key_selects_key_auth()
    {
        var s = Resolve(new() { Host = "mycache.eastus.redis.azure.net", AccessKey = "secret" });
        Assert.Equal(AuthMode.Key, s.Auth);
        Assert.Equal("secret", s.AccessKey);
    }

    [Theory]
    [InlineData("AMR_ACCESS_KEY")]
    [InlineData("REDISCLI_AUTH")]
    public void Access_key_from_environment(string variable)
    {
        _env[variable] = "from-env";
        var s = Resolve(new() { Host = "mycache.eastus.redis.azure.net" });
        Assert.Equal((AuthMode.Key, "from-env"), (s.Auth, s.AccessKey));
    }

    [Fact]
    public void Explicit_entra_ignores_access_key_in_environment()
    {
        _env["AMR_ACCESS_KEY"] = "from-env";
        var s = Resolve(new() { Host = "mycache.eastus.redis.azure.net", Auth = AuthMode.Entra });
        Assert.Equal(AuthMode.Entra, s.Auth);
        Assert.Null(s.AccessKey);
    }

    [Fact]
    public void Connection_string_passed_as_host_is_detected()
    {
        var s = Resolve(new() { Host = "mycache.eastus.redis.azure.net:10000,password=x,ssl=True" });
        Assert.Equal(AuthMode.ConnectionString, s.Auth);
        Assert.Null(s.Host);
        Assert.NotNull(s.ConnectionString);
    }

    [Fact]
    public void Resource_without_host_selects_entra()
    {
        var s = Resolve(new() { Resource = "mycache", ResourceGroup = "rg" });
        Assert.Equal(AuthMode.Entra, s.Auth);
        Assert.Equal(new AzureResourceRef("mycache", "rg", null, null), s.Resource);
    }

    [Fact]
    public void Profile_values_apply_and_command_line_wins()
    {
        Store.Save(new AmrConfig
        {
            Profiles =
            {
                ["prod"] = new ConnectionProfile
                {
                    Host = "prod.eastus.redis.azure.net",
                    Credential = EntraCredentialKind.DeviceCode,
                    ReadOnly = true,
                    Output = OutputFormat.Json,
                },
            },
        });

        var s = Resolve(new() { Profile = "prod", Output = OutputFormat.Raw });
        Assert.Equal("prod.eastus.redis.azure.net", s.Host);
        Assert.Equal(EntraCredentialKind.DeviceCode, s.Entra.Kind);
        Assert.True(s.ReadOnly);
        Assert.Equal(OutputFormat.Raw, s.Output);
        Assert.Equal("prod", s.ProfileName);
    }

    [Fact]
    public void Default_profile_is_used_only_when_no_server_is_given()
    {
        Store.Save(new AmrConfig
        {
            DefaultProfile = "dev",
            Profiles = { ["dev"] = new ConnectionProfile { Host = "dev.westus.redis.azure.net" } },
        });

        Assert.Equal("dev.westus.redis.azure.net", Resolve(new()).Host);
        Assert.Equal("localhost", Resolve(new() { Host = "localhost" }).Host);
    }

    [Fact]
    public void Profile_access_key_env_is_read()
    {
        _env["PROD_KEY"] = "k";
        Store.Save(new AmrConfig { Profiles = { ["p"] = new ConnectionProfile { Host = "h.redis.azure.net", AccessKeyEnv = "PROD_KEY" } } });
        var s = Resolve(new() { Profile = "p" });
        Assert.Equal((AuthMode.Key, "k"), (s.Auth, s.AccessKey));
    }

    [Fact]
    public void Missing_profile_is_a_usage_error()
    {
        var ex = Assert.Throws<AmrException>(() => Resolve(new() { Profile = "nope" }));
        Assert.Equal(ExitCodes.Usage, ex.ExitCode);
    }

    [Fact]
    public void Invalid_environment_enum_is_a_usage_error()
    {
        _env["AMR_AUTH"] = "magic";
        var ex = Assert.Throws<AmrException>(() => Resolve(new() { Host = "localhost" }));
        Assert.Contains("connection-string", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Prompted_azure_host_switches_auto_auth_to_entra()
    {
        var s = Resolve(new()).WithHost("mycache.eastus.redis.azure.net");
        Assert.Equal((AuthMode.Entra, 10000, true), (s.Auth, s.Port, s.Tls));
    }

    [Fact]
    public void Profiles_are_saved_with_kebab_case_enums_and_without_nulls()
    {
        Store.Save(new AmrConfig
        {
            Profiles = { ["x"] = new ConnectionProfile { Host = "h", Auth = AuthMode.ConnectionString, Credential = EntraCredentialKind.ManagedIdentity } },
        });
        var json = File.ReadAllText(Store.Path);
        Assert.Contains("\"connection-string\"", json, StringComparison.Ordinal);
        Assert.Contains("\"managed-identity\"", json, StringComparison.Ordinal);
        Assert.DoesNotContain("null", json, StringComparison.Ordinal);
        Assert.Equal(EntraCredentialKind.ManagedIdentity, Store.Load().Profiles["X"].Credential);
    }
}
