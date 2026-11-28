using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using XrmToolBox.Cli.Infrastructure;
using XrmToolBox.Extensibility;

namespace XrmToolBox.Cli.Commands
{
    public class ConfigCommandHandler : ICliCommandHandler
    {
        public string Name => "config";
        public IReadOnlyList<string> Aliases => new[] { "settings" };
        public string Description => "Inspect XrmToolBox paths, settings, and IT security restrictions.";

        public void WriteHelp(ICliConsole console)
        {
            console.Out.WriteLine("Usage: xtb config <subcommand> [options]");
            console.Out.WriteLine();
            console.Out.WriteLine("Subcommands:");
            console.Out.WriteLine("  paths               Show active XrmToolBox storage directories");
            console.Out.WriteLine("  get [<key>]         Show one or all shared configuration settings");
            console.Out.WriteLine("  set <key> <value>   Update a setting in XrmToolBox.Settings.xml (preserving GUI settings)");
            console.Out.WriteLine("  security            Show IT security registry policies");
        }

        public Task<int> ExecuteAsync(ParsedCliArgs args, CliRuntimeServices services, CancellationToken cancellationToken)
        {
            if (args.Positionals.Count < 2 || args.Global.HelpRequested)
            {
                WriteHelp(services.Console);
                return Task.FromResult(args.Positionals.Count < 2 && !args.Global.HelpRequested ? ExitCodes.InvalidArguments : ExitCodes.Success);
            }

            var sub = args.Positionals[1].ToLowerInvariant();
            switch (sub)
            {
                case "paths":
                    return Task.FromResult(ExecutePaths(args, services));
                case "get":
                    return Task.FromResult(ExecuteGet(args, services));
                case "set":
                    return Task.FromResult(ExecuteSet(args, services));
                case "security":
                    return Task.FromResult(ExecuteSecurity(args, services));
                default:
                    services.Console.Error.WriteLine($"Unknown config subcommand '{sub}'.");
                    WriteHelp(services.Console);
                    return Task.FromResult(ExitCodes.InvalidArguments);
            }
        }

        private static int ExecutePaths(ParsedCliArgs args, CliRuntimeServices services)
        {
            var payload = new
            {
                XrmToolBoxPath = Paths.XrmToolBoxPath,
                PluginsPath = Paths.PluginsPath,
                SettingsPath = Paths.SettingsPath,
                ConnectionsPath = Paths.ConnectionsPath,
                LogsPath = Paths.LogsPath,
                SettingsFile = services.SettingsService.SettingsFilePath,
                ConnectionsListFile = services.ConnectionService.ConnectionsListFilePath
            };

            OutputFormatter.WriteObject(
                services.Console,
                args.Global.Format,
                payload,
                new[]
                {
                    new KeyValuePair<string, string>("XrmToolBoxPath", payload.XrmToolBoxPath),
                    new KeyValuePair<string, string>("PluginsPath", payload.PluginsPath),
                    new KeyValuePair<string, string>("SettingsPath", payload.SettingsPath),
                    new KeyValuePair<string, string>("ConnectionsPath", payload.ConnectionsPath),
                    new KeyValuePair<string, string>("LogsPath", payload.LogsPath),
                    new KeyValuePair<string, string>("SettingsFile", payload.SettingsFile),
                    new KeyValuePair<string, string>("ConnectionsListFile", payload.ConnectionsListFile)
                });

            return ExitCodes.Success;
        }

        private static int ExecuteGet(ParsedCliArgs args, CliRuntimeServices services)
        {
            if (args.Positionals.Count > 2)
            {
                var key = args.Positionals[2];
                if (!services.SettingsService.TryGetValue(key, out var val))
                {
                    services.Console.Error.WriteLine($"Setting '{key}' was not found.");
                    return ExitCodes.NotFound;
                }

                OutputFormatter.WriteObject(
                    services.Console,
                    args.Global.Format,
                    new Dictionary<string, string> { [key] = val },
                    new[] { new KeyValuePair<string, string>(key, val) });
                return ExitCodes.Success;
            }

            var all = services.SettingsService.GetAllValues();
            OutputFormatter.WriteObject(services.Console, args.Global.Format, all, all);
            return ExitCodes.Success;
        }

