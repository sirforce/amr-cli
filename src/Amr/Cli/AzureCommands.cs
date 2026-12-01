using System.CommandLine;
using System.Text.Json;
using Amr.Config;
using Amr.Connection;
using Spectre.Console;

namespace Amr.Cli;

/// <summary><c>amr azure ...</c>: discover caches with Azure Resource Manager.</summary>
internal static class AzureCommands
{
    public static Command Build(GlobalOptions global)
    {
        var azure = new Command("azure", "Discover Azure Managed Redis and Azure Cache for Redis resources.");
        var list = new Command("list", "List caches you can access (all subscriptions unless --subscription / -g is given).");
        foreach (var option in global.Azure.Append(global.Output))
        {
            list.Options.Add(option);
        }

        list.Aliases.Add("ls");
        list.SetAction((r, ct) => CliApp.Guard(global.CreateUi(r), async () =>
        {
            var ui = global.CreateUi(r);
            var o = global.ToConnectionOptions(r);
            var credential = CredentialFactory.Create(new EntraOptions(o.Credential ?? EntraCredentialKind.Auto, o.TenantId, o.ClientId, o.ClientCertificatePath));
            var resolver = new AzureResourceResolver(credential);
            var json = o.Output == OutputFormat.Json;

            ui.Status("Querying Azure Resource Manager...");
            var caches = await RedisSession.WithAuthErrors(async () =>
            {
                var found = new List<AzureCacheInfo>();
                await foreach (var cache in resolver.ListAsync(o.Subscription, o.ResourceGroup, o.AzureDatabase, ct))
                {
                    found.Add(cache);
                }

                return found;
            });

            if (json)
            {
                using var stream = Console.OpenStandardOutput();
                using var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });
                w.WriteStartArray();
                foreach (var c in caches)
                {
                    w.WriteStartObject();
                    w.WriteString("name", c.Name);
                    w.WriteString("kind", c.Kind);
                    w.WriteString("resourceGroup", c.ResourceGroup);
                    w.WriteString("subscription", c.Subscription);
                    w.WriteString("location", c.Location);
                    w.WriteString("host", c.Host);
                    w.WriteNumber("port", c.Port);
                    w.WriteBoolean("tls", c.Tls);
                    if (c.AccessKeysEnabled is { } k)
                    {
                        w.WriteBoolean("accessKeysEnabled", k);
                    }

                    w.WriteString("clusteringPolicy", c.ClusteringPolicy);
                    w.WriteString("sku", c.Sku);
                    w.WriteString("id", c.Id.ToString());
                    w.WriteEndObject();
                }

                w.WriteEndArray();
                w.Flush();
                Console.Out.WriteLine();
                return ExitCodes.Success;
            }

            if (caches.Count == 0)
            {
                ui.Status("No caches found.");
                return ExitCodes.Success;
            }

            var table = new Table().Border(TableBorder.Rounded)
                .AddColumn("name").AddColumn("type").AddColumn("resource group").AddColumn("location")
                .AddColumn("endpoint").AddColumn("sku").AddColumn("access keys");
            foreach (var c in caches.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase))
            {
                table.AddRow(
                    new Text(c.Name, new Style(Color.Aqua)),
                    new Text(c.Kind == AzureResourceResolver.ManagedRedisKind ? "Managed Redis" : "Cache for Redis"),
                    new Text(c.ResourceGroup),
                    new Text(c.Location),
                    new Text($"{c.Host}:{c.Port}"),
                    new Text(c.Sku ?? ""),
                    new Text(c.AccessKeysEnabled switch { true => "enabled", false => "disabled", _ => "?" }));
            }

            ui.Out.Write(table);
            ui.Status("Connect with: amr -R <name> [-g <resource group>]");
            return ExitCodes.Success;
        }));
        azure.Subcommands.Add(list);

        var clearCache = new Command("clear-cache", "Forget cached --resource lookups (they also expire after 7 days).");
        clearCache.SetAction((r, _) => CliApp.Guard(global.CreateUi(r), () =>
        {
            ResourceCache.Default.Clear();
            global.CreateUi(r).Success("Cleared cached Azure lookups");
            return Task.FromResult(ExitCodes.Success);
        }));
        azure.Subcommands.Add(clearCache);
        return azure;
    }
}
