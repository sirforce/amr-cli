using Spectre.Console;

namespace Amr.Cli;

/// <summary>
/// User interaction on stderr. Results go to stdout; everything else (status, warnings,
/// prompts) goes to stderr so that <c>amr ... | jq</c> and similar pipelines stay clean.
/// </summary>
public sealed class Ui
{
    public Ui(bool noColor, bool quiet, bool verbose)
    {
        var colorAllowed = !noColor && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR"));
        StdoutColor = colorAllowed && !Console.IsOutputRedirected;
        Quiet = quiet;
        Verbose = verbose;
        Err = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Out = new AnsiConsoleOutput(Console.Error),
            Ansi = colorAllowed && !Console.IsErrorRedirected ? AnsiSupport.Detect : AnsiSupport.No,
            ColorSystem = colorAllowed && !Console.IsErrorRedirected ? ColorSystemSupport.Detect : ColorSystemSupport.NoColors,
            Enrichment = NoCiEnrichment(),
        });
        Out = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Out = new AnsiConsoleOutput(Console.Out),
            Ansi = StdoutColor ? AnsiSupport.Detect : AnsiSupport.No,
            ColorSystem = StdoutColor ? ColorSystemSupport.Detect : ColorSystemSupport.NoColors,
            Enrichment = NoCiEnrichment(),
        });

        // Don't hard-wrap messages at 80 columns when output goes to a file or another program.
        if (Console.IsErrorRedirected)
        {
            Err.Profile.Width = 4096;
        }

        if (Console.IsOutputRedirected)
        {
            Out.Profile.Width = 4096;
        }
    }

    // Spectre's CI enrichers (GitHub Actions, Azure Pipelines, ...) force ANSI on, which would ignore
    // --no-color, NO_COLOR and redirection. amr decides that itself.
    private static ProfileEnrichment NoCiEnrichment() => new() { UseDefaultEnrichers = false };

    /// <summary>Console for diagnostics and prompts (stderr).</summary>
    public IAnsiConsole Err { get; }

    /// <summary>Console for rich (table) output on stdout.</summary>
    public IAnsiConsole Out { get; }

    public bool StdoutColor { get; }

    public bool Quiet { get; }

    public bool Verbose { get; }

    /// <summary>Whether we can ask the user questions (a human is at the keyboard).</summary>
    public static bool CanPrompt => CanPromptOverride ?? (!Console.IsInputRedirected && !Console.IsErrorRedirected);

    /// <summary>Lets tests force non-interactive behaviour (null = detect from the console).</summary>
    internal static bool? CanPromptOverride { get; set; }

    public void Status(string message)
    {
        if (!Quiet)
        {
            Err.MarkupLine($"[grey]{Safe(message)}[/]");
        }
    }

    public void Success(string message)
    {
        if (!Quiet)
        {
            Err.MarkupLine($"[green]✓[/] {Safe(message)}");
        }
    }

    public void Warn(string message) => Err.MarkupLine($"[yellow]warning:[/] {Safe(message)}");

    public void Error(string message) => Err.MarkupLine($"[red]error:[/] {Safe(message)}");

    public void Debug(string message)
    {
        if (Verbose)
        {
            Err.MarkupLine($"[grey]debug: {Safe(message)}[/]");
        }
    }

    public bool Confirm(string question, bool defaultValue = false) =>
        CanPrompt && Err.Prompt(new ConfirmationPrompt(Safe(question)) { DefaultValue = defaultValue });

    /// <summary>Escapes Spectre markup and terminal control characters in text that may contain untrusted data.</summary>
    public static string Safe(string text) => Markup.Escape(Amr.Output.Sanitize.ForTerminal(text));

    public string AskSecret(string label)
    {
        EnsureCanPrompt(label);
        return Err.Prompt(new TextPrompt<string>(Safe(label)).Secret());
    }

    /// <param name="label">Prompt text; may contain Spectre markup, so callers must escape untrusted parts with <see cref="Safe"/>.</param>
    /// <param name="defaultValue">Default answer (shown escaped).</param>
    public string Ask(string label, string? defaultValue)
    {
        EnsureCanPrompt(label);
        var prompt = new TextPrompt<string>(label);
        if (!string.IsNullOrEmpty(defaultValue))
        {
            prompt.DefaultValue(defaultValue);
        }

        return Err.Prompt(prompt).Trim();
    }

    private static void EnsureCanPrompt(string what)
    {
        if (!CanPrompt)
        {
            throw new AmrException($"Input required ({what.TrimEnd(':', ' ')}) but no terminal is attached.", ExitCodes.Usage);
        }
    }
}
