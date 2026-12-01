using System.Text;
using Amr.Connection;

namespace Amr.Tests;

public class HostNamesAndIdentityTests
{
    [Theory]
    [InlineData("a.eastus.redis.azure.net", HostKind.AzureManagedRedis)]
    [InlineData("A.EASTUS.REDIS.AZURE.NET.", HostKind.AzureManagedRedis)]
    [InlineData("a.redis.cache.windows.net", HostKind.AzureCacheForRedis)]
    [InlineData("a.redis.cache.usgovcloudapi.net", HostKind.AzureCacheForRedis)]
    [InlineData("localhost", HostKind.Other)]
    [InlineData("redis.azure.net.evil.com", HostKind.Other)]
    public void Classifies_hosts(string host, HostKind kind) => Assert.Equal(kind, HostNames.Classify(host));

    [Theory]
    [InlineData("host", "host", null)]
    [InlineData("host:6380", "host", 6380)]
    [InlineData("[::1]:7000", "::1", 7000)]
    [InlineData("::1", "::1", null)]
    public void Splits_host_and_port(string input, string host, int? port) =>
        Assert.Equal((host, port), HostNames.SplitHostPort(input));

    [Fact]
    public void Parses_rediss_uri_with_credentials_and_db()
    {
        var o = HostNames.ParseConnectionString("rediss://alice:p%40ss@cache.eastus.redis.azure.net/2");
        Assert.True(o.Ssl);
        Assert.Equal("alice", o.User);
        Assert.Equal("p@ss", o.Password);
        Assert.Equal(2, o.DefaultDatabase);
        Assert.Equal("cache.eastus.redis.azure.net:10000", StackExchange.Redis.EndPointCollection.ToString(o.EndPoints[0]));
    }

    [Fact]
    public void Parses_portal_connection_string()
    {
        var o = HostNames.ParseConnectionString("cache.eastus.redis.azure.net:10000,password=abc=,ssl=True,abortConnect=False");
        Assert.True(o.Ssl);
        Assert.Equal("abc=", o.Password);
    }

    [Fact]
    public void Reads_user_identity_from_token()
    {
        var id = TokenIdentity.FromAccessToken(Jwt("""{"upn":"ada@contoso.com","oid":"o-1","tid":"t-1"}"""));
        Assert.Equal(new TokenIdentity("ada@contoso.com", "o-1", "t-1", false), id);
    }

    [Fact]
    public void Reads_application_identity_from_token()
    {
        var id = TokenIdentity.FromAccessToken(Jwt("""{"idtyp":"app","appid":"app-1","oid":"o-2"}"""));
        Assert.True(id!.IsApplication);
        Assert.Equal("app app-1", id.DisplayName);
    }

    [Fact]
    public void Ignores_malformed_tokens() => Assert.Null(TokenIdentity.FromAccessToken("not-a-jwt"));

    internal static string Jwt(string payloadJson)
    {
        static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return $"{B64("""{"alg":"none","typ":"JWT"}""")}.{B64(payloadJson)}.sig";
    }
}
