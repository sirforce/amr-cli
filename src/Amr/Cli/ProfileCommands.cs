using System.CommandLine;
using System.Text.Json;
using Amr.Config;
using Amr.Connection;
using Amr.Security;
using Spectre.Console;

namespace Amr.Cli;

/// <summary><c>amr profile ...</c>: manage saved connections.</summary>
internal static class ProfileCommands
{
    public static Command Build(GlobalOptions global, ISecretStore? secrets = null)
    {
        var store = secrets ?? SecretStores.Current;
        var profile = new Command("profile", "Manage saved connection profiles (stored without secrets).");
        profile.Subcommands.Add(List(global));
        profile.Subcommands.Add(Show(global));
        profile.Subcommands.Add(Add(global, store));
        profile.Subcommands.Add(Remove(global, store));
        profile.Subcommands.Add(SetKey(global, store));
        profile.Subcommands.Add(RemoveKey(global, store));
        profile.Subcommands.Add(Default(global));
        return profile;
    }

    private static Argument<string> NameArgument(string description = "Profile name.")
    {
        var argument = new Argument<string>("name") { Description = description };
        argument.CompletionSources.Add(_ => ProfileStore.Default.Load().Profiles.Keys.Select(k => new System.CommandLine.Completions.CompletionItem(k)));
        return argument;
    }

    private static Command List(GlobalOptions global)
    {
        var command = new Command("list", "List saved profiles.") { global.Output };
        command.Aliases.Add("ls");
        command.SetAction((r, _) => CliApp.Guard(global.CreateUi(r), () =>
        {
            var ui = global.CreateUi(r);
            var config = ProfileStore.Default.Load();
            if (config.Profiles.Count == 0)
            {
                ui.Status("No profiles yet. Create one with: amr profile add <name> -H <host> [options]");
                return Task.FromResult(ExitCodes.Success);
            }

            var format = r.GetValue(global.Output);
            var rows = config.Profiles.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase).Select(kv => new
            {
                Name = kv.Key,
                IsDefault = string.Equals(kv.Key, config.DefaultProfile, StringComparison.OrdinalIgnoreCase),
                Target = kv.Value.Host is not null ? kv.Value.Host + (kv.Value.Port is { } port ? $":{port}" : "")
                    : kv.Value.Resource is not null ? $"azure:{kv.Value.Resource}" : kv.Value.ConnectionStringEnv is not null ? $"${kv.Value.ConnectionStringEnv}" : "",
                Auth = kv.Value.Auth is { } au ? EnumNames<AuthMode>.ToName(au) : "auto",
                kv.Value,
            }).ToList();
            if (format == OutputFormat.Json)
            {
                using var stream = new MemoryStream();
                using (var w = new Utf8JsonWriter(stream, Output.ResultFormatter.JsonOptions))
                {
                    w.WriteStartArray();
                    foreach (var row in rows)
                    {
                        w.WriteStartObject();
                        w.WriteString("name", row.Name);
                        w.WriteBoolean("default", row.IsDefault);
                        w.WriteString("target", row.Target);
                        w.WriteString("auth", row.Auth);
                        w.WriteBoolean("readOnly", row.Value.ReadOnly == true);
                        w.WriteBoolean("keyInKeychain", row.Value.AccessKeyInKeychain == true);
                        if (row.Value.Description is not null)
                        {
                            w.WriteString("description", row.Value.Description);
                        }

                        w.WriteEndObject();
                    }

                    w.WriteEndArray();
                }

                Console.Out.WriteLine(System.Text.Encoding.UTF8.GetString(stream.ToArray()));
                return Task.FromResult(ExitCodes.Success);
            }

            if (format == OutputFormat.Raw || (format != OutputFormat.Text && Console.IsOutputRedirected))
            {
                // Tab-separated for scripts: name, default, target, auth.
                foreach (var row in rows)
                {
                    Console.Out.WriteLine($"{row.Name}\t{(row.IsDefault ? "default" : "")}\t{row.Target}\t{row.Auth}");
                }

                return Task.FromResult(ExitCodes.Success);
            }

            var table = new Table().Border(TableBorder.Rounded)
                .AddColumn("name").AddColumn("target").AddColumn("auth").AddColumn("options");
            foreach (var (name, p) in config.Profiles.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
            {
                var isDefault = string.Equals(name, config.DefaultProfile, StringComparison.OrdinalIgnoreCase);
                var target = p.Host is not null ? p.Host + (p.Port is { } port ? $":{port}" : "")
                    : p.Resource is not null ? $"azure: {p.Resource}{(p.ResourceGroup is null ? "" : $" ({p.ResourceGroup})")}"
                    : p.ConnectionStringEnv is not null ? $"${p.ConnectionStringEnv}" : "?";
                var auth = p.Auth is { } a ? EnumNames<AuthMode>.ToName(a) : "auto";
                if (p.Credential is { } c)
                {
                    auth += $" ({EnumNames<EntraCredentialKind>.ToName(c)})";
                }

                var options = new List<string>();
                if (p.ReadOnly == true)
                {
                    options.Add("read-only");
                }

                if (p.AccessKeyEnv is not null)
                {
                    options.Add($"key from ${p.AccessKeyEnv}");
                }

                if (p.AccessKeyInKeychain == true)
                {
                    options.Add("key in keychain");
                }

                if (p.Description is not null)
                {
                    options.Add(p.Description);
                }

                table.AddRow(
                    new Markup(isDefault ? $"[bold green]{Markup.Escape(name)}[/] [grey](default)[/]" : Markup.Escape(name)),
                    new Text(target), new Text(auth), new Text(string.Join(", ", options)));
            }

            ui.Out.Write(table);
            return Task.FromResult(ExitCodes.Success);
        }));
        return command;
    }

