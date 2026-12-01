using System.Runtime.CompilerServices;
using Amr.Cli;
using Amr.Commands;
using Amr.Config;
using Amr.Output;
using Azure.Core;
using Azure.Identity;
using StackExchange.Redis;

namespace Amr.Connection;

/// <summary>An open connection to a Redis server or cluster plus the state amr keeps about it.</summary>
public sealed class RedisSession : IAsyncDisposable
{
    /// <summary>How long a blocking command (BLPOP, XREAD BLOCK, ...) may wait on its dedicated connection.</summary>
    private const int BlockingTimeoutMs = 24 * 60 * 60 * 1000;

    private readonly ConfigurationOptions _options;
    private readonly string? _expectedUser;
    private readonly Ui _ui;
    private CommandCatalog _catalog = CommandCatalog.Embedded;
    private volatile string? _identityProblem;

    private RedisSession(
        ConnectionMultiplexer mux, ConfigurationOptions options, ConnectionSettings settings, TokenIdentity? identity,
        string authDescription, string? expectedUser, Ui ui)
    {
        Multiplexer = mux;
        _options = options;
        _expectedUser = expectedUser;
        _ui = ui;
        Settings = settings;
        Identity = identity;
        AuthDescription = authDescription;
        Db = settings.Db;
        if (expectedUser is not null)
        {
            // A reconnect re-runs the handshake; make sure it did not come back as a different user.
            mux.ConnectionRestored += (_, e) =>
            {
                if (e.ConnectionType == ConnectionType.Interactive && e.EndPoint is { } endpoint)
                {
                    _ = ReverifyAsync(endpoint);
                }
            };
        }
    }

    public ConnectionMultiplexer Multiplexer { get; }

    public ConnectionSettings Settings { get; }

    public TokenIdentity? Identity { get; }

    public string AuthDescription { get; }

    public int Db { get; private set; }

    public IDatabase Database => Multiplexer.GetDatabase(Db);

    public CommandCatalog Catalog => Volatile.Read(ref _catalog);

    /// <summary>Connected primary nodes: exactly one per shard in OSS-cluster mode.</summary>
    public IReadOnlyList<IServer> Primaries
    {
        get
        {
            var servers = Multiplexer.GetServers().Where(s => s.IsConnected && !s.IsReplica).ToList();
            var cluster = servers.FirstOrDefault(s => s.ServerType == ServerType.Cluster)?.ClusterConfiguration;
            if (cluster is null)
            {
                return servers;
            }

            // The endpoint we connected to (e.g. a DNS name) and the node's announced endpoint can both appear;
            // keep only endpoints the cluster itself reports as primaries so each shard is counted once.
            var announced = cluster.Nodes.Where(n => !n.IsReplica).Select(n => n.EndPoint).ToHashSet();
            var filtered = servers.Where(s => announced.Contains(s.EndPoint)).ToList();
            return filtered.Count > 0 ? filtered : servers;
        }
    }

    public void Select(int db) => Db = db;

    public bool IsCluster => Multiplexer.GetServers().Any(s => s.IsConnected && s.ServerType == ServerType.Cluster);

    /// <summary>Validates a database number the way the server would (SELECT is client-side in amr).</summary>
    public void ValidateDatabase(int db)
    {
        if (db != 0 && IsCluster)
        {
            throw new CommandErrorException("ERR SELECT is not allowed in cluster mode");
        }

        var count = Primaries.Count > 0 ? Primaries[0].DatabaseCount : 16;
        if (db < 0 || db >= Math.Max(count, 1))
        {
            throw new CommandErrorException("ERR DB index is out of range");
        }
    }

    /// <summary>Refuses to run commands after the connection was re-established as a different user.</summary>
    public void ThrowIfIdentityChanged()
    {
        if (_identityProblem is { } problem)
        {
            throw new AmrException(problem, ExitCodes.Connection);
        }
    }

    /// <summary>
    /// Runs a blocking command on a dedicated, short-lived connection. Cancelling (Ctrl+C) closes that connection,
    /// which makes the server abandon the wait, so no list item or stream entry can be consumed after amr gave up.
    /// </summary>
    public async Task<RedisResult> ExecuteBlockingAsync(string command, ICollection<object> args, CancellationToken ct)
    {
        var options = _options.Clone();
        options.ClientName = "amr-blocking";
        options.AsyncTimeout = options.SyncTimeout = BlockingTimeoutMs;
        options.DefaultDatabase = Db;
        var mux = await ConnectionMultiplexer.ConnectAsync(options).WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_expectedUser is not null)
            {
                await VerifyIdentityAsync(mux, [.. mux.GetServers()], _expectedUser, Settings).ConfigureAwait(false);
            }

