namespace Amr;

/// <summary>Process exit codes. Stable and documented so scripts can rely on them.</summary>
public static class ExitCodes
{
    public const int Success = 0;

    /// <summary>One or more commands returned a Redis error.</summary>
    public const int CommandError = 1;

    /// <summary>Invalid arguments or configuration.</summary>
    public const int Usage = 2;

    /// <summary>Could not connect or authenticate.</summary>
    public const int Connection = 3;

    /// <summary>A command was blocked by --read-only or a declined/missing confirmation.</summary>
    public const int Blocked = 4;

    /// <summary>Cancelled by the user (Ctrl+C).</summary>
    public const int Cancelled = 130;
}

/// <summary>An expected failure with a user-facing message and an exit code (no stack trace shown).</summary>
public sealed class AmrException(string message, int exitCode = ExitCodes.CommandError, Exception? inner = null)
    : Exception(message, inner)
{
    public int ExitCode { get; } = exitCode;
}
