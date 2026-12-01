using System.CommandLine;

namespace Amr.Cli;

/// <summary><c>amr completion &lt;shell&gt;</c>: prints a script that enables Tab completion in the shell.</summary>
internal static class ShellCompletion
{
    // Each script asks amr itself for suggestions via System.CommandLine's [suggest] directive,
    // so completions always match the installed version (options, values, profiles, Redis commands).
    // Completion results are treated strictly as data: never word-split, glob-expanded or evaluated.
    private const string Bash = """
        # amr bash completion. Add to ~/.bashrc:  eval "$(amr completion bash)"
        _amr_complete() {
          local line
          COMPREPLY=()
          while IFS= read -r line; do
            [[ -n "$line" ]] && COMPREPLY+=("$(printf '%q' "$line")")
          done < <(amr "[suggest:${COMP_POINT}]" "${COMP_LINE}" 2>/dev/null)
        }
        complete -o default -o nospace -F _amr_complete amr
        """;

    private const string Zsh = """
        #compdef amr
        # amr zsh completion. Add to ~/.zshrc:  eval "$(amr completion zsh)"
        # Or save it as _amr in a directory on $fpath (Homebrew does this) and zsh loads it on demand.
        _amr_complete() {
          local -a completions
          completions=("${(@f)$(amr "[suggest:${#BUFFER[1,CURSOR]}]" "$BUFFER" 2>/dev/null)}")
          completions=(${completions:#})
          if (( ${#completions} )); then
            compadd -Q -- "${(@q)completions}"
          else
            _files
          fi
        }
        if [[ "${funcstack[1]}" == _amr ]]; then
          _amr_complete "$@"
        else
          (( $+functions[compdef] )) || { autoload -Uz compinit && compinit }
          compdef _amr_complete amr
        fi
        """;

    private const string PowerShell = """
        # amr PowerShell completion. Add to $PROFILE:  amr completion pwsh | Out-String | Invoke-Expression
        Register-ArgumentCompleter -Native -CommandName amr -ScriptBlock {
            param($wordToComplete, $commandAst, $cursorPosition)
            amr "[suggest:$cursorPosition]" "$commandAst" 2>$null | ForEach-Object {
                $text = if ($_ -match '[\s''"`$;&|(){}<>@#,]') { "'" + ($_ -replace "'", "''") + "'" } else { $_ }
                [System.Management.Automation.CompletionResult]::new($text, $_, 'ParameterValue', $_)
            }
        }
        """;

    private const string Fish = """
        # amr fish completion. Add to ~/.config/fish/config.fish:  amr completion fish | source
        complete -c amr -a '(set -l line (commandline -cp); amr "[suggest:"(string length -- $line)"]" "$line" 2>/dev/null | string escape)'
        """;

    public static Command Build()
    {
        var shell = new Argument<string>("shell") { Description = "bash, zsh, pwsh or fish." };
        shell.AcceptOnlyFromAmong("bash", "zsh", "pwsh", "powershell", "fish");
        var command = new Command("completion", "Print a shell script that enables Tab completion for amr.") { shell };
        command.SetAction(r =>
        {
            Console.Out.WriteLine(r.GetValue(shell) switch
            {
                "bash" => Bash,
                "zsh" => Zsh,
                "fish" => Fish,
                _ => PowerShell,
            });
            return ExitCodes.Success;
        });
        return command;
    }
}