            return await mux.GetDatabase(Db).ExecuteAsync(command, args).WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            // Drop the socket without waiting for the (possibly still blocked) command to finish.
            await mux.CloseAsync(allowCommandsToComplete: false).ConfigureAwait(false);
            await mux.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task ReverifyAsync(System.Net.EndPoint endpoint)
    {
        try
        {
            var actual = await WhoAmIAsync(Multiplexer.GetServer(endpoint)).ConfigureAwait(false);
            if (actual is not null && !string.Equals(actual, _expectedUser, StringComparison.Ordinal))
            {
                _identityProblem =
                    $"After reconnecting, {EndPointCollection.ToString(endpoint)} identified this session as '{Sanitize.ForTerminal(actual)}' instead of '{_expectedUser}'. " +
                    "amr stopped running commands; reconnect to continue.";
                _ui.Error(_identityProblem);
            }
        }
        catch (Exception ex) when (ex is RedisException or InvalidOperationException)
        {
            _ui.Debug($"Could not re-verify identity after reconnect: {ex.Message}");
        }
    }

    public string ServerSummary
    {
        get
        {
            var primaries = Primaries;
            if (primaries.Count == 0)
            {
                return "not connected";
            }

            var first = primaries[0];
            var mode = first.ServerType == ServerType.Cluster
                ? $"cluster, {primaries.Count} shard(s)"
                : HostNames.IsAzure(Settings.Host) ? "single endpoint" : first.ServerType.ToString().ToLowerInvariant();
            return $"Redis {first.Version} ({mode}, RESP{(first.Protocol == RedisProtocol.Resp3 ? 3 : 2)})";
        }
    }

    public static async Task<RedisSession> ConnectAsync(ConnectionSettings settings, Ui ui, CancellationToken ct, ResourceCache? cache = null)
    {
        cache ??= ResourceCache.Default;
        var attempt = new Attempt();
        try
        {
            return await ConnectCoreAsync(settings, ui, cache, useCache: !settings.RefreshAzure, attempt, ct).ConfigureAwait(false);
        }
        catch (AmrException ex) when (ex.ExitCode == ExitCodes.Connection && attempt.EndpointFromCache && settings.Resource is { } resource)
        {
            // The cached endpoint may be stale (cache recreated, moved, renamed): look it up again once.
            ui.Status("The cached Azure endpoint did not respond; looking it up again...");
            cache.Remove(resource);
            return await ConnectCoreAsync(settings, ui, cache, useCache: false, new Attempt(), ct).ConfigureAwait(false);
        }
    }

    private sealed class Attempt
    {
        public bool EndpointFromCache { get; set; }
    }

