using System.Globalization;
using StackExchange.Redis;

namespace Amr.Connection;

public enum HostKind
{
    Other,

    /// <summary>Azure Managed Redis (<c>*.redis.azure.net</c>): TLS on port 10000.</summary>
    AzureManagedRedis,

    /// <summary>Azure Cache for Redis (<c>*.redis.cache.windows.net</c>): TLS on port 6380.</summary>
    AzureCacheForRedis,
}

public static class HostNames
{
    private static readonly string[] ManagedRedisSuffixes = [".redis.azure.net", ".redis.azure.us", ".redis.azure.cn"];

    private static readonly string[] CacheForRedisSuffixes =
        [".redis.cache.windows.net", ".redis.cache.usgovcloudapi.net", ".redis.cache.chinacloudapi.cn"];

    public static HostKind Classify(string? host)
    {
        if (string.IsNullOrEmpty(host))
        {
            return HostKind.Other;
        }

        host = host.TrimEnd('.');
        if (ManagedRedisSuffixes.Any(s => host.EndsWith(s, StringComparison.OrdinalIgnoreCase)))
        {
            return HostKind.AzureManagedRedis;
        }

        return CacheForRedisSuffixes.Any(s => host.EndsWith(s, StringComparison.OrdinalIgnoreCase))
            ? HostKind.AzureCacheForRedis
            : HostKind.Other;
    }

    public static bool IsAzure(string? host) => Classify(host) != HostKind.Other;

    /// <summary>Hosts on this machine (credentials sent to them never cross a network).</summary>
    public static bool IsLoopback(string? host) =>
        host is not null
        && (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || (System.Net.IPAddress.TryParse(host.Trim('[', ']'), out var ip) && System.Net.IPAddress.IsLoopback(ip)));

    /// <summary>
    /// Default TLS setting: always for Azure, and whenever credentials (an access key or Entra token) would be sent
    /// to another machine. Plain connections stay plain for local development.
    /// </summary>
    public static bool DefaultTls(string? host, Amr.Config.AuthMode auth) =>
        IsAzure(host) || ((auth is Amr.Config.AuthMode.Key or Amr.Config.AuthMode.Entra) && host is not null && !IsLoopback(host));

    public static int DefaultPort(HostKind kind) => kind switch
    {
        HostKind.AzureManagedRedis => 10000,
        HostKind.AzureCacheForRedis => 6380,
        _ => 6379,
    };

    public static bool DefaultTls(HostKind kind) => kind != HostKind.Other;

    /// <summary>Splits <c>host:port</c> (or <c>[ipv6]:port</c>) into parts. Port is null if absent.</summary>
    public static (string Host, int? Port) SplitHostPort(string value)
    {
        value = value.Trim();
        if (value.StartsWith('['))
        {
            var close = value.IndexOf(']', StringComparison.Ordinal);
            if (close > 0)
            {
                var host = value[1..close];
                var rest = value[(close + 1)..];
                return rest.StartsWith(':') && int.TryParse(rest[1..], NumberStyles.None, CultureInfo.InvariantCulture, out var p6)
                    ? (host, p6)
                    : (host, null);
            }
        }

        var colon = value.LastIndexOf(':');
        if (colon > 0 && value.IndexOf(':', StringComparison.Ordinal) == colon
            && int.TryParse(value[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var port))
        {
            return (value[..colon], port);
        }

        return (value, null);
    }

    /// <summary>True when a value passed as a host is really a connection string or URI.</summary>
    public static bool LooksLikeConnectionString(string value) =>
        value.Contains(',', StringComparison.Ordinal)
        || value.Contains('=', StringComparison.Ordinal)
        || value.StartsWith("redis://", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith("rediss://", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Parses a StackExchange.Redis connection string (as shown in the Azure portal) or a
    /// <c>redis://[user:password@]host[:port][/db]</c> / <c>rediss://</c> URI.
    /// </summary>
    public static ConfigurationOptions ParseConnectionString(string value)
    {
        value = value.Trim();
        if (!value.StartsWith("redis://", StringComparison.OrdinalIgnoreCase)
            && !value.StartsWith("rediss://", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                return ConfigurationOptions.Parse(value);
            }
            catch (ArgumentException ex)
            {
                throw new AmrException($"Invalid connection string: {ex.Message}", ExitCodes.Usage, ex);
            }
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
        {
            throw new AmrException("Invalid redis:// URI.", ExitCodes.Usage);
        }

        var tls = uri.Scheme.Equals("rediss", StringComparison.OrdinalIgnoreCase);
        var kind = Classify(uri.Host);
        var options = new ConfigurationOptions
        {
            Ssl = tls,
            SslHost = tls ? uri.Host : null,
        };
        options.EndPoints.Add(uri.IdnHost, uri.IsDefaultPort || uri.Port < 0 ? DefaultPort(kind) : uri.Port);

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            var parts = uri.UserInfo.Split(':', 2);
            if (parts.Length == 2)
            {
                options.User = parts[0].Length > 0 ? Uri.UnescapeDataString(parts[0]) : null;
                options.Password = Uri.UnescapeDataString(parts[1]);
            }
            else
            {
                options.Password = Uri.UnescapeDataString(parts[0]);
            }
        }

        var path = uri.AbsolutePath.Trim('/');
        if (path.Length > 0 && int.TryParse(path, NumberStyles.None, CultureInfo.InvariantCulture, out var db))
        {
            options.DefaultDatabase = db;
        }

        return options;
    }
}
