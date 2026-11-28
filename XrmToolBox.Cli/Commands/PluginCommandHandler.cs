using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using McTools.Xrm.Connection;
using XrmToolBox.Cli.Infrastructure;
using XrmToolBox.Core.Configuration;
using XrmToolBox.Core.Connections;
using XrmToolBox.Core.Plugins;
using XrmToolBox.Extensibility;
using XrmToolBox.Extensibility.Interfaces;
using XrmToolBox.Extensibility.Manifest;
using XrmToolBox.ToolLibrary;
using XrmToolBox.ToolLibrary.AppCode;

namespace XrmToolBox.Cli.Commands
{
    public class PluginCommandHandler : ICliCommandHandler
    {
        private static readonly HashSet<string> HostRunConnectionOptions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "connection", "c", "additional-connection", "connection-string", "cs", "url", "auth-type",
            "client-id", "client-secret", "tenant-id", "username", "u", "domain", "password", "p",
            "cert-thumbprint", "impersonate", "use-mfa", "mfa", "secret-stdin", "password-stdin", "no-connection",
            "interactive", "i", "yes", "y", "confirm-text",
            "data", "message", "m"
        };

        public string Name => "plugin";
        public IReadOnlyList<string> Aliases => new[] { "plugins", "library", "tool", "tools", "run" };
        public string Description => "Discover, install, update, uninstall, and headlessly execute XrmToolBox plugins.";

        public void WriteHelp(ICliConsole console)
        {
            console.Out.WriteLine("Usage: xtb plugin <subcommand> [options]");
            console.Out.WriteLine("   or: xtb run <plugin-or-command> [subcommand] [connection-options] [-- <plugin-args>]");
            console.Out.WriteLine();
            console.Out.WriteLine("Subcommands:");
            console.Out.WriteLine("  list      [--search <text>] [--category <cat>] [--cli-only] [--include-hidden]  List installed plugins");
            console.Out.WriteLine("  search    [<query>] [--category <cat>] [--mvp] [--open-source] [--updates-only]  Search Tool Library");
            console.Out.WriteLine("  info      <name-or-nuget-id>                                                   Show plugin details & CLI commands");
            console.Out.WriteLine("  install   <name-or-nuget-id> [--version <ver>] [--accept-license] [--defer-restart]");
            console.Out.WriteLine("  update    [<name-or-nuget-id> | --all] [--accept-license] [--defer-restart]");
            console.Out.WriteLine("  uninstall <name-or-nuget-id> [--yes] [--defer-restart]");
            console.Out.WriteLine("  rescan                                                                         Force MEF rescan & rebuild manifest.json");
            console.Out.WriteLine("  run       <plugin-or-command> [subcmd] [conn-opts] [-i] [-- <plugin-args>]  Execute or interact with CLI plugin");
            console.Out.WriteLine("  invoke    <name-or-id> [conn-opts] [--action <method>] [--message <data>] [--timeout <sec>]");
            console.Out.WriteLine("  open-gui  <name-or-id> [--connection <name>]                                   Launch desktop XrmToolBox.exe");
        }

        public async Task<int> ExecuteAsync(ParsedCliArgs args, CliRuntimeServices services, CancellationToken cancellationToken)
        {
            // Support protocol URI or top-level 'run' alias
            if (args.Positionals.Count == 0 && !string.IsNullOrWhiteSpace(args.Global.ProtocolPlugin))
            {
                return await ExecuteRunOrInvokeProtocolAsync(args, services, cancellationToken);
            }

            if (args.Positionals.Count > 0 && string.Equals(args.Positionals[0], "run", StringComparison.OrdinalIgnoreCase))
            {
                return await ExecuteRunAsync(args, services, argStartIndex: 1, cancellationToken);
            }

            if (args.Positionals.Count < 2 || (args.Global.HelpRequested && args.Positionals.Count < 3 && !string.Equals(args.Positionals.ElementAtOrDefault(1), "run", StringComparison.OrdinalIgnoreCase)))
            {
                WriteHelp(services.Console);
                return args.Positionals.Count < 2 && !args.Global.HelpRequested ? ExitCodes.InvalidArguments : ExitCodes.Success;
            }

            var sub = args.Positionals[1].ToLowerInvariant();
            switch (sub)
            {
                case "list":
                case "ls":
                    return ExecuteList(args, services);
                case "search":
                case "find":
                    return await ExecuteSearchAsync(args, services, cancellationToken);
                case "info":
                case "show":
                    return await ExecuteInfoAsync(args, services, cancellationToken);
                case "install":
                case "add":
                    return await ExecuteInstallAsync(args, services, cancellationToken);
                case "update":
                case "upgrade":
                    return await ExecuteUpdateAsync(args, services, cancellationToken);
                case "uninstall":
                case "remove":
                case "rm":
                    return await ExecuteUninstallAsync(args, services, cancellationToken);
                case "rescan":
                    return ExecuteRescan(args, services);
                case "run":
                    return await ExecuteRunAsync(args, services, argStartIndex: 2, cancellationToken);
                case "invoke":
                    return await ExecuteInvokeAsync(args, services, cancellationToken);
                case "open-gui":
                    return ExecuteOpenGui(args, services);
                default:
                    services.Console.Error.WriteLine($"Unknown plugin subcommand '{sub}'.");
                    WriteHelp(services.Console);
                    return ExitCodes.InvalidArguments;
            }
        }

        private async Task<int> ExecuteRunOrInvokeProtocolAsync(ParsedCliArgs args, CliRuntimeServices services, CancellationToken ct)
        {
            var identifier = args.Global.ProtocolPlugin;
            services.PluginCatalog.RecomposeIsolated(forceFullScan: false);
            services.SecurityChecker.LoadAllowedPlugins();

            var cliReg = services.PluginCatalog.FindCliPlugin(identifier, services.SecurityChecker);
            if (cliReg != null)
            {
                args.Positionals.Add("run");
                args.Positionals.Add(identifier);
                return await ExecuteRunAsync(args, services, argStartIndex: 1, ct);
            }

            args.Positionals.Add("plugin");
            args.Positionals.Add("invoke");
            args.Positionals.Add(identifier);
            return await ExecuteInvokeAsync(args, services, ct);
        }

