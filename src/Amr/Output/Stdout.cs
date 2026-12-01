namespace Amr.Output;

/// <summary>
/// Byte-exact access to standard output for raw results (binary values must not pass through a text encoder).
/// Text output still goes through <see cref="Console.Out"/>, which is flushed first to keep the order.
/// </summary>
public static class Stdout
{
    private static Stream? _stdout;

    /// <summary>Replaces the underlying stream (tests). Text written via Console.Out should target the same stream.</summary>
    internal static Stream? Override { get; set; }

    /// <summary>Whether output is going to an interactive terminal (where control characters must be escaped).</summary>
    public static bool IsTerminal => Override is null && !Console.IsOutputRedirected;

    public static void Write(ReadOnlySpan<byte> bytes)
    {
        Console.Out.Flush();
        var stream = Override ?? (_stdout ??= Console.OpenStandardOutput());
        stream.Write(bytes);
        stream.Flush();
    }
}
