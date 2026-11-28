using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using XrmToolBox.Cli.Commands;
using XrmToolBox.Cli.Infrastructure;
using XrmToolBox.Core.Configuration;
using XrmToolBox.Core.Plugins;
using XrmToolBox.Core.Runtime;
using XrmToolBox.Extensibility;

namespace XrmToolBox.Cli
{
    public class CliApplication
    {
        private readonly IReadOnlyList<ICliCommandHandler> handlers;

        public CliApplication()
        {
            handlers = new ICliCommandHandler[]
            {
                new ConnectionCommandHandler(),
                new PluginCommandHandler(),
                new DataverseCommandHandler(),
                new ConfigCommandHandler(),
                new LogsCommandHandler()
            };
        }

        public async Task<int> RunAsync(string[] rawArgs, CliRuntimeServices services, CancellationToken cancellationToken = default, bool runStartupHousekeeping = true)
        {
            ParsedCliArgs args;
            try
            {
                args = CliParser.Parse(rawArgs);
            }
            catch (Exception ex)
            {
                services.Console.Error.WriteLine($"Argument error: {ex.Message}");
                return ExitCodes.InvalidArguments;
            }

            if (services.SecurityChecker.IsDisabled())
            {
                services.Console.Error.WriteLine("IT department restricted the access to XrmToolBox. Please contact your administrators.");
                return ExitCodes.SecurityRestricted;
            }

            if (!string.IsNullOrWhiteSpace(args.Global.OverridePath))
            {
                Paths.OverrideRootPath(args.Global.OverridePath);
            }

            if (args.Global.VersionRequested && args.Positionals.Count == 0)
            {
                WriteVersion(services.Console);
                return ExitCodes.Success;
            }

            if (args.Positionals.Count == 0 && string.IsNullOrWhiteSpace(args.Global.ProtocolPlugin))
            {
                WriteRootHelp(services.Console);
                return args.Global.HelpRequested ? ExitCodes.Success : ExitCodes.InvalidArguments;
            }

            if (args.Global.HelpRequested && args.Positionals.Count == 0)
            {
                WriteRootHelp(services.Console);
                return ExitCodes.Success;
            }

            var rootCmd = args.Positionals.Count > 0 ? args.Positionals[0] : "plugin";
            var subCmd = args.Positionals.Count > 1 ? args.Positionals[1] : null;
            var isReadOnlyConfigPaths =
                string.Equals(rootCmd, "config", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(subCmd, "paths", StringComparison.OrdinalIgnoreCase);

            if (runStartupHousekeeping && !args.Global.HelpRequested && !isReadOnlyConfigPaths)
            {
                try
                {
                    var snapshot = services.SettingsService.Load();
                    LogManager.LogLevel = args.Global.Verbose ? LogManager.Level.Verbose : snapshot.LogLevel;
                    AssemblyRedirector.OptimizeConnectionSettings();
                    WebProxyService.ApplyProxy(snapshot.ToToolLibrarySettings());

                    var initReport = PendingOperationsProcessor.TryInitializePluginsFolder();
                    foreach (var err in initReport.Errors)
                    {
                        services.Console.Error.WriteLine($"Warning: {err}");
                    }

                    var updateReport = PendingOperationsProcessor.ProcessPendingUpdates();
                    foreach (var err in updateReport.Errors)
                    {
                        services.Console.Error.WriteLine($"Warning: {err}");
                    }

                    var delReport = PendingOperationsProcessor.ProcessPendingDeletions();
                    foreach (var err in delReport.Errors)
                    {
                        services.Console.Error.WriteLine($"Warning: {err}");
                    }
                }
                catch (Exception ex)
                {
                    services.Console.Error.WriteLine($"Warning: startup initialization failed ({ex.Message})");
                }
            }
            var handler = handlers.FirstOrDefault(h =>
                string.Equals(h.Name, rootCmd, StringComparison.OrdinalIgnoreCase) ||
                h.Aliases.Any(a => string.Equals(a, rootCmd, StringComparison.OrdinalIgnoreCase)));

            if (handler == null)
            {
                services.Console.Error.WriteLine($"Unknown command '{rootCmd}'.");
                WriteRootHelp(services.Console);
                return ExitCodes.InvalidArguments;
            }

            try
            {
                return await handler.ExecuteAsync(args, services, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return WriteErrorResult(args, services, ExitCodes.Cancelled, "Operation cancelled.");
            }
            catch (CliConnectionException ex)
            {
                return WriteErrorResult(args, services, ExitCodes.ConnectionFailed, $"Connection failed: {ex.Message}", ex);
            }
            catch (KeyNotFoundException ex)
            {
                return WriteErrorResult(args, services, ExitCodes.NotFound, ex.Message, ex);
            }
            catch (ArgumentException ex)
            {
                return WriteErrorResult(args, services, ExitCodes.InvalidArguments, ex.Message, ex);
            }
            catch (Exception ex)
            {
                return WriteErrorResult(args, services, ExitCodes.GeneralError, $"Error: {ex.Message}", ex);
            }
        }

        private static int WriteErrorResult(ParsedCliArgs args, CliRuntimeServices services, int exitCode, string message, Exception ex = null)
        {
            services.Console.Error.WriteLine(message);
            if (args.Global.Verbose && ex != null)
            {
                services.Console.Error.WriteLine(ex.ToString());
            }

            if (args.Global.Format == OutputFormat.Json)
            {
                OutputFormatter.WriteObject(
                    services.Console,
                    OutputFormat.Json,
                    new { Error = message, ExitCode = exitCode },
                    Array.Empty<KeyValuePair<string, string>>());
            }

            return exitCode;
        }

        private void WriteRootHelp(ICliConsole console)
        {
            console.Out.WriteLine("XrmToolBox CLI (XrmToolBox.Cli)");
            console.Out.WriteLine("Usage: xtb <command> [subcommand] [options]");
            console.Out.WriteLine();
            console.Out.WriteLine("Commands:");
            foreach (var h in handlers)
            {
                console.Out.WriteLine($"  {h.Name,-12} {h.Description}");
            }
            console.Out.WriteLine("  run          Shorthand for 'plugin run'");
            console.Out.WriteLine();
            console.Out.WriteLine("Global options:");
            console.Out.WriteLine("  --override-path <dir>    Override XrmToolBox storage root (also /overridepath:<dir>)");
            console.Out.WriteLine("  --format <table|json|csv>  Output format (default: table; --json shorthand)");
            console.Out.WriteLine("  --non-interactive        Fail instead of prompting for input/secrets/confirmations");
            console.Out.WriteLine("  --verbose, -v            Enable verbose diagnostic output");
            console.Out.WriteLine("  --quiet, -q              Suppress non-essential output");
            console.Out.WriteLine("  --help, -h               Show help");
            console.Out.WriteLine("  --version                Show version information");
        }

        private static void WriteVersion(ICliConsole console)
        {
            var cliVer = Assembly.GetExecutingAssembly().GetName().Version;
            var extVer = typeof(PluginBase).Assembly.GetName().Version;
            var connVer = typeof(McTools.Xrm.Connection.ConnectionDetail).Assembly.GetName().Version;
            console.Out.WriteLine($"XrmToolBox.Cli          {cliVer}");
            console.Out.WriteLine($"XrmToolBox.Extensibility {extVer}");
            console.Out.WriteLine($"McTools.Xrm.Connection   {connVer}");
        }
    }
}