        private int ExecuteList(ParsedCliArgs args, CliRuntimeServices services)
        {
            services.PluginCatalog.RecomposeIsolated(forceFullScan: false);
            services.SecurityChecker.LoadAllowedPlugins();
            var settings = services.SettingsService.Load();

            var search = args.GetOption("search", "s");
            var category = args.GetOption("category");
            var cliOnly = args.HasFlag("cli-only");
            var includeHidden = args.HasFlag("include-hidden");

            var plugins = services.PluginCatalog.ValidatedPluginsExt
                .Where(p => services.SecurityChecker.IsPluginAllowed(p.Metadata.PluginType))
                .Where(p => includeHidden || !settings.HiddenPlugins.Contains(p.Metadata.Name))
                .ToList();

            if (!string.IsNullOrWhiteSpace(search))
            {
                plugins = plugins.Where(p =>
                    (p.Metadata.Name ?? string.Empty).IndexOf(search, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    (p.Metadata.Description ?? string.Empty).IndexOf(search, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    (p.Metadata.Company ?? string.Empty).IndexOf(search, StringComparison.OrdinalIgnoreCase) >= 0)
                    .ToList();
            }

            if (!string.IsNullOrWhiteSpace(category))
            {
                plugins = plugins.Where(p =>
                    p.Metadata.Categories != null &&
                    p.Metadata.Categories.Any(c => string.Equals(c, category, StringComparison.OrdinalIgnoreCase)))
                    .ToList();
            }

            if (cliOnly)
            {
                plugins = plugins.Where(p => (p.Metadata as PluginMetadata)?.SupportsCli ?? false).ToList();
            }

            plugins = plugins.OrderBy(p => p.Metadata.Name, StringComparer.OrdinalIgnoreCase).ToList();

            var payload = plugins.Select(p =>
            {
                var meta = p.Metadata as PluginMetadata;
                return new
                {
                    p.Metadata.Name,
                    p.Metadata.Version,
                    p.Metadata.Id,
                    p.Metadata.Company,
                    SupportsCli = meta?.SupportsCli ?? false,
                    CliCommandName = meta?.CliCommandName,
                    NoConnectionRequired = p.Metadata.Interfaces?.Contains(nameof(INoConnectionRequired)) ?? false,
                    p.Metadata.AssemblyFilename
                };
            }).ToList();

            OutputFormatter.WriteData(
                services.Console,
                args.Global.Format,
                payload,
                new[] { "Name", "Version", "Author", "CLI", "Command" },
                payload.Select(p => new[]
                {
                    p.Name ?? string.Empty,
                    p.Version ?? string.Empty,
                    p.Company ?? string.Empty,
                    p.SupportsCli ? "Yes" : "No",
                    p.CliCommandName ?? string.Empty
                }));

            if (services.PluginCatalog.ValidationErrors.Any())
            {
                WriteValidationWarnings(args, services);
            }

            return ExitCodes.Success;
        }

        private async Task<int> ExecuteSearchAsync(ParsedCliArgs args, CliRuntimeServices services, CancellationToken ct)
        {
            var query = args.Positionals.Count > 2 ? args.Positionals[2] : args.GetOption("search", "s", "query");
            var category = args.GetOption("category");
            var mvpOnly = args.HasFlag("mvp");
            var openSourceOnly = args.HasFlag("open-source");
            var updatesOnly = args.HasFlag("updates-only");

            var store = services.CreateToolLibrary();
            await store.LoadTools(fromStorePortal: false);

            var tools = (store.XrmToolBoxPlugins?.Plugins ?? new List<XtbPlugin>()).AsEnumerable();

            if (!string.IsNullOrWhiteSpace(query))
            {
                tools = tools.Where(t =>
                    (t.Name ?? string.Empty).IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    (t.Description ?? string.Empty).IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    (t.Authors ?? string.Empty).IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    (t.NugetId ?? string.Empty).IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0);
            }

            if (!string.IsNullOrWhiteSpace(category))
            {
                tools = tools.Where(t => t.Categories.Any(c => string.Equals(c, category, StringComparison.OrdinalIgnoreCase)));
            }

            if (mvpOnly)
            {
                tools = tools.Where(t => t.Contact?.IsMvp == true);
            }

            if (openSourceOnly)
            {
                tools = tools.Where(t => t.IsOpenSource == true);
            }

            if (updatesOnly)
            {
                tools = tools.Where(t => t.Action == PackageInstallAction.Update);
            }

            var list = tools.OrderBy(t => t.CleanedName ?? t.Name, StringComparer.OrdinalIgnoreCase).ToList();
            var payload = list.Select(t => new
            {
                t.Name,
                t.NugetId,
                LatestVersion = t.Version,
                InstalledVersion = t.CurrentVersion?.ToString(),
                Status = t.Action.ToString(),
                Compatibility = t.Compatibilty.ToString(),
                t.Authors,
                t.TotalDownloadCount,
                Categories = t.Categories
            }).ToList();

            OutputFormatter.WriteData(
                services.Console,
                args.Global.Format,
                payload,
                new[] { "Name", "NugetId", "Latest", "Installed", "Status", "Authors" },
                payload.Select(p => new[]
                {
                    p.Name ?? string.Empty,
                    p.NugetId ?? string.Empty,
                    p.LatestVersion ?? string.Empty,
                    p.InstalledVersion ?? "-",
                    p.Status,
                    p.Authors ?? string.Empty
                }));

            return ExitCodes.Success;
        }

        private async Task<int> ExecuteInfoAsync(ParsedCliArgs args, CliRuntimeServices services, CancellationToken ct)
        {
            var identifier = args.Positionals.Count > 2 ? args.Positionals[2] : args.GetOption("name", "id");
            if (string.IsNullOrWhiteSpace(identifier))
            {
                services.Console.Error.WriteLine("Plugin name, CLI command, ID, or NuGet ID is required.");
                return ExitCodes.InvalidArguments;
            }

            services.SecurityChecker.LoadAllowedPlugins();
            services.PluginCatalog.RecomposeIsolated(forceFullScan: false);
            WriteValidationWarnings(args, services);
            var local = services.PluginCatalog.FindPlugin(identifier);

            if (local != null && !services.SecurityChecker.IsPluginAllowed(local.Metadata.PluginType))
            {
                services.Console.Error.WriteLine($"Plugin '{local.Metadata.Name}' is restricted by IT policy.");
                return ExitCodes.SecurityRestricted;
            }

            XtbPlugin remote = null;
            try
            {
                var store = services.CreateToolLibrary();
                await store.LoadTools(fromStorePortal: false);
                remote = FindRemotePlugin(store, identifier);
            }
            catch
            {
                // Allow offline info for installed plugins
            }

            if (local == null && remote == null)
            {
                services.Console.Error.WriteLine($"Plugin '{identifier}' was not found locally or in the Tool Library.");
                return ExitCodes.NotFound;
            }

            var meta = local?.Metadata as PluginMetadata;
            IReadOnlyList<CliCommandDescriptor> cliCommands = Array.Empty<CliCommandDescriptor>();
            if (local != null && (meta?.SupportsCli == true))
            {
                try
                {
                    if (CliPluginResolver.TryResolve(local.Value, out var cliPlugin))
                    {
                        cliCommands = cliPlugin.GetCliCommands() ?? Array.Empty<CliCommandDescriptor>();
                    }
                }
                catch { }
            }

            var payload = new
            {
                Name = local?.Metadata.Name ?? remote?.Name,
                Installed = local != null,
                InstalledVersion = local?.Metadata.Version,
                PluginId = local?.Metadata.Id,
                PluginType = local?.Metadata.PluginType,
                AssemblyFilename = local?.Metadata.AssemblyFilename,
                SupportsCli = meta?.SupportsCli ?? false,
                SupportsInteractiveCli = meta?.SupportsInteractiveCli ?? false,
                CliCommandName = meta?.CliCommandName,
                CliCommands = cliCommands,
                NugetId = remote?.NugetId,
                RemoteVersion = remote?.Version,
                Authors = remote?.Authors ?? local?.Metadata.Company,
                Description = remote?.Description ?? local?.Metadata.Description,
                ProjectUrl = remote?.ProjectUrl,
                LicenseUrl = remote?.LicenseUrl,
                RequireLicenseAcceptance = remote?.RequireLicenseAcceptance ?? false,
                Compatibility = remote?.Compatibilty.ToString(),
                Action = remote?.Action.ToString(),
                Files = remote?.Files
            };

            OutputFormatter.WriteObject(
                services.Console,
                args.Global.Format,
                payload,
                new[]
                {
                    new KeyValuePair<string, string>("Name", payload.Name),
                    new KeyValuePair<string, string>("Installed", payload.Installed.ToString()),
                    new KeyValuePair<string, string>("InstalledVersion", payload.InstalledVersion ?? "-"),
                    new KeyValuePair<string, string>("RemoteVersion", payload.RemoteVersion ?? "-"),
                    new KeyValuePair<string, string>("NugetId", payload.NugetId ?? "-"),
                    new KeyValuePair<string, string>("Authors", payload.Authors ?? string.Empty),
                    new KeyValuePair<string, string>("SupportsCli", payload.SupportsCli.ToString()),
                    new KeyValuePair<string, string>("CliCommandName", payload.CliCommandName ?? "-"),
                    new KeyValuePair<string, string>("ProjectUrl", payload.ProjectUrl ?? string.Empty),
                    new KeyValuePair<string, string>("Description", payload.Description ?? string.Empty)
                });

            if (args.Global.Format == OutputFormat.Table && cliCommands.Count > 0)
            {
                services.Console.Out.WriteLine();
                services.Console.Out.WriteLine("CLI Commands:");
                foreach (var cmd in cliCommands)
                {
                    services.Console.Out.WriteLine($"  {cmd.Name,-18} {cmd.Description}");
                }
            }

            return ExitCodes.Success;
        }

        private async Task<int> ExecuteInstallAsync(ParsedCliArgs args, CliRuntimeServices services, CancellationToken ct)
        {
            var identifier = args.Positionals.Count > 2 ? args.Positionals[2] : args.GetOption("name", "id");
            if (string.IsNullOrWhiteSpace(identifier))
            {
                services.Console.Error.WriteLine("Plugin name or NuGet ID is required.");
                return ExitCodes.InvalidArguments;
            }

            var store = services.CreateToolLibrary();
            await store.LoadTools(fromStorePortal: false);

            var plugin = FindRemotePlugin(store, identifier);
            if (plugin == null)
            {
                services.Console.Error.WriteLine($"Plugin '{identifier}' was not found in the Tool Library.");
                return ExitCodes.NotFound;
            }

            if (plugin.Compatibilty != CompatibleState.Compatible)
            {
                services.Console.Error.WriteLine($"Plugin '{plugin.Name}' is incompatible ({plugin.Compatibilty}, minimal XrmToolBox version: {plugin.MinimalXrmToolBoxVersion}).");
                return ExitCodes.GeneralError;
            }

            if ((plugin.RequireLicenseAcceptance ?? false) && !args.HasFlag("accept-license"))
            {
                if (args.Global.NonInteractive || !services.Console.Confirm($"Plugin '{plugin.Name}' requires license acceptance ({plugin.LicenseUrl}). Accept?"))
                {
                    services.Console.Error.WriteLine("License acceptance declined. Pass --accept-license to install non-interactively.");
                    return ExitCodes.InvalidArguments;
                }
            }

            var applyImmediately = !args.HasFlag("defer-restart");
            var targetVersion = args.GetOption("version");
            var result = store.InstallPackagesHeadless(new[] { plugin }, applyImmediately: applyImmediately, targetVersion: targetVersion);

            if (!result.RequiresRestart && applyImmediately && result.InstalledPlugins.Count > 0)
            {
                services.PluginCatalog.RecomposeIsolated(forceFullScan: true);
                WriteValidationWarnings(args, services);
            }

            if (args.Global.Format == OutputFormat.Json)
            {
                OutputFormatter.WriteObject(services.Console, OutputFormat.Json, result, Array.Empty<KeyValuePair<string, string>>());
            }
            else if (!args.Global.Quiet)
            {
                foreach (var name in result.InstalledPlugins)
                {
                    services.Console.Out.WriteLine($"Installed '{name}' ({targetVersion ?? plugin.Version}).");
                }
                foreach (var name in result.DeferredRestartPlugins)
                {
                    services.Console.Out.WriteLine($"Staged '{name}' in Update.xml (will complete when XrmToolBox next starts).");
                }
            }

            foreach (var err in result.Errors)
            {
                services.Console.Error.WriteLine(err);
            }

            if (!result.Succeeded) return ExitCodes.GeneralError;
            if (result.RequiresRestart && applyImmediately) return ExitCodes.RestartRequired;
            return ExitCodes.Success;
        }

        private async Task<int> ExecuteUpdateAsync(ParsedCliArgs args, CliRuntimeServices services, CancellationToken ct)
        {
            var updateAll = args.HasFlag("all");
            var identifier = args.Positionals.Count > 2 ? args.Positionals[2] : args.GetOption("name", "id");
            if (!updateAll && string.IsNullOrWhiteSpace(identifier))
            {
                services.Console.Error.WriteLine("Specify a plugin name/NuGet ID or pass --all.");
                return ExitCodes.InvalidArguments;
            }

            var store = services.CreateToolLibrary();
            await store.LoadTools(fromStorePortal: false);

            List<XtbPlugin> targets;
            if (updateAll)
            {
                targets = store.XrmToolBoxPlugins.Plugins
                    .Where(p => p.Action == PackageInstallAction.Update && p.Compatibilty == CompatibleState.Compatible)
                    .ToList();
            }
            else
            {
                var found = FindRemotePlugin(store, identifier);
                if (found == null)
                {
                    services.Console.Error.WriteLine($"Plugin '{identifier}' was not found in the Tool Library.");
                    return ExitCodes.NotFound;
                }
                targets = found.Action == PackageInstallAction.Update
                    ? new List<XtbPlugin> { found }
                    : new List<XtbPlugin>();
            }

            if (targets.Count == 0)
            {
                if (args.Global.Format == OutputFormat.Json)
                {
                    OutputFormatter.WriteObject(services.Console, OutputFormat.Json, new ToolInstallResult(), Array.Empty<KeyValuePair<string, string>>());
                }
                else if (!args.Global.Quiet)
                {
                    services.Console.Out.WriteLine("All targeted plugins are already up to date.");
                }
                return ExitCodes.Success;
            }

            var needsLicense = targets.Where(p => p.RequireLicenseAcceptance ?? false).ToList();
            if (needsLicense.Count > 0 && !args.HasFlag("accept-license"))
            {
                var names = string.Join(", ", needsLicense.Select(p => p.Name));
                if (args.Global.NonInteractive || !services.Console.Confirm($"Accept license terms for: {names}?"))
                {
                    services.Console.Error.WriteLine("License acceptance declined. Pass --accept-license to update non-interactively.");
                    return ExitCodes.InvalidArguments;
                }
            }

            var applyImmediately = !args.HasFlag("defer-restart");
            var result = store.InstallPackagesHeadless(targets, applyImmediately: applyImmediately);

            if (!result.RequiresRestart && applyImmediately && result.InstalledPlugins.Count > 0)
            {
                services.PluginCatalog.RecomposeIsolated(forceFullScan: true);
                WriteValidationWarnings(args, services);
            }

            if (args.Global.Format == OutputFormat.Json)
            {
                OutputFormatter.WriteObject(services.Console, OutputFormat.Json, result, Array.Empty<KeyValuePair<string, string>>());
            }
            else if (!args.Global.Quiet)
            {
                foreach (var name in result.InstalledPlugins)
                {
                    services.Console.Out.WriteLine($"Updated '{name}'.");
                }
                foreach (var name in result.DeferredRestartPlugins)
                {
                    services.Console.Out.WriteLine($"Staged update for '{name}' in Update.xml.");
                }
            }

            foreach (var err in result.Errors)
            {
                services.Console.Error.WriteLine(err);
            }

            if (!result.Succeeded) return ExitCodes.GeneralError;
            if (result.RequiresRestart && applyImmediately) return ExitCodes.RestartRequired;
            return ExitCodes.Success;
        }

        private async Task<int> ExecuteUninstallAsync(ParsedCliArgs args, CliRuntimeServices services, CancellationToken ct)
        {
            var identifier = args.Positionals.Count > 2 ? args.Positionals[2] : args.GetOption("name", "id");
            if (string.IsNullOrWhiteSpace(identifier))
            {
                services.Console.Error.WriteLine("Plugin name or NuGet ID is required.");
                return ExitCodes.InvalidArguments;
            }

            var store = services.CreateToolLibrary();
            await store.LoadTools(fromStorePortal: false);

            var plugin = FindRemotePlugin(store, identifier);
            if (plugin == null)
            {
                services.Console.Error.WriteLine($"Plugin '{identifier}' was not found in the Tool Library catalog.");
                return ExitCodes.NotFound;
            }

            if (!args.HasFlag("yes", "y"))
            {
                if (args.Global.NonInteractive || !services.Console.Confirm($"Uninstall '{plugin.Name}'?"))
                {
                    services.Console.Error.WriteLine("Operation cancelled. Pass --yes to confirm non-interactively.");
                    return ExitCodes.InvalidArguments;
                }
            }

            var applyImmediately = !args.HasFlag("defer-restart");
            var result = store.UninstallPluginsHeadless(new[] { plugin }, applyImmediately: applyImmediately);

            if (!result.RequiresRestart && applyImmediately && result.RemovedFiles.Count > 0)
            {
                services.PluginCatalog.RecomposeIsolated(forceFullScan: true);
                WriteValidationWarnings(args, services);
            }

            if (args.Global.Format == OutputFormat.Json)
            {
                OutputFormatter.WriteObject(services.Console, OutputFormat.Json, result, Array.Empty<KeyValuePair<string, string>>());
            }
            else if (!args.Global.Quiet)
            {
                services.Console.Out.WriteLine($"Uninstalled '{plugin.Name}': removed {result.RemovedFiles.Count} file(s), deferred {result.DeferredFiles.Count}, skipped {result.ConflictedSkippedFiles.Count} shared file(s).");
            }

            foreach (var err in result.Errors)
            {
                services.Console.Error.WriteLine(err);
            }

            if (!result.Succeeded) return ExitCodes.GeneralError;
            if (result.RequiresRestart && applyImmediately) return ExitCodes.RestartRequired;
            return ExitCodes.Success;
        }

        private int ExecuteRescan(ParsedCliArgs args, CliRuntimeServices services)
        {
            services.PluginCatalog.RecomposeIsolated(forceFullScan: true);

            var count = services.PluginCatalog.ValidatedPluginsExt.Count();
            var cliCount = services.PluginCatalog.ValidatedPluginsExt
                .Count(p => ((p.Metadata as PluginMetadata)?.SupportsCli ?? false) &&
                            services.SecurityChecker.IsPluginAllowed(p.Metadata.PluginType));

            var payload = new
            {
                PluginCount = count,
                CliPluginCount = cliCount,
                ValidationErrors = services.PluginCatalog.ValidationErrors,
                ManifestPath = Path.Combine(Paths.PluginsPath, ManifestLoader.ManifestFilename)
            };

            OutputFormatter.WriteObject(
                services.Console,
                args.Global.Format,
                payload,
                new[]
                {
                    new KeyValuePair<string, string>("PluginCount", count.ToString()),
                    new KeyValuePair<string, string>("CliPluginCount", cliCount.ToString()),
                    new KeyValuePair<string, string>("ValidationErrors", payload.ValidationErrors.Count.ToString()),
                    new KeyValuePair<string, string>("ManifestPath", payload.ManifestPath)
                });

            WriteValidationWarnings(args, services);

            return ExitCodes.Success;
        }

        private async Task<int> ExecuteRunAsync(ParsedCliArgs args, CliRuntimeServices services, int argStartIndex, CancellationToken ct)
        {
            var identifier = args.Positionals.Count > argStartIndex ? args.Positionals[argStartIndex] : args.GetOption("plugin");
            if (string.IsNullOrWhiteSpace(identifier))
            {
                services.Console.Error.WriteLine("Usage: xtb plugin run <plugin-or-command> [subcommand] [connection-options] [-- <plugin-args>]");
                return ExitCodes.InvalidArguments;
            }

            services.SecurityChecker.LoadAllowedPlugins();
            services.PluginCatalog.RecomposeIsolated(forceFullScan: false);
            WriteValidationWarnings(args, services);

            var reg = services.PluginCatalog.FindCliPlugin(identifier, services.SecurityChecker);
            if (reg == null)
            {
                var existing = services.PluginCatalog.FindPlugin(identifier);
                if (existing != null && !services.SecurityChecker.IsPluginAllowed(existing.Metadata.PluginType))
                {
                    services.Console.Error.WriteLine($"Plugin '{existing.Metadata.Name}' is restricted by IT policy.");
                    return ExitCodes.SecurityRestricted;
                }

                if (existing != null)
                {
                    services.Console.Error.WriteLine($"Plugin '{existing.Metadata.Name}' does not implement IXrmToolBoxCliPlugin. Try 'xtb plugin invoke \"{existing.Metadata.Name}\"' for best-effort WinForms host execution.");
                    return ExitCodes.NotFound;
                }

                services.Console.Error.WriteLine($"CLI plugin '{identifier}' was not found.");
                return ExitCodes.NotFound;
            }

            var descriptors = reg.CliPlugin.GetCliCommands() ?? Array.Empty<CliCommandDescriptor>();
            var declaredOptionNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var declaredFlagNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var d in descriptors)
            {
                if (d?.Options == null) continue;
                foreach (var o in d.Options)
                {
                    if (!string.IsNullOrWhiteSpace(o?.Name))
                    {
                        declaredOptionNames.Add(o.Name);
                        if (o.IsFlag) declaredFlagNames.Add(o.Name);
                    }
                    if (!string.IsNullOrWhiteSpace(o?.ShortName))
                    {
                        declaredOptionNames.Add(o.ShortName);
                        if (o.IsFlag) declaredFlagNames.Add(o.ShortName);
                    }
                }
            }

            if (declaredFlagNames.Count > 0 && args.RawArgs != null)
            {
                args = CliParser.Parse(args.RawArgs, declaredFlagNames);
            }

            if (args.Global.HelpRequested)
            {
                WritePluginCliHelp(services.Console, reg, descriptors);
                return ExitCodes.Success;
            }

            var passthroughPos = args.PassthroughPositionals;
            var hostSubPos = args.Positionals.Skip(argStartIndex + 1).ToList();
            var subCommand = passthroughPos.FirstOrDefault() ?? hostSubPos.FirstOrDefault() ?? string.Empty;

            var matchedDesc = descriptors.FirstOrDefault(d => string.Equals(d.Name, subCommand, StringComparison.OrdinalIgnoreCase))
                           ?? (string.IsNullOrEmpty(subCommand) ? descriptors.FirstOrDefault() : null);

            var effectiveFormat = args.Global.Format;
            if (effectiveFormat == OutputFormat.Table &&
                args.PassthroughOptions.TryGetValue("json", out var passthroughJson) &&
                !string.Equals(passthroughJson, "false", StringComparison.OrdinalIgnoreCase))
            {
                effectiveFormat = OutputFormat.Json;
            }

            var explicitInteractive = args.HasFlag("interactive", "i");
            var implicitInteractive = string.IsNullOrWhiteSpace(subCommand)
                && effectiveFormat != OutputFormat.Json
                && !args.Global.NonInteractive
                && !services.Console.IsInputRedirected
                && (reg.CliPlugin is IXrmToolBoxInteractiveCliPlugin);
            var interactiveMode = explicitInteractive || implicitInteractive;

            if (interactiveMode && args.Global.NonInteractive)
            {
                services.Console.Error.WriteLine("Interactive mode (-i / --interactive) cannot be combined with --non-interactive.");
                return ExitCodes.InvalidArguments;
            }

            if (string.IsNullOrWhiteSpace(subCommand) && !interactiveMode && descriptors.Count > 1 && !(reg.CliPlugin is IXrmToolBoxInteractiveCliPlugin))
            {
                WritePluginCliHelp(services.Console, reg, descriptors);
                return ExitCodes.Success;
            }

            var hasConnArgs = ConnectionArgumentHelper.HasConnectionArguments(args);
            var requiresConnectionUpFront = !args.HasFlag("no-connection") && (
                interactiveMode
                    ? hasConnArgs
                    : (hasConnArgs || (matchedDesc != null
                        ? matchedDesc.RequiresConnection
                        : !(reg.CliPlugin is INoConnectionRequired ||
                            (reg.PluginMetadata?.Metadata.Interfaces?.Contains(nameof(INoConnectionRequired)) ?? false)))));

            var includeConnectionFileOption = !declaredOptionNames.Contains("file");
            ConnectedOrganizationResult primary = null;
            if (requiresConnectionUpFront)
            {
                try
                {
                    primary = await ConnectionArgumentHelper.ConnectAsync(services, args, ct, includeFileOption: includeConnectionFileOption);
                }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    services.Console.Error.WriteLine($"Connection failed: {ex.Message}");
                    return ExitCodes.ConnectionFailed;
                }
            }

            var additionalConnections = new List<ConnectionDetail>();
            foreach (var addConn in args.GetAllOptions("additional-connection"))
            {
                try
                {
                    var res = await ConnectionArgumentHelper.ConnectAsync(services, args, ct, addConn, includeFileOption: includeConnectionFileOption);
                    if (res?.ConnectionDetail != null)
                    {
                        additionalConnections.Add(res.ConnectionDetail);
                    }
                }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    services.Console.Error.WriteLine($"Additional connection '{addConn}' failed: {ex.Message}");
                    return ExitCodes.ConnectionFailed;
                }
            }