    private static async Task<RedisSession> ConnectCoreAsync(
        ConnectionSettings settings, Ui ui, ResourceCache cache, bool useCache, Attempt attempt, CancellationToken ct)
    {
        TokenCredential? credential = null;
        TokenCredential Credential() => credential ??= CredentialFactory.Create(settings.Entra);

        // 1. Resolve endpoint (and optionally the access key) from Azure Resource Manager, using the local cache when possible.
        var needKey = settings.Auth == AuthMode.Key && settings.AccessKey is null && !settings.AskKey;
        if (settings.Resource is { } resource && (settings.Host is null || needKey))
        {
            AzureResourceResolver? resolver = null;
            AzureResourceResolver Resolver() => resolver ??= new AzureResourceResolver(Credential());

            var info = useCache ? cache.Get(resource) : null;
            if (info is not null)
            {
                attempt.EndpointFromCache = settings.Host is null;
                ui.Debug($"Using cached Azure lookup for '{resource.Name}' ({cache.Path}); pass --refresh to query Azure again.");
            }
            else
            {
                ui.Status($"Looking up '{resource.Name}' in Azure ({CredentialFactory.Describe(settings.Entra.Kind)})...");
                info = await WithAuthErrors(() => Resolver().ResolveAsync(resource, ct)).ConfigureAwait(false);
                cache.Put(resource, info);
            }

            ui.Debug($"Resolved {info.Kind} {info.Id} → {info.Host}:{info.Port} (tls={info.Tls}, policy={info.ClusteringPolicy ?? "n/a"})");
            settings = settings.Host is null ? settings.WithHost(info.Host, settings.PortExplicit ? null : info.Port, settings.TlsExplicit ? null : info.Tls) : settings;
            if (needKey)
            {
                var found = info;
                settings = settings with
                {
                    AccessKey = await WithAuthErrors(() => Resolver().GetAccessKeyAsync(found, resource.Database, ct)).ConfigureAwait(false),
                };
            }
        }

        if (settings.Host is null && settings.Auth != AuthMode.ConnectionString)
        {
            throw new AmrException("No server specified. Use --host, --resource, --connection-string or --profile.", ExitCodes.Usage);
        }

        // 2. Build configuration for the chosen authentication mode.
        var options = settings.Auth == AuthMode.ConnectionString
            ? HostNames.ParseConnectionString(settings.ConnectionString!)
            : new ConfigurationOptions { Ssl = settings.Tls, SslHost = settings.Tls ? settings.Host : null };
        if (settings.Auth != AuthMode.ConnectionString)
        {
            options.EndPoints.Add(settings.Host!, settings.Port);
        }

        if (settings.Auth == AuthMode.ConnectionString && settings.Host is null && options.EndPoints.Count > 0)
        {
            var ep = EndPointCollection.ToString(options.EndPoints[0]);
            var (h, p) = HostNames.SplitHostPort(ep);
            settings = settings with { Host = h, Port = p ?? HostNames.DefaultPort(HostNames.Classify(h)) };
        }

        var loopback = HostNames.IsLoopback(settings.Host);
        if (settings.Auth == AuthMode.Entra && !HostNames.IsAzure(settings.Host))
        {
            ui.Warn($"Sending a Microsoft Entra ID token to '{settings.Host}', which is not an Azure Redis host name. " +
                    "The token is accepted by every Azure Redis cache you can access; continue only if you trust this host.");
        }

        TokenIdentity? identity = null;
        string authDescription;
        switch (settings.Auth)
        {
            case AuthMode.Key:
                var key = settings.AccessKey ?? ui.AskSecret($"Access key for {settings.DisplayName}:");
                options.Password = key;
                options.User = settings.User;
                authDescription = settings.User is null ? "access key" : $"access key (user {settings.User})";
                break;

            case AuthMode.Entra:
                ui.Status($"Signing in with Microsoft Entra ID ({CredentialFactory.Describe(settings.Entra.Kind)})...");
                var token = await WithAuthErrors(async () =>
                        await Credential().GetTokenAsync(new TokenRequestContext([CredentialFactory.RedisScope], tenantId: settings.Entra.TenantId), ct).ConfigureAwait(false))
                    .ConfigureAwait(false);
                identity = TokenIdentity.FromAccessToken(token.Token);
                options = await options.ConfigureForAzureWithTokenCredentialAsync(Credential()).ConfigureAwait(false);

                // The Azure extension enables TLS by default; keep what the user explicitly asked for (--no-tls).
                options.Ssl = settings.Tls;
                authDescription = $"Entra ID as {Sanitize.ForTerminal(identity?.ToString() ?? "(unknown)")}";
                break;

            case AuthMode.ConnectionString:
                authDescription = options.Password is null ? "connection string" : "connection string (password)";
                break;

            default:
                authDescription = "none";
                break;
        }

        if ((options.Password is not null || settings.Auth == AuthMode.Entra) && !options.Ssl && !loopback)
        {
            ui.Warn($"Credentials for {settings.DisplayName} will be sent without TLS. Use TLS (--tls or rediss://) unless the network is trusted.");
        }

        options.ClientName ??= "amr";
        options.AbortOnConnectFail = true;
        options.ConnectRetry = 2;
        options.ConnectTimeout = (int)settings.Timeout.TotalMilliseconds;
        options.SyncTimeout = options.AsyncTimeout = Math.Max(options.AsyncTimeout, (int)settings.Timeout.TotalMilliseconds * 2);
        options.AllowAdmin = true; // amr has its own safety policy for admin commands.
        options.ReconnectRetryPolicy = new ExponentialRetry(1000, 10000);
        // RESP2 by default, like redis-cli: replies keep the familiar shapes (HGETALL as a flat list, INFO as text).
        options.Protocol = settings.Protocol ?? options.Protocol ?? RedisProtocol.Resp2;

        if (settings.Db != 0)
        {
            options.DefaultDatabase = settings.Db;
        }

        // 3. Connect.
        ui.Status($"Connecting to {settings.DisplayName}{(options.Ssl ? " (TLS)" : "")}...");
        using var log = ui.Verbose ? new StringWriter() : null;
        try
        {
            var mux = await ConnectionMultiplexer.ConnectAsync(options, log).WaitAsync(ct).ConfigureAwait(false);
            if (log is not null)
            {
                ui.Debug(log.ToString());
            }

            var expectedUser = options.Password is null ? null : options.User ?? "default";
            if (expectedUser is not null)
            {
                await VerifyIdentityAsync(mux, PrimariesOf(mux), expectedUser, settings).ConfigureAwait(false);
            }

            var session = new RedisSession(mux, options, settings, identity, authDescription, expectedUser, ui);
            if (settings.Db != 0)
            {
                try
                {
                    session.ValidateDatabase(settings.Db);
                }
                catch (CommandErrorException ex)
                {
                    await session.DisposeAsync().ConfigureAwait(false);
                    throw new AmrException($"--db {settings.Db}: {ex.Message}", ExitCodes.Usage);
                }
            }

            return session;
        }
        catch (RedisConnectionException ex)
        {
            if (log is not null)
            {
                ui.Debug(log.ToString());
            }

            throw new AmrException(ExplainConnectionFailure(ex, settings), ExitCodes.Connection, ex);
        }
    }

