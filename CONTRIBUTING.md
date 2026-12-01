# Contributing

Thanks for helping improve amr! Bug reports, feature ideas and pull requests are all welcome.

## Build and test

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download) and, for integration tests, Docker.

```sh
dotnet build
dotnet test                                   # unit tests (integration tests are skipped)

eng/start-test-redis.sh                       # standalone on :6399 + 3-shard cluster on :7101-7103
AMR_TEST_REDIS=localhost:6399 AMR_TEST_REDIS_CLUSTER=localhost:7101 dotnet test
AMR_TEST_KEYCHAIN=1 dotnet test               # also exercise the real OS credential store
dotnet test -- --coverage --coverage-output-format cobertura   # coverage report in TestResults/
dotnet run --project src/Amr -- -H localhost -p 6399
```

## Project layout

| Path | Contents |
|---|---|
| `src/Amr/Cli` | Command-line definition, subcommands, output to the user, one-shot and script modes |
| `src/Amr/Connection` | Settings resolution, Entra ID credentials, Azure resource lookup, connecting |
| `src/Amr/Commands` | Tokenizer, command catalog, safety policy, command execution |
| `src/Amr/Repl` | Interactive shell: completion, highlighting, built-in `:` commands |
| `src/Amr/Security` | OS credential store for access keys |
| `src/Amr/Output` | Formatting, byte-exact raw output, terminal sanitizing |
| `packaging/`, `eng/` | Homebrew formula and winget manifest templates, release helper scripts |
| `tests/Amr.Tests` | xUnit tests |

## Updating the embedded command catalog

`src/Amr/Commands/commands.json` is generated from a live server, so that help and completion work before
connecting:

```sh
docker run -d --rm -p 6399:6379 redis:8
dotnet run --project src/Amr -- -H localhost -p 6399 __catalog src/Amr/Commands/commands.json
```

## Guidelines

- The build treats warnings as errors and enforces `.editorconfig`. Run `dotnet build` before pushing.
- Add or update tests with every behavior change.
- Never log, print or persist secrets (keys, tokens, connection strings).
- Keep stdout for results only. Status, prompts and errors go to stderr.
- Releases are cut by pushing a `vX.Y.Z` tag. Update `CHANGELOG.md` first. The release workflow builds
  binaries, publishes the NuGet tool (`NUGET_API_KEY`), updates the Homebrew tap `sirforce/homebrew-tap`
  (`HOMEBREW_TAP_TOKEN`) and submits to winget (`WINGET_TOKEN`); each step is skipped if its secret is unset.
- Run the interactive shell in a real terminal when changing `src/Amr/Repl`: the line editor cannot be
  exercised by automated tests.
