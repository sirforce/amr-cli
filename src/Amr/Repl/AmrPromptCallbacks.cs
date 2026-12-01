using Amr.Output;
using PrettyPrompt;
using PrettyPrompt.Completion;
using PrettyPrompt.Consoles;
using PrettyPrompt.Documents;
using PrettyPrompt.Highlighting;

namespace Amr.Repl;

/// <summary>Connects the <see cref="CompletionEngine"/> to PrettyPrompt's editor.</summary>
public sealed class AmrPromptCallbacks(CompletionEngine engine, bool color) : PromptCallbacks
{
    /// <summary>Returned by the Ctrl+D handler so the loop knows to exit.</summary>
    public const string ExitSignal = "\u0004";

    private static readonly ConsoleKeyInfo CtrlSpace = new(' ', ConsoleKey.Spacebar, shift: false, alt: false, control: true);

    private bool _explicitTrigger;
    private volatile bool _completionOpen;

    protected override Task CompletionWindowOpenedAsync(string text, int caret, CancellationToken cancellationToken)
    {
        _completionOpen = true;
        return Task.CompletedTask;
    }

    protected override Task CompletionWindowClosedAsync(string text, int caret, CancellationToken cancellationToken)
    {
        _completionOpen = false;
        return Task.CompletedTask;
    }

    protected override IEnumerable<(KeyPressPattern Pattern, KeyPressCallbackAsync Callback)> GetKeyPressCallbacks()
    {
        yield return (new KeyPressPattern(ConsoleModifiers.Control, ConsoleKey.D), (text, _, _) =>
            Task.FromResult<KeyPressCallbackResult?>(text.Length == 0 ? new KeyPressCallbackResult(text, ExitSignal) : null));
    }

    protected override Task<KeyPress> TransformKeyPressAsync(string text, int caret, KeyPress keyPress, CancellationToken cancellationToken)
    {
        // Key-name suggestions run a SCAN, so only offer them when completion is requested explicitly.
        var key = keyPress.ConsoleKeyInfo;
        _explicitTrigger = key.Key == ConsoleKey.Tab
                           || (key.Key == ConsoleKey.Spacebar && key.Modifiers.HasFlag(ConsoleModifiers.Control));

        // Shell-style Tab: when the list is closed, Tab opens it (as Ctrl+Space does) instead of inserting spaces.
        // When the list is open, Tab stays Tab and commits the selected item.
        if (key.Key == ConsoleKey.Tab && key.Modifiers == 0 && !_completionOpen)
        {
            return Task.FromResult(new KeyPress(CtrlSpace, keyPress.PastedText));
        }

        return Task.FromResult(keyPress);
    }

    protected override Task<TextSpan> GetSpanToReplaceByCompletionAsync(string text, int caret, CancellationToken cancellationToken)
    {
        var located = CompletionEngine.Locate(text, caret);
        return Task.FromResult(located is { } l ? new TextSpan(l.Start, l.Length) : new TextSpan(caret, 0));
    }

    protected override async Task<IReadOnlyList<CompletionItem>> GetCompletionItemsAsync(
        string text, int caret, TextSpan spanToBeReplaced, CancellationToken cancellationToken)
    {
        var result = await engine.CompleteAsync(text, caret, _explicitTrigger, cancellationToken).ConfigureAwait(false);
        return result.Items.Select(ToItem).ToArray();
    }

    protected override Task<IReadOnlyCollection<FormatSpan>> HighlightCallbackAsync(string text, CancellationToken cancellationToken)
    {
        if (!color)
        {
            return Task.FromResult<IReadOnlyCollection<FormatSpan>>([]);
        }

        IReadOnlyCollection<FormatSpan> spans = engine.Highlight(text)
            .Select(s => new FormatSpan(s.Start, s.Length, Format(s.Kind)))
            .ToArray();
        return Task.FromResult(spans);
    }

    protected override Task<(IReadOnlyList<OverloadItem>, int ArgumentIndex)> GetOverloadsAsync(
        string text, int caret, CancellationToken cancellationToken)
    {
        var spec = engine.CommandAt(text[..Math.Clamp(caret, 0, text.Length)]);
        if (spec is null)
        {
            return Task.FromResult<(IReadOnlyList<OverloadItem>, int)>(([], 0));
        }

        var item = new OverloadItem(
            new FormattedString(spec.FullSyntax, new ConsoleFormat(Foreground: AnsiColor.BrightCyan)),
            spec.Summary,
            spec.Since is null ? "" : $"Available since {spec.Since}",
            []);
        return Task.FromResult<(IReadOnlyList<OverloadItem>, int)>(([item], 0));
    }

    private CompletionItem ToItem(CompletionCandidate c)
    {
        var display = color
            ? new FormattedString(Sanitize.ForTerminal(c.Display, keepNewlines: false), new ConsoleFormat(Foreground: c.Kind switch
            {
                CompletionKind.Meta => AnsiColor.Magenta,
                CompletionKind.Keyword => AnsiColor.Yellow,
                CompletionKind.Key => AnsiColor.Green,
                _ => AnsiColor.BrightCyan,
            }))
            : new FormattedString(Sanitize.ForTerminal(c.Display, keepNewlines: false));

        return new CompletionItem(
            replacementText: c.Text,
            displayText: display,
            filterText: c.Display,
            getExtendedDescription: c.Description is null
                ? null
                : _ => Task.FromResult(new FormattedString(Sanitize.ForTerminal(c.Description))));
    }

    private static ConsoleFormat Format(HighlightKind kind) => kind switch
    {
        HighlightKind.Command => new ConsoleFormat(Foreground: AnsiColor.BrightCyan, Bold: true),
        HighlightKind.UnknownCommand => new ConsoleFormat(Foreground: AnsiColor.Red),
        HighlightKind.Meta => new ConsoleFormat(Foreground: AnsiColor.Magenta, Bold: true),
        HighlightKind.Keyword => new ConsoleFormat(Foreground: AnsiColor.Yellow),
        HighlightKind.Key => new ConsoleFormat(Foreground: AnsiColor.BrightWhite, Underline: true),
        HighlightKind.QuotedText => new ConsoleFormat(Foreground: AnsiColor.Green),
        HighlightKind.Number => new ConsoleFormat(Foreground: AnsiColor.BrightMagenta),
        _ => ConsoleFormat.None,
    };
}