            var pluginOptions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kvp in args.Options)
            {
                var isHostOnly = HostRunConnectionOptions.Contains(kvp.Key) ||
                    (string.Equals(kvp.Key, "file", StringComparison.OrdinalIgnoreCase) && !declaredOptionNames.Contains("file"));
                if (!isHostOnly && kvp.Value.Count > 0)
                {
                    pluginOptions[kvp.Key] = kvp.Value[kvp.Value.Count - 1];
                }
            }
            foreach (var kvp in args.PassthroughOptions)
            {
                pluginOptions[kvp.Key] = kvp.Value;
            }

            var remainingArgs = new List<string>();
            if (passthroughPos.Count > 0)
            {
                remainingArgs.AddRange(passthroughPos.Skip(1));
            }
            else if (hostSubPos.Count > 1)
            {
                remainingArgs.AddRange(hostSubPos.Skip(1));
            }

            var interaction = new ConsoleCliInteraction(
                services.Console,
                effectiveFormat,
                args.Global.NonInteractive,
                args.HasFlag("yes", "y"),
                args.Global.Quiet,
                args.GetOption("confirm-text"));

            var execContext = new CliExecutionContext
            {
                Service = primary?.Service,
                ConnectionDetail = primary?.ConnectionDetail,
                AdditionalConnections = additionalConnections,
                Command = subCommand,
                Options = pluginOptions,
                Arguments = remainingArgs,
                RawPayload = args.GetOption("data", "message", "m") ?? args.Global.ProtocolData,
                JsonOutput = effectiveFormat == OutputFormat.Json,
                Quiet = args.Global.Quiet,
                Verbose = args.Global.Verbose,
                OutputFormat = interaction.OutputFormat,
                NonInteractive = interaction.NonInteractive,
                AutoConfirm = interaction.AutoConfirm,
                ConfirmText = args.GetOption("confirm-text"),
                InteractiveRequested = interactiveMode,
                Interaction = interaction,
                Input = services.Console.In,
                Output = services.Console.Out,
                Error = services.Console.Error,
                Logger = new LogManager(reg.CliPlugin.GetType(), primary?.ConnectionDetail),
                ReportProgress = (msg, pct) => interaction.ReportProgress(msg, pct)
            };

            async Task<bool> ConnectOrSwitchAsync(string targetConn, bool forceSwitch, CancellationToken token)
            {
                if (execContext.Service != null && !forceSwitch)
                {
                    return true;
                }

                try
                {
                    var res = await ConnectionArgumentHelper.ConnectAsync(services, args, token, targetConn, includeFileOption: includeConnectionFileOption);
                    if (res?.Service == null)
                    {
                        return false;
                    }

                    execContext.Service = res.Service;
                    execContext.ConnectionDetail = res.ConnectionDetail;
                    execContext.Logger = new LogManager(reg.CliPlugin.GetType(), res.ConnectionDetail);
                    return true;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    interaction.WriteNotice(CliNoticeSeverity.Error, $"Connection failed: {ex.Message}");
                    return false;
                }
            }

            execContext.ConnectHandler = (reason, token) =>
            {
                if (!string.IsNullOrWhiteSpace(reason) && !args.Global.Quiet && execContext.Service == null)
                {
                    interaction.WriteNotice(CliNoticeSeverity.Info, reason);
                }
                return ConnectOrSwitchAsync(null, forceSwitch: false, token);
            };
            execContext.SwitchConnectionHandler = (targetConn, token) => ConnectOrSwitchAsync(targetConn, forceSwitch: true, token);

            int exitCode;
            if (interactiveMode)
            {
                exitCode = reg.CliPlugin is IXrmToolBoxInteractiveCliPlugin interactivePlugin
                    ? await interactivePlugin.RunInteractiveAsync(execContext, ct)
                    : await RunBuiltInInteractiveMenuAsync(reg, descriptors, execContext, ct);
            }
            else
            {
                exitCode = await reg.CliPlugin.ExecuteCliAsync(execContext, ct);
            }

            if (exitCode == ExitCodes.Success)
            {
                try
                {
                    new MostRecentlyUsedService(services.SettingsService).RecordUsage(reg.DisplayName, execContext.ConnectionDetail ?? primary?.ConnectionDetail);
                }
                catch
                {
                    // Best-effort MRU sync should not fail plugin execution
                }
            }
            return exitCode;
        }

        private static async Task<int> RunBuiltInInteractiveMenuAsync(
            CliPluginRegistration reg,
            IReadOnlyList<CliCommandDescriptor> descriptors,
            CliExecutionContext rootContext,
            CancellationToken ct)
        {
            var interaction = rootContext.Interaction;
            var lastExitCode = ExitCodes.Success;
            while (!ct.IsCancellationRequested)
            {
                var connLabel = rootContext.ConnectionDetail != null
                    ? $"{rootContext.ConnectionDetail.ConnectionName} ({rootContext.ConnectionDetail.WebApplicationUrl ?? rootContext.ConnectionDetail.OriginalUrl})"
                    : "(not connected)";

                var choices = new List<CliChoice<int>>();
                for (int i = 0; i < descriptors.Count; i++)
                {
                    var d = descriptors[i];
                    var reqNote = d.RequiresConnection ? " [requires connection]" : string.Empty;
                    choices.Add(new CliChoice<int>
                    {
                        Label = d.Name,
                        Description = $"{d.Description}{reqNote}",
                        Value = i
                    });
                }

                choices.Add(new CliChoice<int>
                {
                    Label = "Switch / select Dataverse connection",
                    Description = connLabel,
                    Value = -2
                });

                var pick = interaction.SelectOne(
                    $"=== {reg.DisplayName} (Interactive CLI) ===\nConnection: {connLabel}",
                    "Choose action",
                    choices);

                if (pick.IsCancelled)
                {
                    return lastExitCode;
                }

                if (pick.Value == -2)
                {
                    await rootContext.SwitchConnectionAsync(null, ct);
                    continue;
                }

                var cmd = descriptors[pick.Value];
                if (cmd.RequiresConnection && rootContext.Service == null)
                {
                    if (!await rootContext.EnsureConnectedAsync($"Command '{cmd.Name}' requires a Dataverse connection.", ct))
                    {
                        continue;
                    }
                }

                var subOptions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (rootContext.Options != null)
                {
                    foreach (var kvp in rootContext.Options)
                    {
                        subOptions[kvp.Key] = kvp.Value;
                    }
                }
                if (cmd.Options != null)
                {
                    foreach (var opt in cmd.Options)
                    {
                        if (string.IsNullOrWhiteSpace(opt?.Name) || subOptions.ContainsKey(opt.Name))
                        {
                            continue;
                        }

                        if (opt.IsFlag)
                        {
                            if (interaction.Confirm(null, $"Enable --{opt.Name}? ({opt.Description})", defaultValue: false))
                            {
                                subOptions[opt.Name] = "true";
                            }
                        }
                        else
                        {
                            var promptLabel = string.IsNullOrWhiteSpace(opt.Description)
                                ? $"--{opt.Name}"
                                : $"--{opt.Name} ({opt.Description})";
                            try
                            {
                                var val = interaction.PromptText(promptLabel, opt.DefaultValue, opt.Required);
                                if (!string.IsNullOrEmpty(val))
                                {
                                    subOptions[opt.Name] = val;
                                }
                            }
                            catch (InvalidOperationException ex)
                            {
                                interaction.WriteNotice(CliNoticeSeverity.Warning, ex.Message);
                                subOptions = null;
                                break;
                            }
                        }
                    }
                }

                if (subOptions == null)
                {
                    continue;
                }

                var subCtx = new CliExecutionContext
                {
                    Service = rootContext.Service,
                    ConnectionDetail = rootContext.ConnectionDetail,
                    AdditionalConnections = rootContext.AdditionalConnections,
                    Command = cmd.Name,
                    Options = subOptions,
                    Arguments = rootContext.Arguments,
                    RawPayload = rootContext.RawPayload,
                    JsonOutput = rootContext.JsonOutput,
                    Quiet = rootContext.Quiet,
                    Verbose = rootContext.Verbose,
                    OutputFormat = rootContext.OutputFormat,
                    NonInteractive = rootContext.NonInteractive,
                    AutoConfirm = rootContext.AutoConfirm,
                    ConfirmText = rootContext.ConfirmText,
                    InteractiveRequested = true,
                    Interaction = interaction,
                    Input = rootContext.Input,
                    Output = rootContext.Output,
                    Error = rootContext.Error,
                    Logger = rootContext.Logger,
                    ReportProgress = rootContext.ReportProgress,
                    ConnectHandler = rootContext.ConnectHandler,
                    SwitchConnectionHandler = rootContext.SwitchConnectionHandler
                };

                var code = await reg.CliPlugin.ExecuteCliAsync(subCtx, ct);
                lastExitCode = code;
                if (code != ExitCodes.Success)
                {
                    interaction.WriteNotice(CliNoticeSeverity.Warning, $"Command '{cmd.Name}' exited with code {code}.");
                }
            }

            return lastExitCode;
        }

        private async Task<int> ExecuteInvokeAsync(ParsedCliArgs args, CliRuntimeServices services, CancellationToken ct)
        {
            var identifier = args.Positionals.Count > 2 ? args.Positionals[2] : args.GetOption("plugin");
            if (string.IsNullOrWhiteSpace(identifier))
            {
                services.Console.Error.WriteLine("Usage: xtb plugin invoke <name-or-id> [connection-options] [--action <method>] [--message <data>]");
                return ExitCodes.InvalidArguments;
            }

            services.SecurityChecker.LoadAllowedPlugins();
            services.PluginCatalog.RecomposeIsolated(forceFullScan: false);
            WriteValidationWarnings(args, services);

            var plugin = services.PluginCatalog.FindPlugin(identifier);
            if (plugin == null)
            {
                services.Console.Error.WriteLine($"Plugin '{identifier}' was not found.");
                return ExitCodes.NotFound;
            }

            if (!services.SecurityChecker.IsPluginAllowed(plugin.Metadata.PluginType))
            {
                services.Console.Error.WriteLine($"Plugin '{plugin.Metadata.Name}' is restricted by IT policy.");
                return ExitCodes.SecurityRestricted;
            }

            var noConnRequired = plugin.Metadata.Interfaces?.Contains(nameof(INoConnectionRequired)) ?? false;
            ConnectedOrganizationResult conn = null;
            if (!noConnRequired || ConnectionArgumentHelper.HasConnectionArguments(args))
            {
                try
                {
                    conn = await ConnectionArgumentHelper.ConnectAsync(services, args, ct);
                }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    services.Console.Error.WriteLine($"Connection failed: {ex.Message}");
                    return ExitCodes.ConnectionFailed;
                }
            }

            var timeoutSeconds = 300;
            var timeoutArg = args.GetOption("timeout");
            if (!string.IsNullOrWhiteSpace(timeoutArg) && (!int.TryParse(timeoutArg, out timeoutSeconds) || timeoutSeconds <= 0))
            {
                services.Console.Error.WriteLine("--timeout must be a positive number of seconds.");
                return ExitCodes.InvalidArguments;
            }

            var invoker = new HeadlessPluginInvoker();
            var invokeResult = invoker.Invoke(new HeadlessInvokeRequest
            {
                Plugin = plugin,
                Service = conn?.Service,
                ConnectionDetail = conn?.ConnectionDetail,
                ActionName = args.GetOption("action") ?? string.Empty,
                Parameter = args.GetOption("parameter"),
                MessagePayload = args.GetOption("message", "data", "m") ?? args.Global.ProtocolData,
                Timeout = TimeSpan.FromSeconds(timeoutSeconds),
                CancellationToken = ct,
                OnStatusMessage = (msg, pct) =>
                {
                    if (!args.Global.Quiet && !string.IsNullOrWhiteSpace(msg))
                    {
                        var prefix = pct.HasValue ? $"[{pct.Value}%] " : string.Empty;
                        services.Console.Error.WriteLine($"[status] {prefix}{msg}");
                    }
                }
            });

            if (args.Global.Format == OutputFormat.Json)
            {
                OutputFormatter.WriteObject(
                    services.Console,
                    OutputFormat.Json,
                    new
                    {
                        Plugin = plugin.Metadata.Name,
                        invokeResult.CompletedCleanly,
                        invokeResult.ClosedByPlugin,
                        invokeResult.TimedOut,
                        invokeResult.Cancelled,
                        invokeResult.WorkAsyncCount,
                        invokeResult.StatusMessages,
                        Error = invokeResult.Error?.Message
                    },
                    Array.Empty<KeyValuePair<string, string>>());
            }
            else if (!args.Global.Quiet && invokeResult.Error == null)
            {
                services.Console.Out.WriteLine($"Invoked '{plugin.Metadata.Name}' (WorkAsync calls: {invokeResult.WorkAsyncCount}, ClosedByPlugin: {invokeResult.ClosedByPlugin}).");
            }

            if (invokeResult.Error != null)
            {
                services.Console.Error.WriteLine($"Plugin invocation failed: {invokeResult.Error.Message}");
                if (args.Global.Verbose)
                {
                    services.Console.Error.WriteLine(invokeResult.Error.ToString());
                }
                return ExitCodes.GeneralError;
            }
            if (invokeResult.Cancelled) return ExitCodes.Cancelled;
            if (invokeResult.TimedOut) return ExitCodes.GeneralError;

            try
            {
                new MostRecentlyUsedService(services.SettingsService).RecordUsage(plugin.Metadata.Name, conn?.ConnectionDetail);
            }
            catch
            {
                // Best-effort MRU sync
            }
            return ExitCodes.Success;
        }

        private int ExecuteOpenGui(ParsedCliArgs args, CliRuntimeServices services)
        {
            var identifier = args.Positionals.Count > 2 ? args.Positionals[2] : args.GetOption("plugin");
            if (string.IsNullOrWhiteSpace(identifier))
            {
                services.Console.Error.WriteLine("Plugin name or ID is required.");
                return ExitCodes.InvalidArguments;
            }

            var baseDir = AppDomain.CurrentDomain.BaseDirectory;
            var guiExe = ResolveDesktopExePath(baseDir);
            if (guiExe == null)
            {
                services.Console.Error.WriteLine($"XrmToolBox.exe was not found in '{baseDir}'.");
                return ExitCodes.NotFound;
            }

            var launchArgs = BuildOpenGuiArguments(identifier, args.GetOption("connection", "c"), args.Global.OverridePath);

            using (var started = Process.Start(new ProcessStartInfo
            {
                FileName = guiExe,
                Arguments = launchArgs,
                UseShellExecute = true
            }))
            {
                if (started == null)
                {
                    services.Console.Error.WriteLine($"Failed to start XrmToolBox.exe for '{identifier}'.");
                    return ExitCodes.GeneralError;
                }
            }

            if (!args.Global.Quiet)
            {
                services.Console.Out.WriteLine($"Launched XrmToolBox.exe for '{identifier}'.");
            }

            return ExitCodes.Success;
        }

        public static string BuildOpenGuiArguments(string identifier, string connection, string overridePath)
        {
            var procArgs = new List<string> { $"/plugin:{EscapeQuotedArg(identifier)}" };
            if (!string.IsNullOrWhiteSpace(connection))
            {
                procArgs.Add($"/connection:{EscapeQuotedArg(connection)}");
            }
            if (!string.IsNullOrWhiteSpace(overridePath))
            {
                procArgs.Add($"/overridepath:{EscapeQuotedArg(overridePath)}");
            }
            return string.Join(" ", procArgs);
        }

        private static string EscapeQuotedArg(string value)
        {
            var sanitized = (value ?? string.Empty).Replace("\r", " ").Replace("\n", " ");
            return "\"" + sanitized.Replace("\"", "\\\"") + "\"";
        }

        private static string ResolveDesktopExePath(string baseDir)
        {
            var direct = Path.Combine(baseDir, "XrmToolBox.exe");
            if (File.Exists(direct))
            {
                return direct;
            }

            foreach (var rel in new[] { @"..\..\..\XrmToolBox\bin\Release\XrmToolBox.exe", @"..\..\..\XrmToolBox\bin\Debug\XrmToolBox.exe" })
            {
                var candidate = Path.GetFullPath(Path.Combine(baseDir, rel));
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }

            return null;
        }

        private static XtbPlugin FindRemotePlugin(ToolLibrary.ToolLibrary store, string identifier)
        {
            var list = store.XrmToolBoxPlugins?.Plugins;
            if (list == null || list.Count == 0)
            {
                return null;
            }

            var exact = list.FirstOrDefault(p =>
                string.Equals(p.NugetId, identifier, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p.Name, identifier, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p.Id, identifier, StringComparison.OrdinalIgnoreCase));

            if (exact != null)
            {
                return exact;
            }

            var matches = list.Where(p =>
                (!string.IsNullOrEmpty(p.Name) && p.Name.IndexOf(identifier, StringComparison.OrdinalIgnoreCase) >= 0) ||
                (!string.IsNullOrEmpty(p.NugetId) && p.NugetId.IndexOf(identifier, StringComparison.OrdinalIgnoreCase) >= 0))
                .ToList();

            if (matches.Count == 1)
            {
                return matches[0];
            }

            if (matches.Count > 1)
            {
                throw new InvalidOperationException($"Multiple Tool Library plugins match '{identifier}': {string.Join(", ", matches.Select(m => $"{m.Name} ({m.NugetId})"))}");
            }

            return null;
        }

        private static void WriteValidationWarnings(ParsedCliArgs args, CliRuntimeServices services)
        {
            if (args.Global.Quiet || services.PluginCatalog.ValidationErrors == null || services.PluginCatalog.ValidationErrors.Count == 0)
            {
                return;
            }

            services.Console.Error.WriteLine($"Warning: {services.PluginCatalog.ValidationErrors.Count} plugin(s) failed to load and were skipped:");
            foreach (var kvp in services.PluginCatalog.ValidationErrors.OrderBy(e => e.Key, StringComparer.OrdinalIgnoreCase))
            {
                services.Console.Error.WriteLine($"  - {kvp.Key}: {kvp.Value}");
            }
        }

        private static void WritePluginCliHelp(ICliConsole console, CliPluginRegistration reg, IReadOnlyList<CliCommandDescriptor> descriptors)
        {
            console.Out.WriteLine($"Plugin: {reg.DisplayName} (command: {reg.CliPlugin.CliCommandName})");
            console.Out.WriteLine($"Usage: xtb plugin run {reg.CliPlugin.CliCommandName} <subcommand> [connection-options] [-- <options>]");
            console.Out.WriteLine($"   or: xtb run {reg.CliPlugin.CliCommandName} -i   (interactive CLI mode; native session: {(reg.SupportsInteractive ? "Yes" : "Menu")})");
            console.Out.WriteLine();
            if (descriptors.Count == 0)
            {
                console.Out.WriteLine("No command descriptors declared.");
                return;
            }

            console.Out.WriteLine("Subcommands:");
            foreach (var cmd in descriptors)
            {
                console.Out.WriteLine($"  {cmd.Name,-18} {cmd.Description} (connection required: {cmd.RequiresConnection})");
                if (cmd.Options != null)
                {
                    foreach (var opt in cmd.Options)
                    {
                        var shortPart = string.IsNullOrEmpty(opt.ShortName) ? string.Empty : $"-{opt.ShortName}, ";
                        console.Out.WriteLine($"      {shortPart}--{opt.Name} {opt.ValueName}  {opt.Description}");
                    }
                }
                if (cmd.Examples != null)
                {
                    foreach (var ex in cmd.Examples)
                    {
                        console.Out.WriteLine($"      Example: {ex}");
                    }
                }
            }
        }
    }
}
