using Amr.Commands;
using Spectre.Console;

namespace Amr.Repl;

public static class HelpPrinter
{
    public static void PrintReplHelp(IAnsiConsole console)
    {
        var commands = new Table().Border(TableBorder.Simple).HideHeaders().AddColumn("").AddColumn("").AddColumn("");
        foreach (var m in MetaCommands.All)
        {
            commands.AddRow(new Markup($"[magenta]{m.Name}[/]"), new Text(m.Syntax, new Style(Color.Grey)), new Text(m.Description));
        }

        var keys = new Table().Border(TableBorder.Simple).HideHeaders().AddColumn("").AddColumn("");
        keys.AddRow("Tab / Ctrl+Space", "Complete commands, subcommands, keywords and key names");
        keys.AddRow("↑ / ↓", "Command history (type a prefix first to filter)");
        keys.AddRow("Paste", "Multiple pasted lines run as separate commands");
        keys.AddRow("F1", "Show the syntax of the command being typed");
        keys.AddRow("Ctrl+C", "Clear the line, or cancel a running command / subscription");
        keys.AddRow("Ctrl+D", "Exit (on an empty line)");

        console.Write(new Rule("[bold]amr interactive mode[/]").LeftJustified());
        console.MarkupLine("Type any Redis command, e.g. [cyan]SET greeting \"hello world\"[/]. Quote arguments containing spaces.");
        console.MarkupLine("Built-in commands start with [magenta]:[/] so they never clash with Redis commands.");
        console.Write(commands);
        console.Write(keys);
        console.MarkupLine("[grey]Help for a Redis command: [/][magenta]:help[/] [cyan]<command>[/][grey], e.g. :help SET or :help CLIENT LIST[/]");
    }

    public static bool PrintCommandHelp(IAnsiConsole console, CommandCatalog catalog, IReadOnlyList<string> words)
    {
        if (words.Count > 0 && words[0].StartsWith(':'))
        {
            var meta = MetaCommands.Find(words[0]);
            if (meta is null)
            {
                return false;
            }

            console.MarkupLine($"[magenta bold]{meta.Name}[/] {Markup.Escape(meta.Syntax)}");
            console.WriteLine(meta.Description);
            return true;
        }

        var spec = catalog.Resolve(words);
        if (spec is null)
        {
            return false;
        }

        console.MarkupLine($"[bold cyan]{Cli.Ui.Safe(spec.Name)}[/] {Cli.Ui.Safe(spec.Syntax)}");
        if (spec.Summary.Length > 0)
        {
            console.WriteLine(Output.Sanitize.ForTerminal(spec.Summary));
        }

        var facts = new List<string>();
        if (spec.Group.Length > 0)
        {
            facts.Add($"group: {spec.Group}");
        }

        if (spec.Since is not null)
        {
            facts.Add($"since: {spec.Since}");
        }

        if (spec.Flags.Count > 0)
        {
            facts.Add($"flags: {string.Join(", ", spec.Flags)}");
        }

        if (SafetyPolicy.IsDangerous(spec.Name))
        {
            facts.Add("asks for confirmation");
        }

        if (facts.Count > 0)
        {
            console.MarkupLine($"[grey]{Markup.Escape(string.Join(" · ", facts))}[/]");
        }

        if (spec.IsContainer)
        {
            var table = new Table().Border(TableBorder.Simple).HideHeaders().AddColumn("").AddColumn("");
            foreach (var sub in catalog.SubcommandsOf(spec.Name))
            {
                table.AddRow(new Text(Output.Sanitize.ForTerminal(sub.FullSyntax), new Style(Color.Aqua)), new Text(Output.Sanitize.ForTerminal(sub.Summary)));
            }

            console.Write(table);
        }

        var docName = spec.Name.Replace(' ', '-').ToLowerInvariant();
        console.MarkupLine($"[grey]Docs: https://redis.io/docs/latest/commands/{Markup.Escape(docName)}/[/]");
        return true;
    }
}