    private static Command Show(GlobalOptions global)
    {
        var name = NameArgument();
        var command = new Command("show", "Print a profile as JSON.") { name };
        command.SetAction((r, _) => CliApp.Guard(global.CreateUi(r), () =>
        {
            var config = ProfileStore.Default.Load();
            var profileName = r.GetValue(name)!;
            if (!config.Profiles.TryGetValue(profileName, out var p))
            {
                throw new AmrException($"Profile '{profileName}' not found.", ExitCodes.Usage);
            }

            var single = new AmrConfig { Profiles = { [profileName] = p } };
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(single, ConfigJsonContext.Default.AmrConfig));
            Console.Out.WriteLine(JsonSerializer.Serialize(doc.RootElement.GetProperty("profiles").GetProperty(profileName), ProfileJsonContext.Default.JsonElement));
            return Task.FromResult(ExitCodes.Success);
        }));
        return command;
    }

    private static Command Add(GlobalOptions global, ISecretStore secrets)
    {
        var name = NameArgument("Name for the new profile.");
        var makeDefault = new Option<bool>("--default") { Description = "Use this profile when no server is specified." };
        var description = new Option<string?>("--description") { Description = "A note shown in 'amr profile list'." };
        var keyEnv = new Option<string?>("--access-key-env") { Description = "Environment variable that holds the access key.", HelpName = "VAR" };
        var csEnv = new Option<string?>("--connection-string-env") { Description = "Environment variable that holds the connection string.", HelpName = "VAR" };
        var force = new Option<bool>("--force") { Description = "Overwrite an existing profile." };
        var storeKey = new Option<bool>("--store-key")
        {
            Description = "Prompt for the access key and save it in the OS credential store (Keychain, Credential Manager/DPAPI, libsecret).",
        };
        var command = new Command("add", "Save the connection options given on this command line as a profile.")
        {
            name, makeDefault, description, keyEnv, csEnv, force, storeKey,
        };
        foreach (var option in global.Connection.Where(o => o != global.Profile && o != global.Refresh).Concat([global.Output, global.ReadOnly]))
        {
            command.Options.Add(option);
        }

        name.Validators.Add(r =>
        {
            var value = r.GetValueOrDefault<string>();
            if (value is not null && !IsValidName(value))
            {
                r.AddError($"Invalid profile name '{value}': use 1-64 letters, digits, '.', '_' or '-', starting with a letter or digit.");
            }
        });
        command.Aliases.Add("set");
        command.SetAction((r, ct) => CliApp.Guard(global.CreateUi(r), async () =>
        {
            var ui = global.CreateUi(r);
            var o = global.ToConnectionOptions(r);
            if (o.AccessKey is not null || o.ConnectionString is not null)
            {
                throw new AmrException(
                    "Profiles never store secrets. Use --access-key-env or --connection-string-env to name an environment variable instead, or --resource to fetch keys from Azure.",
                    ExitCodes.Usage);
            }

            if (o.Profile is not null)
            {
                throw new AmrException("Use the positional name, not --profile, when adding a profile.", ExitCodes.Usage);
            }

            var store = ProfileStore.Default;
            var config = store.Load();
            var profileName = r.GetValue(name)!;
            if (config.Profiles.ContainsKey(profileName) && !r.GetValue(force))
            {
                throw new AmrException($"Profile '{profileName}' already exists. Use --force to overwrite it.", ExitCodes.Usage);
            }

            string? host = null;
            int? port = o.Port;
            if (o.Host is not null)
            {
                if (HostNames.LooksLikeConnectionString(o.Host))
                {
                    throw new AmrException("--host must be a host name; use --connection-string-env for connection strings.", ExitCodes.Usage);
                }

                (host, var hostPort) = HostNames.SplitHostPort(o.Host);
                port ??= hostPort;
            }

            var profile = new ConnectionProfile
            {
                Host = host,
                Port = port,
                Tls = o.Tls,
                Auth = o.Auth,
                Credential = o.Credential,
                TenantId = o.TenantId,
                ClientId = o.ClientId,
                ClientCertificatePath = o.ClientCertificatePath,
                User = o.User,
                AccessKeyEnv = r.GetValue(keyEnv),
                ConnectionStringEnv = r.GetValue(csEnv),
                Resource = o.Resource,
                ResourceGroup = o.ResourceGroup,
                Subscription = o.Subscription,
                AzureDatabase = o.AzureDatabase,
                Db = o.Db,
                Resp = o.Resp,
                TimeoutSeconds = o.TimeoutSeconds,
                ReadOnly = o.ReadOnly,
                Output = o.Output,
                Description = r.GetValue(description),
            };

            if (profile.Host is null && profile.Resource is null && profile.ConnectionStringEnv is null)
            {
                throw new AmrException("A profile needs --host, --resource or --connection-string-env.", ExitCodes.Usage);
            }

            // Resolve Azure resources once now so later connections skip the lookup.
            if (profile.Resource is not null && profile.Host is null)
            {
                try
                {
                    ui.Status($"Looking up '{profile.Resource}' in Azure...");
                    var credential = CredentialFactory.Create(new EntraOptions(o.Credential ?? EntraCredentialKind.Auto, o.TenantId, o.ClientId, o.ClientCertificatePath));
                    var info = await RedisSession.WithAuthErrors(() => new AzureResourceResolver(credential)
                        .ResolveAsync(new AzureResourceRef(profile.Resource, profile.ResourceGroup, profile.Subscription, profile.AzureDatabase), ct));
                    profile.Host = info.Host;
                    profile.Port ??= info.Port == HostNames.DefaultPort(HostNames.Classify(info.Host)) ? null : info.Port;
                    profile.ResourceGroup ??= info.ResourceGroup;
                    profile.Subscription ??= info.Subscription;
                    ui.Success($"Found {info.Kind} at {info.Host}:{info.Port}");
                }
                catch (AmrException ex)
                {
                    ui.Warn($"Could not resolve the resource now ({ex.Message}); it will be looked up when you connect.");
                }
            }

            if (r.GetValue(storeKey))
            {
                var key = ui.AskSecret($"Access key for '{profileName}':");
                StoreKey(secrets, profileName, profile, key);
                ui.Success($"Saved the access key in {secrets.Description}");
            }

            // Overwriting: keep a stored key only if it still belongs to the same server.
            if (config.Profiles.TryGetValue(profileName, out var previous) && previous.AccessKeyInKeychain == true && profile.AccessKeyInKeychain != true)
            {
                var sameServer = string.Equals(previous.Host, profile.Host, StringComparison.OrdinalIgnoreCase)
                                 && string.Equals(previous.Resource, profile.Resource, StringComparison.OrdinalIgnoreCase);
                if (sameServer && profile.AccessKeyEnv is null)
                {
                    profile.AccessKeyInKeychain = true;
                    ui.Status("Kept the access key stored for this profile.");
                }
                else
                {
                    secrets.Remove(SecretNames.ProfileAccessKey(profileName));
                    ui.Status("Deleted the access key stored for the previous server.");
                }
            }

            config.Profiles[profileName] = profile;
            if (r.GetValue(makeDefault) || config.Profiles.Count == 1)
            {
                config.DefaultProfile = profileName;
            }

            store.Save(config);
            ui.Success($"Saved profile '{profileName}'{(config.DefaultProfile == profileName ? " (default)" : "")} to {store.Path}");
            return ExitCodes.Success;
        }));
        return command;
    }

    private static Command Remove(GlobalOptions global, ISecretStore secrets)
    {
        var name = NameArgument();
        var command = new Command("remove", "Delete a profile.") { name };
        command.Aliases.Add("rm");
        command.SetAction((r, _) => CliApp.Guard(global.CreateUi(r), () =>
        {
            var store = ProfileStore.Default;
            var config = store.Load();
            var profileName = r.GetValue(name)!;
            if (!config.Profiles.Remove(profileName, out var removed))
            {
                throw new AmrException($"Profile '{profileName}' not found.", ExitCodes.Usage);
            }

            if (removed.AccessKeyInKeychain == true)
            {
                try
                {
                    secrets.Remove(SecretNames.ProfileAccessKey(profileName));
                }
                catch (AmrException ex)
                {
                    global.CreateUi(r).Warn($"Could not delete the stored access key: {ex.Message}");
                }
            }

            if (string.Equals(config.DefaultProfile, profileName, StringComparison.OrdinalIgnoreCase))
            {
                config.DefaultProfile = null;
            }

            store.Save(config);
            global.CreateUi(r).Success($"Removed profile '{profileName}'");
            return Task.FromResult(ExitCodes.Success);
        }));
        return command;
    }

    private static Command SetKey(GlobalOptions global, ISecretStore secrets)
    {
        var name = NameArgument();
        var fromAzure = new Option<bool>("--from-azure")
        {
            Description = "Fetch the key from Azure for the profile's --resource (requires permission to list keys).",
        };
        var fromStdin = new Option<bool>("--stdin") { Description = "Read the key from standard input instead of prompting." };
        var command = new Command("set-key", "Save a profile's access key in the OS credential store.") { name, fromAzure, fromStdin };
        foreach (var option in global.Azure)
        {
            command.Options.Add(option);
        }

        command.SetAction((r, ct) => CliApp.Guard(global.CreateUi(r), async () =>
        {
            var ui = global.CreateUi(r);
            var store = ProfileStore.Default;
            var config = store.Load();
            var profileName = r.GetValue(name)!;
            if (!config.Profiles.TryGetValue(profileName, out var profile))
            {
                throw new AmrException($"Profile '{profileName}' not found.", ExitCodes.Usage);
            }

            string key;
            if (r.GetValue(fromAzure))
            {
                if (profile.Resource is null)
                {
                    throw new AmrException($"Profile '{profileName}' has no --resource to fetch a key for.", ExitCodes.Usage);
                }

                var o = global.ToConnectionOptions(r);
                var credential = CredentialFactory.Create(new EntraOptions(
                    o.Credential ?? profile.Credential ?? EntraCredentialKind.Auto, o.TenantId ?? profile.TenantId, o.ClientId ?? profile.ClientId, o.ClientCertificatePath ?? profile.ClientCertificatePath));
                var resolver = new AzureResourceResolver(credential);
                var resource = new AzureResourceRef(profile.Resource, profile.ResourceGroup, profile.Subscription, profile.AzureDatabase);
                ui.Status($"Fetching the access key for '{profile.Resource}' from Azure...");
                key = await RedisSession.WithAuthErrors(async () =>
                    await resolver.GetAccessKeyAsync(await resolver.ResolveAsync(resource, ct), profile.AzureDatabase, ct));
            }
            else if (r.GetValue(fromStdin))
            {
                using var reader = new StreamReader(CliApp.OpenStdin(), System.Text.Encoding.UTF8);
                key = (await reader.ReadToEndAsync(ct)).Trim();
            }
            else
            {
                key = ui.AskSecret($"Access key for '{profileName}':");
            }

            if (string.IsNullOrWhiteSpace(key))
            {
                throw new AmrException("The access key is empty.", ExitCodes.Usage);
            }

            StoreKey(secrets, profileName, profile, key);
            store.Save(config);
            ui.Success($"Saved the access key for '{profileName}' in {secrets.Description}");
            return ExitCodes.Success;
        }));
        return command;
    }

    private static Command RemoveKey(GlobalOptions global, ISecretStore secrets)
    {
        var name = NameArgument();
        var command = new Command("remove-key", "Delete a profile's access key from the OS credential store.") { name };
        command.SetAction((r, _) => CliApp.Guard(global.CreateUi(r), () =>
        {
            var ui = global.CreateUi(r);
            var store = ProfileStore.Default;
            var config = store.Load();
            var profileName = r.GetValue(name)!;
            if (!config.Profiles.TryGetValue(profileName, out var profile))
            {
                throw new AmrException($"Profile '{profileName}' not found.", ExitCodes.Usage);
            }

            var removed = secrets.Remove(SecretNames.ProfileAccessKey(profileName));
            profile.AccessKeyInKeychain = null;
            store.Save(config);
            ui.Success(removed ? $"Deleted the stored access key for '{profileName}'" : $"No stored access key for '{profileName}'");
            return Task.FromResult(ExitCodes.Success);
        }));
        return command;
    }

    internal static bool IsValidName(string name) =>
        System.Text.RegularExpressions.Regex.IsMatch(name, "^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$");

    private static void StoreKey(ISecretStore secrets, string profileName, ConnectionProfile profile, string key)
    {
        secrets.Set(SecretNames.ProfileAccessKey(profileName), key);
        profile.AccessKeyInKeychain = true;
        profile.AccessKeyEnv = null;
    }

    private static Command Default(GlobalOptions global)
    {
        var name = NameArgument("Profile to use when no server is specified.");
        name.Arity = ArgumentArity.ZeroOrOne;
        var clear = new Option<bool>("--clear") { Description = "Stop using a default profile." };
        var command = new Command("default", "Show or set the default profile.") { name, clear };
        command.SetAction((r, _) => CliApp.Guard(global.CreateUi(r), () =>
        {
            var ui = global.CreateUi(r);
            var store = ProfileStore.Default;
            var config = store.Load();
            var profileName = r.GetValue(name);
            if (r.GetValue(clear))
            {
                config.DefaultProfile = null;
                store.Save(config);
                ui.Success("Cleared the default profile");
            }
            else if (profileName is null)
            {
                if (config.DefaultProfile is null)
                {
                    ui.Status("No default profile.");
                }
                else
                {
                    Console.Out.WriteLine(config.DefaultProfile);
                }
            }
            else if (!config.Profiles.ContainsKey(profileName))
            {
                throw new AmrException($"Profile '{profileName}' not found.", ExitCodes.Usage);
            }
            else
            {
                config.DefaultProfile = profileName;
                store.Save(config);
                ui.Success($"Default profile is now '{profileName}'");
            }

            return Task.FromResult(ExitCodes.Success);
        }));
        return command;
    }
}

[System.Text.Json.Serialization.JsonSourceGenerationOptions(WriteIndented = true)]
[System.Text.Json.Serialization.JsonSerializable(typeof(JsonElement))]
internal sealed partial class ProfileJsonContext : System.Text.Json.Serialization.JsonSerializerContext;
