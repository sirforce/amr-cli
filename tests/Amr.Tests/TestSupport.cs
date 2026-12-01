using System.Text;
using Amr.Cli;
using Amr.Security;

namespace Amr.Tests;

/// <summary>In-memory stand-in for the OS credential store.</summary>
internal sealed class FakeSecretStore : ISecretStore
{
    public Dictionary<string, string> Secrets { get; } = [];

    public int Reads { get; private set; }

    public string Description => "test store";

    public string? Get(string name)
    {
        Reads++;
        return Secrets.GetValueOrDefault(name);
    }

    public void Set(string name, string secret) => Secrets[name] = secret;

    public bool Remove(string name) => Secrets.Remove(name);
}

internal sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = start;

    public override DateTimeOffset GetUtcNow() => Now;
}

/// <summary>Test servers, configured through environment variables (tests skip when unset).</summary>
internal static class TestServers
{
    /// <summary>host:port of a disposable standalone Redis 8, e.g. localhost:6399.</summary>
    public static string? Standalone => Environment.GetEnvironmentVariable("AMR_TEST_REDIS");

    /// <summary>host:port of one node of a disposable Redis Cluster, e.g. localhost:7101.</summary>
    public static string? Cluster => Environment.GetEnvironmentVariable("AMR_TEST_REDIS_CLUSTER");

    public static string RequireStandalone()
    {
        Assert.SkipWhen(Standalone is null, "Set AMR_TEST_REDIS=host:port to run tests against Redis.");
        return Standalone!;
    }

    public static string RequireCluster()
    {
        Assert.SkipWhen(Cluster is null, "Set AMR_TEST_REDIS_CLUSTER=host:port to run Redis Cluster tests.");
        return Cluster!;
    }
}

[CollectionDefinition("Console", DisableParallelization = true)]
public sealed class ConsoleCollection;

/// <summary>
/// Runs amr in-process with captured stdout/stderr, a fake stdin, an isolated AMR_HOME, a fake secret
/// store, and prompting disabled (so confirmation paths can never block or proceed unexpectedly).
/// </summary>
internal sealed class CliHarness : IDisposable
{
    private static readonly string[] IsolatedVariables =
        ["AMR_HOST", "AMR_PROFILE", "AMR_ACCESS_KEY", "REDISCLI_AUTH", "AMR_CONNECTION_STRING", "AMR_AUTH", "AMR_CREDENTIAL", "AZURE_SUBSCRIPTION_ID"];

    private readonly Dictionary<string, string?> _saved = [];

    public CliHarness()
    {
        Home = Directory.CreateTempSubdirectory("amr-cli-").FullName;
        foreach (var name in IsolatedVariables.Append("AMR_HOME"))
        {
            _saved[name] = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, null);
        }

        Environment.SetEnvironmentVariable("AMR_HOME", Home);
        SecretStores.Override = Secrets;
        Ui.CanPromptOverride = false;
        CliApp.InputRedirectedOverride = true;
    }

    public string Home { get; }

    public FakeSecretStore Secrets { get; } = new();

    public void SetEnv(string name, string? value)
    {
        _saved.TryAdd(name, Environment.GetEnvironmentVariable(name));
        Environment.SetEnvironmentVariable(name, value);
    }

    public Task<CliRun> Run(params string[] args) => RunWithInput("", args);

    public Task<CliRun> RunWithInput(string stdin, params string[] args) => RunWithInput(Encoding.UTF8.GetBytes(stdin), args);

    public async Task<CliRun> RunWithInput(byte[] stdin, params string[] args)
    {
        // Text (Console.Out) and raw bytes (Stdout) share one buffer, in order, like a real stdout.
        using var stdoutBytes = new MemoryStream();
        var stdout = new StreamWriter(stdoutBytes, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        var stderr = new StringWriter();
        var oldOut = Console.Out;
        var oldErr = Console.Error;
        Console.SetOut(stdout);
        Console.SetError(stderr);
        Amr.Output.Stdout.Override = stdoutBytes;
        CliApp.OpenStdin = () => new MemoryStream(stdin);
        try
        {
            var exit = await CliApp.RunAsync(args.Length > 0 && args[0].StartsWith('[') ? args : ["--no-color", .. args]);
            await stdout.FlushAsync();
            return new CliRun(exit, Encoding.UTF8.GetString(stdoutBytes.ToArray()), stderr.ToString(), stdoutBytes.ToArray());
        }
        finally
        {
            Console.SetOut(oldOut);
            Console.SetError(oldErr);
            Amr.Output.Stdout.Override = null;
            CliApp.OpenStdin = Console.OpenStandardInput;
            await stdout.DisposeAsync();
        }
    }

    public void Dispose()
    {
        foreach (var (name, value) in _saved)
        {
            Environment.SetEnvironmentVariable(name, value);
        }

        SecretStores.Override = null;
        Ui.CanPromptOverride = null;
        CliApp.InputRedirectedOverride = null;
        Directory.Delete(Home, recursive: true);
    }
}

internal sealed record CliRun(int ExitCode, string Stdout, string Stderr, byte[] StdoutBytes)
{
    public string[] Lines => Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).ToArray();

    public override string ToString() => $"exit {ExitCode}\n--- stdout ---\n{Stdout}\n--- stderr ---\n{Stderr}";
}