        private static int ExecuteSet(ParsedCliArgs args, CliRuntimeServices services)
        {
            if (args.Positionals.Count < 4)
            {
                services.Console.Error.WriteLine("Usage: xtb config set <key> <value>");
                return ExitCodes.InvalidArguments;
            }

            var key = args.Positionals[2];
            var value = args.Positionals[3];
            services.SettingsService.SetValue(key, value);

            if (args.Global.Format == OutputFormat.Json)
            {
                OutputFormatter.WriteObject(
                    services.Console,
                    OutputFormat.Json,
                    new { Status = "Updated", Key = key, Value = value },
                    Array.Empty<KeyValuePair<string, string>>());
            }
            else if (!args.Global.Quiet)
            {
                services.Console.Out.WriteLine($"Updated '{key}' in {services.SettingsService.SettingsFilePath}.");
            }

            return ExitCodes.Success;
        }

        private static int ExecuteSecurity(ParsedCliArgs args, CliRuntimeServices services)
        {
            var isc = services.SecurityChecker;
            isc.LoadAllowedPlugins();
            isc.LoadRepositories();

            var payload = new
            {
                IsDisabled = isc.IsDisabled(),
                IsCheckForUpdateDisabled = isc.IsCheckForUpdateDisabled(),
                IsStatisticsCollectDisabled = isc.IsStatisticsCollectDisabled(),
                HasPluginsRestriction = isc.HasPluginsRestriction,
                Repositories = isc.Repositories
            };

            OutputFormatter.WriteObject(
                services.Console,
                args.Global.Format,
                payload,
                new[]
                {
                    new KeyValuePair<string, string>("IsDisabled", payload.IsDisabled.ToString()),
                    new KeyValuePair<string, string>("IsCheckForUpdateDisabled", payload.IsCheckForUpdateDisabled.ToString()),
                    new KeyValuePair<string, string>("IsStatisticsCollectDisabled", payload.IsStatisticsCollectDisabled.ToString()),
                    new KeyValuePair<string, string>("HasPluginsRestriction", payload.HasPluginsRestriction.ToString()),
                    new KeyValuePair<string, string>("CustomRepositories", string.Join(", ", payload.Repositories.Select(r => $"{r.Key}={r.Value}")))
                });

            return ExitCodes.Success;
        }
    }

    public class LogsCommandHandler : ICliCommandHandler
    {
        public string Name => "logs";
        public IReadOnlyList<string> Aliases => new[] { "log" };
        public string Description => "Inspect or clean XrmToolBox and plugin log files.";

        public void WriteHelp(ICliConsole console)
        {
            console.Out.WriteLine("Usage: xtb logs <subcommand> [options]");
            console.Out.WriteLine();
            console.Out.WriteLine("Subcommands:");
            console.Out.WriteLine("  list                       List log files in LogsPath");
            console.Out.WriteLine("  tail  <name> [--lines <n>] Show last N lines of a log file (default 50)");
            console.Out.WriteLine("  clean [--days <n>]         Delete log files older than N days (default from settings)");
        }

        public Task<int> ExecuteAsync(ParsedCliArgs args, CliRuntimeServices services, CancellationToken cancellationToken)
        {
            if (args.Positionals.Count < 2 || args.Global.HelpRequested)
            {
                WriteHelp(services.Console);
                return Task.FromResult(args.Positionals.Count < 2 && !args.Global.HelpRequested ? ExitCodes.InvalidArguments : ExitCodes.Success);
            }

            var sub = args.Positionals[1].ToLowerInvariant();
            switch (sub)
            {
                case "list":
                case "ls":
                    return Task.FromResult(ExecuteList(args, services));
                case "tail":
                case "show":
                    return Task.FromResult(ExecuteTail(args, services));
                case "clean":
                    return Task.FromResult(ExecuteClean(args, services));
                default:
                    services.Console.Error.WriteLine($"Unknown logs subcommand '{sub}'.");
                    WriteHelp(services.Console);
                    return Task.FromResult(ExitCodes.InvalidArguments);
            }
        }