    /// <summary>
    /// Guards against a rejected AUTH being silently ignored: StackExchange.Redis keeps the connection open as the
    /// <c>default</c> user when credentials are wrong and <c>default</c> needs no password. Ask every primary who
    /// we are (ACL WHOAMI, falling back to CLIENT INFO) and fail closed if any answer differs or none can be had.
    /// Set AMR_SKIP_IDENTITY_CHECK=1 for servers that permit neither command.
    /// </summary>
    private static async Task VerifyIdentityAsync(
        ConnectionMultiplexer mux, IReadOnlyList<IServer> servers, string expectedUser, ConnectionSettings settings)
    {
        if (Environment.GetEnvironmentVariable("AMR_SKIP_IDENTITY_CHECK") == "1")
        {
            return;
        }

        foreach (var server in servers)
        {
            var actual = await WhoAmIAsync(server).ConfigureAwait(false);
            if (actual is null)
            {
                await mux.DisposeAsync().ConfigureAwait(false);
                throw new AmrException(
                    $"Could not confirm which user {settings.DisplayName} authenticated as (ACL WHOAMI and CLIENT INFO are not permitted). " +
                    "Set AMR_SKIP_IDENTITY_CHECK=1 to connect anyway.",
                    ExitCodes.Connection);
            }

            if (!string.Equals(actual, expectedUser, StringComparison.Ordinal))
            {
                await mux.DisposeAsync().ConfigureAwait(false);
                throw new AmrException(
                    $"Authentication to {settings.DisplayName} was rejected: the server accepted the connection as '{Sanitize.ForTerminal(actual)}' instead of '{expectedUser}'. Check the user name and key.",
                    ExitCodes.Connection);
            }
        }
    }

    internal static async Task<string?> WhoAmIAsync(IServer server)
    {
        try
        {
            return (await server.ExecuteAsync("ACL", "WHOAMI").ConfigureAwait(false)).ToString();
        }
        catch (RedisServerException)
        {
        }

        try
        {
            var info = (await server.ExecuteAsync("CLIENT", "INFO").ConfigureAwait(false)).ToString();
            var user = info.Split(' ').FirstOrDefault(p => p.StartsWith("user=", StringComparison.Ordinal));
            return user?["user=".Length..];
        }
        catch (RedisServerException)
        {
            return null;
        }
    }

    private static IReadOnlyList<IServer> PrimariesOf(ConnectionMultiplexer mux)
    {
        var servers = mux.GetServers().Where(s => s.IsConnected && !s.IsReplica).ToList();
        return servers.Count > 0 ? servers : [.. mux.GetServers()];
    }

    /// <summary>Loads the live command catalog from the server, falling back silently to the embedded one.</summary>
    public async Task RefreshCatalogAsync()
    {
        try
        {
            var live = await CommandCatalog.LoadFromServerAsync(Database, $"server {Settings.DisplayName}").ConfigureAwait(false);
            if (live.Count > 0)
            {
                Volatile.Write(ref _catalog, CommandCatalog.Embedded.MergedWith(live));
            }
        }
        catch (RedisException)
        {
            // COMMAND may be restricted by ACLs; the embedded catalog is a fine fallback.
        }
    }