        private static int ExecuteList(ParsedCliArgs args, CliRuntimeServices services)
        {
            var dir = Paths.LogsPath;
            var files = Directory.Exists(dir)
                ? new DirectoryInfo(dir).GetFiles("*.log").OrderByDescending(f => f.LastWriteTimeUtc).ToList()
                : new List<FileInfo>();

            var payload = files.Select(f => new
            {
                f.Name,
                SizeBytes = f.Length,
                LastWriteTimeUtc = f.LastWriteTimeUtc,
                f.FullName
            }).ToList();

            OutputFormatter.WriteData(
                services.Console,
                args.Global.Format,
                payload,
                new[] { "Name", "SizeBytes", "LastWriteTimeUtc" },
                payload.Select(p => new[] { p.Name, p.SizeBytes.ToString(), p.LastWriteTimeUtc.ToString("u") }));

            return ExitCodes.Success;
        }

        private static int ExecuteTail(ParsedCliArgs args, CliRuntimeServices services)
        {
            if (args.Positionals.Count < 3)
            {
                services.Console.Error.WriteLine("Usage: xtb logs tail <name> [--lines <n>]");
                return ExitCodes.InvalidArguments;
            }

            var name = args.Positionals[2];
            var lines = 50;
            var linesArg = args.GetOption("lines", "n");
            if (!string.IsNullOrWhiteSpace(linesArg) && (!int.TryParse(linesArg, out lines) || lines < 1))
            {
                services.Console.Error.WriteLine("--lines must be a positive integer.");
                return ExitCodes.InvalidArguments;
            }

            var dir = Paths.LogsPath;
            if (!Directory.Exists(dir))
            {
                services.Console.Error.WriteLine($"Log '{name}' not found.");
                return ExitCodes.NotFound;
            }

            var candidates = new DirectoryInfo(dir).GetFiles("*.log");
            var match = candidates.FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase))
                     ?? candidates.FirstOrDefault(f => string.Equals(Path.GetFileNameWithoutExtension(f.Name), name, StringComparison.OrdinalIgnoreCase))
                     ?? candidates.FirstOrDefault(f => f.Name.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0);

            if (match == null)
            {
                services.Console.Error.WriteLine($"Log '{name}' not found.");
                return ExitCodes.NotFound;
            }

            var allLines = File.ReadAllLines(match.FullName);
            var tail = allLines.Skip(Math.Max(0, allLines.Length - lines)).ToArray();
            if (args.Global.Format == OutputFormat.Json)
            {
                OutputFormatter.WriteObject(
                    services.Console,
                    OutputFormat.Json,
                    new { File = match.FullName, Lines = tail },
                    Array.Empty<KeyValuePair<string, string>>());
            }
            else
            {
                foreach (var line in tail)
                {
                    services.Console.Out.WriteLine(line);
                }
            }

            return ExitCodes.Success;
        }

        private static int ExecuteClean(ParsedCliArgs args, CliRuntimeServices services)
        {
            var days = services.SettingsService.Load().LogRetentionInDays;
            var daysArg = args.GetOption("days");
            if (!string.IsNullOrWhiteSpace(daysArg) && (!int.TryParse(daysArg, out days) || days < 0))
            {
                services.Console.Error.WriteLine("--days must be >= 0.");
                return ExitCodes.InvalidArguments;
            }

            if (days == 0 || !Directory.Exists(Paths.LogsPath))
            {
                if (!args.Global.Quiet && args.Global.Format != OutputFormat.Json)
                {
                    services.Console.Out.WriteLine("No log files deleted.");
                }
                else if (args.Global.Format == OutputFormat.Json)
                {
                    OutputFormatter.WriteObject(services.Console, OutputFormat.Json, new { Deleted = Array.Empty<string>() }, Array.Empty<KeyValuePair<string, string>>());
                }
                return ExitCodes.Success;
            }

            var cutoff = DateTime.UtcNow.AddDays(-days);
            var deleted = new List<string>();
            foreach (var file in Directory.GetFiles(Paths.LogsPath, "*.log"))
            {
                var info = new FileInfo(file);
                if (info.LastWriteTimeUtc <= cutoff)
                {
                    try
                    {
                        info.Delete();
                        deleted.Add(info.Name);
                    }
                    catch { }
                }
            }

            if (args.Global.Format == OutputFormat.Json)
            {
                OutputFormatter.WriteObject(services.Console, OutputFormat.Json, new { Deleted = deleted }, Array.Empty<KeyValuePair<string, string>>());
            }
            else if (!args.Global.Quiet)
            {
                services.Console.Out.WriteLine($"Deleted {deleted.Count} log file(s).");
            }

            return ExitCodes.Success;
        }
    }
}