    /// <summary>SCAN across every primary (all shards), optionally filtered by type.</summary>
    public async IAsyncEnumerable<RedisKey> ScanAsync(
        string pattern,
        string? type,
        int pageSize,
        [EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var server in Primaries)
        {
            var cursor = "0";
            do
            {
                ct.ThrowIfCancellationRequested();
                var args = new List<object> { cursor, "MATCH", pattern, "COUNT", pageSize };
                if (type is not null)
                {
                    args.Add("TYPE");
                    args.Add(type);
                }

                var reply = Resp.Array(await server.ExecuteAsync(Db, "SCAN", args).WaitAsync(ct).ConfigureAwait(false));
                cursor = reply[0].ToString();
                foreach (var key in Resp.Array(reply[1]))
                {
                    yield return (byte[]?)key;
                }
            }
            while (cursor != "0");
        }
    }

    public async ValueTask DisposeAsync() => await Multiplexer.DisposeAsync().ConfigureAwait(false);

    /// <summary>Turns Azure sign-in and Resource Manager failures into actionable messages.</summary>
    internal static async Task<T> WithAuthErrors<T>(Func<Task<T>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (Azure.RequestFailedException ex)
        {
            throw new AmrException($"Azure request failed ({ex.Status} {ex.ErrorCode}): {FirstLine(ex.Message)}", ExitCodes.Connection, ex);
        }
        catch (CredentialUnavailableException ex)
        {
            throw new AmrException(
                $"No Entra ID credential was available. Sign in with 'az login', or choose a method with --credential (browser, device-code, ...).\n{FirstLine(ex.Message)}",
                ExitCodes.Connection, ex);
        }
        catch (AuthenticationFailedException ex)
        {
            throw new AmrException($"Entra ID sign-in failed: {FirstLine(ex.Message)}", ExitCodes.Connection, ex);
        }
    }

    internal static string ExplainConnectionFailure(RedisConnectionException ex, ConnectionSettings s)
    {
        var message = FirstLine(ex.Message);
        var text = ex.ToString();
        if (text.Contains("NOAUTH", StringComparison.Ordinal) && s.Auth is AuthMode.None)
        {
            return $"{s.DisplayName} requires authentication. Use --ask-key, AMR_ACCESS_KEY, a profile with a stored key, or --auth entra.";
        }

        if (s.Tls && !text.Contains("WRONGPASS", StringComparison.Ordinal)
            && (text.Contains("disposed object", StringComparison.Ordinal) || text.Contains("SslStream", StringComparison.Ordinal)
                || text.Contains("AuthenticationException", StringComparison.Ordinal) || text.Contains("handshake", StringComparison.OrdinalIgnoreCase)))
        {
            return $"TLS handshake with {s.DisplayName} failed. Is TLS enabled on port {s.Port}? For a server without TLS use --no-tls.";
        }

        if (text.Contains("WRONGPASS", StringComparison.Ordinal) || text.Contains("NOAUTH", StringComparison.Ordinal)
            || ex.FailureType == ConnectionFailureType.AuthenticationFailure)
        {
            return s.Auth switch
            {
                AuthMode.Entra =>
                    $"Authentication to {s.DisplayName} was rejected. Make sure your identity has a data access policy assignment on the cache " +
                    "(Azure portal → your cache → Authentication / Data Access Configuration) and that Entra authentication is enabled.",
                AuthMode.Key => $"Authentication to {s.DisplayName} was rejected: the access key is wrong or access keys are disabled on this cache.",
                _ => $"Authentication to {s.DisplayName} failed: {message}",
            };
        }

        var hint = HostNames.Classify(s.Host) switch
        {
            HostKind.AzureManagedRedis when s.Port != 10000 => " Azure Managed Redis listens on port 10000.",
            HostKind.AzureManagedRedis or HostKind.AzureCacheForRedis when !s.Tls => " Azure caches require TLS (remove --no-tls).",
            HostKind.AzureManagedRedis or HostKind.AzureCacheForRedis =>
                " Check the host name, firewall/private endpoint rules, and that your network allows outbound TLS to the cache.",
            _ => "",
        };
        // Drop StackExchange.Redis advice about abortConnect, which doesn't apply to an interactive tool.
        var advice = message.IndexOf(" To allow this multiplexer", StringComparison.Ordinal);
        if (advice > 0)
        {
            message = message[..advice];
        }

        if (ex.InnerException?.Message is { Length: > 0 } inner && !message.Contains(inner, StringComparison.Ordinal))
        {
            message += $" ({FirstLine(inner)})";
        }

        return $"Could not connect to {s.DisplayName}: {message}{hint}";
    }

    private static string FirstLine(string text)
    {
        var line = text.Split('\n', 2)[0].Trim();
        return line.Length > 400 ? line[..400] + "…" : line;
    }
}
