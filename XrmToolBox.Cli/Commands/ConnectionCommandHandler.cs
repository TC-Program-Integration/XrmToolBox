using McTools.Xrm.Connection;
using Microsoft.Xrm.Tooling.Connector;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using XrmToolBox.Cli.Infrastructure;
using XrmToolBox.Core.Connections;

namespace XrmToolBox.Cli.Commands
{
    public class ConnectionCommandHandler : ICliCommandHandler
    {
        public string Name => "connection";
        public IReadOnlyList<string> Aliases => new[] { "conn", "connections" };
        public string Description => "Manage saved XrmToolBox connections and test Dataverse connectivity.";

        public void WriteHelp(ICliConsole console)
        {
            console.Out.WriteLine("Usage: xtb connection <subcommand> [options]");
            console.Out.WriteLine();
            console.Out.WriteLine("Subcommands:");
            console.Out.WriteLine("  list     [--file <name>]                                   List saved connections");
            console.Out.WriteLine("  show     <name-or-id> [--file <name>]                      Show details of a connection (secrets redacted)");
            console.Out.WriteLine("  add      --name <name> (--connection-string <cs> | --url <url> ...)  Add a connection (prefer --password-stdin / --secret-stdin over inline secrets)");
            console.Out.WriteLine("  update   <name-or-id> [--new-name <n>] [--url <u>] [--timeout <hh:mm:ss>] [--use-mfa] [--client-id <g>] [--reply-url <u>]");
            console.Out.WriteLine("  remove   <name-or-id> [--file <name>] [--yes]              Remove a saved connection");
            console.Out.WriteLine("  test     [<name-or-id>] [--connection-string <cs> | --url <url> ...] Test connectivity & run WhoAmI");
            console.Out.WriteLine("  files                                                      List registered connection files");
        }

        public async Task<int> ExecuteAsync(ParsedCliArgs args, CliRuntimeServices services, CancellationToken cancellationToken)
        {
            if (args.Positionals.Count < 2 || args.Global.HelpRequested)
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
                case "show":
                case "get":
                    return ExecuteShow(args, services);
                case "add":
                case "create":
                    return ExecuteAdd(args, services);
                case "update":
                    return ExecuteUpdate(args, services);
                case "remove":
                case "rm":
                case "delete":
                    return ExecuteRemove(args, services);
                case "test":
                    return await ExecuteTestAsync(args, services, cancellationToken);
                case "files":
                    return ExecuteFiles(args, services);
                default:
                    services.Console.Error.WriteLine($"Unknown connection subcommand '{sub}'.");
                    WriteHelp(services.Console);
                    return ExitCodes.InvalidArguments;
            }
        }

        private static int ExecuteList(ParsedCliArgs args, CliRuntimeServices services)
        {
            var fileFilter = args.GetOption("file");
            var entries = services.ConnectionService.ListConnections(fileFilter);

            var payload = entries.Select(e => new
            {
                Name = e.Detail.ConnectionName,
                Id = e.Detail.ConnectionId,
                Url = e.Detail.WebApplicationUrl ?? e.Detail.OriginalUrl ?? "(connection-string)",
                Organization = e.Detail.OrganizationFriendlyName ?? e.Detail.Organization,
                AuthType = e.Detail.UseConnectionString ? "ConnectionString" : e.Detail.NewAuthType.ToString(),
                UserOrAppId = !string.IsNullOrEmpty(e.Detail.UserName)
                    ? e.Detail.UserName
                    : (e.Detail.AzureAdAppId != Guid.Empty ? e.Detail.AzureAdAppId.ToString() : string.Empty),
                File = e.FileName,
                LastUsed = e.Detail.LastUsedOn == DateTime.MinValue ? null : (DateTime?)e.Detail.LastUsedOn
            }).ToList();

            OutputFormatter.WriteData(
                services.Console,
                args.Global.Format,
                payload,
                new[] { "Name", "Id", "AuthType", "Url", "File" },
                payload.Select(p => new[]
                {
                    p.Name ?? string.Empty,
                    p.Id?.ToString() ?? string.Empty,
                    p.AuthType,
                    p.Url ?? string.Empty,
                    p.File ?? string.Empty
                }));

            return ExitCodes.Success;
        }

        private static int ExecuteShow(ParsedCliArgs args, CliRuntimeServices services)
        {
            var target = args.Positionals.Count > 2 ? args.Positionals[2] : args.GetOption("name", "connection", "c");
            if (string.IsNullOrWhiteSpace(target))
            {
                services.Console.Error.WriteLine("Connection name or ID is required.");
                return ExitCodes.InvalidArguments;
            }

            var entry = services.ConnectionService.FindSavedConnection(target, args.GetOption("file"));
            if (entry == null)
            {
                services.Console.Error.WriteLine($"Connection '{target}' was not found.");
                return ExitCodes.NotFound;
            }

            var d = entry.Detail;
            var payload = new
            {
                Name = d.ConnectionName,
                Id = d.ConnectionId,
                File = entry.FileName,
                FilePath = entry.FilePath,
                Url = d.WebApplicationUrl ?? d.OriginalUrl,
                Organization = d.OrganizationFriendlyName ?? d.Organization,
                OrganizationVersion = d.OrganizationVersion,
                EnvironmentId = d.EnvironmentId,
                AuthType = d.UseConnectionString ? "ConnectionString" : d.NewAuthType.ToString(),
                UseMfa = d.UseMfa,
                ConnectionString = HeadlessConnectionService.RedactConnectionString(d.ConnectionString),
                UserName = d.UserName,
                UserDomain = d.UserDomain,
                AzureAdAppId = d.AzureAdAppId == Guid.Empty ? null : (Guid?)d.AzureAdAppId,
                TenantId = d.TenantId == Guid.Empty ? null : (Guid?)d.TenantId,
                ReplyUrl = d.ReplyUrl,
                SavePassword = d.SavePassword,
                HasStoredPassword = !d.PasswordIsEmpty,
                HasStoredClientSecret = !d.ClientSecretIsEmpty,
                ImpersonatedUserId = d.ImpersonatedUserId == Guid.Empty ? null : (Guid?)d.ImpersonatedUserId,
                ImpersonatedUserName = d.ImpersonatedUserName,
                Timeout = d.Timeout.ToString()
            };

            OutputFormatter.WriteObject(
                services.Console,
                args.Global.Format,
                payload,
                new[]
                {
                    new KeyValuePair<string, string>("Name", payload.Name),
                    new KeyValuePair<string, string>("Id", payload.Id?.ToString() ?? string.Empty),
                    new KeyValuePair<string, string>("File", payload.File),
                    new KeyValuePair<string, string>("Url", payload.Url),
                    new KeyValuePair<string, string>("AuthType", payload.AuthType),
                    new KeyValuePair<string, string>("UseMfa", payload.UseMfa.ToString()),
                    new KeyValuePair<string, string>("ConnectionString", payload.ConnectionString),
                    new KeyValuePair<string, string>("UserName", payload.UserName),
                    new KeyValuePair<string, string>("AzureAdAppId", payload.AzureAdAppId?.ToString() ?? string.Empty),
                    new KeyValuePair<string, string>("TenantId", payload.TenantId?.ToString() ?? string.Empty),
                    new KeyValuePair<string, string>("ReplyUrl", payload.ReplyUrl ?? string.Empty),
                    new KeyValuePair<string, string>("HasStoredPassword", payload.HasStoredPassword.ToString()),
                    new KeyValuePair<string, string>("HasStoredClientSecret", payload.HasStoredClientSecret.ToString()),
                    new KeyValuePair<string, string>("ImpersonatedUserId", payload.ImpersonatedUserId?.ToString() ?? string.Empty),
                    new KeyValuePair<string, string>("Timeout", payload.Timeout)
                });

            return ExitCodes.Success;
        }

        private static int ExecuteAdd(ParsedCliArgs args, CliRuntimeServices services)
        {
            var name = args.GetOption("name") ?? (args.Positionals.Count > 2 ? args.Positionals[2] : null);
            if (string.IsNullOrWhiteSpace(name))
            {
                services.Console.Error.WriteLine("--name is required.");
                return ExitCodes.InvalidArguments;
            }

            var connString = args.GetOption("connection-string", "cs");
            var url = args.GetOption("url");
            var authTypeText = args.GetOption("auth-type");
            var authType = AuthenticationType.OAuth;
            if (!string.IsNullOrWhiteSpace(authTypeText))
            {
                if (!Enum.TryParse<AuthenticationType>(authTypeText, true, out authType))
                {
                    services.Console.Error.WriteLine($"Invalid --auth-type '{authTypeText}'.");
                    return ExitCodes.InvalidArguments;
                }
            }
            else if (!string.IsNullOrWhiteSpace(args.GetOption("client-secret")) ||
                     (args.HasFlag("secret-stdin") && !string.IsNullOrWhiteSpace(args.GetOption("client-id"))))
            {
                authType = AuthenticationType.ClientSecret;
            }

            var password = args.GetOption("password", "p");
            var clientSecret = args.GetOption("client-secret");
            if (args.HasFlag("secret-stdin", "password-stdin"))
            {
                var line = services.Console.In.ReadLine();
                if (line == null)
                {
                    services.Console.Error.WriteLine("No secret input received on standard input.");
                    return ExitCodes.InvalidArguments;
                }

                if (authType == AuthenticationType.ClientSecret)
                {
                    clientSecret = line;
                }
                else
                {
                    password = line;
                }
            }

            TimeSpan? timeout = null;
            var timeoutText = args.GetOption("timeout");
            if (!string.IsNullOrWhiteSpace(timeoutText))
            {
                if (!TimeSpan.TryParse(timeoutText, out var parsedTimeout))
                {
                    services.Console.Error.WriteLine($"Invalid --timeout '{timeoutText}'.");
                    return ExitCodes.InvalidArguments;
                }
                timeout = parsedTimeout;
            }

            var request = new ConnectionCreateRequest
            {
                Name = name,
                FileName = args.GetOption("file"),
                ConnectionString = connString,
                Url = url,
                AuthType = authType,
                ClientId = ConnectionArgumentHelper.ParseOptionalGuid(args.GetOption("client-id"), "client-id"),
                ClientSecret = clientSecret,
                TenantId = ConnectionArgumentHelper.ParseOptionalGuid(args.GetOption("tenant-id"), "tenant-id"),
                UserName = args.GetOption("username", "u"),
                UserDomain = args.GetOption("domain"),
                Password = password,
                CertificateThumbprint = args.GetOption("cert-thumbprint"),
                HomeRealmUrl = args.GetOption("home-realm-url"),
                ReplyUrl = args.GetOption("reply-url"),
                Timeout = timeout,
                UseMfa = args.HasFlag("use-mfa", "mfa"),
                SaveSecret = !args.HasFlag("no-save-secret")
            };

            var saved = services.ConnectionService.AddConnection(request);
            var payload = new
            {
                Status = "Added",
                Name = saved.Detail.ConnectionName,
                Id = saved.Detail.ConnectionId,
                File = saved.FileName,
                FilePath = saved.FilePath
            };

            if (args.Global.Format == OutputFormat.Json)
            {
                OutputFormatter.WriteObject(services.Console, OutputFormat.Json, payload, Array.Empty<KeyValuePair<string, string>>());
            }
            else if (!args.Global.Quiet)
            {
                services.Console.Out.WriteLine($"Added connection '{saved.Detail.ConnectionName}' ({saved.Detail.ConnectionId}) to '{saved.FileName}'.");
            }

            return ExitCodes.Success;
        }

        private static int ExecuteUpdate(ParsedCliArgs args, CliRuntimeServices services)
        {
            var target = args.Positionals.Count > 2 ? args.Positionals[2] : args.GetOption("name", "connection", "c");
            if (string.IsNullOrWhiteSpace(target))
            {
                services.Console.Error.WriteLine("Connection name or ID is required.");
                return ExitCodes.InvalidArguments;
            }

            if (args.HasFlag("clear-impersonation") || !string.IsNullOrWhiteSpace(args.GetOption("impersonate")))
            {
                services.Console.Error.WriteLine("Impersonation is session-scoped in XrmToolBox and is not stored in connection XML files. Pass --impersonate <guid> on commands that connect.");
                return ExitCodes.InvalidArguments;
            }

            try
            {
                bool? useMfa = args.Options.ContainsKey("use-mfa") || args.Options.ContainsKey("mfa")
                    ? (bool?)args.HasFlag("use-mfa", "mfa")
                    : null;

                var updated = services.ConnectionService.UpdateConnection(
                    target,
                    fileFilter: args.GetOption("file"),
                    newName: args.GetOption("new-name"),
                    newUrl: args.GetOption("url"),
                    newTimeout: args.GetOption("timeout"),
                    useMfa: useMfa,
                    clientId: ConnectionArgumentHelper.ParseOptionalGuid(args.GetOption("client-id"), "client-id"),
                    replyUrl: args.GetOption("reply-url"));

                if (args.Global.Format == OutputFormat.Json)
                {
                    OutputFormatter.WriteObject(
                        services.Console,
                        OutputFormat.Json,
                        new { Status = "Updated", Name = updated.Detail.ConnectionName, Id = updated.Detail.ConnectionId },
                        Array.Empty<KeyValuePair<string, string>>());
                }
                else if (!args.Global.Quiet)
                {
                    services.Console.Out.WriteLine($"Updated connection '{updated.Detail.ConnectionName}'.");
                }

                return ExitCodes.Success;
            }
            catch (KeyNotFoundException ex)
            {
                services.Console.Error.WriteLine(ex.Message);
                return ExitCodes.NotFound;
            }
        }

        private static int ExecuteRemove(ParsedCliArgs args, CliRuntimeServices services)
        {
            var target = args.Positionals.Count > 2 ? args.Positionals[2] : args.GetOption("name", "connection", "c");
            if (string.IsNullOrWhiteSpace(target))
            {
                services.Console.Error.WriteLine("Connection name or ID is required.");
                return ExitCodes.InvalidArguments;
            }

            var fileFilter = args.GetOption("file");
            var existing = services.ConnectionService.FindSavedConnection(target, fileFilter);
            if (existing == null)
            {
                services.Console.Error.WriteLine($"Connection '{target}' was not found.");
                return ExitCodes.NotFound;
            }

            if (!args.HasFlag("yes", "y"))
            {
                if (args.Global.NonInteractive || !services.Console.Confirm($"Remove connection '{existing.Detail.ConnectionName}' from '{existing.FileName}'?"))
                {
                    services.Console.Error.WriteLine("Operation cancelled. Pass --yes to confirm non-interactively.");
                    return ExitCodes.InvalidArguments;
                }
            }

            services.ConnectionService.RemoveConnection(target, fileFilter);
            if (args.Global.Format == OutputFormat.Json)
            {
                OutputFormatter.WriteObject(
                    services.Console,
                    OutputFormat.Json,
                    new { Status = "Removed", Name = existing.Detail.ConnectionName, Id = existing.Detail.ConnectionId },
                    Array.Empty<KeyValuePair<string, string>>());
            }
            else if (!args.Global.Quiet)
            {
                services.Console.Out.WriteLine($"Removed connection '{existing.Detail.ConnectionName}'.");
            }

            return ExitCodes.Success;
        }

        private static async Task<int> ExecuteTestAsync(ParsedCliArgs args, CliRuntimeServices services, CancellationToken ct)
        {
            var positionalName = args.Positionals.Count > 2 ? args.Positionals[2] : null;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                var result = await ConnectionArgumentHelper.ConnectAsync(services, args, ct, positionalName);
                sw.Stop();

                var payload = new
                {
                    Connected = true,
                    ConnectionName = result.ConnectionDetail?.ConnectionName,
                    OrganizationId = result.OrganizationId,
                    OrganizationFriendlyName = result.OrganizationFriendlyName,
                    OrganizationVersion = result.ConnectionDetail?.OrganizationVersion,
                    EnvironmentId = result.ConnectionDetail?.EnvironmentId,
                    WebApplicationUrl = result.ConnectionDetail?.WebApplicationUrl,
                    UserId = result.UserId,
                    BusinessUnitId = result.BusinessUnitId,
                    LatencyMs = sw.ElapsedMilliseconds
                };

                OutputFormatter.WriteObject(
                    services.Console,
                    args.Global.Format,
                    payload,
                    new[]
                    {
                        new KeyValuePair<string, string>("Connected", "True"),
                        new KeyValuePair<string, string>("ConnectionName", payload.ConnectionName),
                        new KeyValuePair<string, string>("Organization", payload.OrganizationFriendlyName),
                        new KeyValuePair<string, string>("OrganizationId", payload.OrganizationId.ToString()),
                        new KeyValuePair<string, string>("Version", payload.OrganizationVersion),
                        new KeyValuePair<string, string>("UserId", payload.UserId.ToString()),
                        new KeyValuePair<string, string>("LatencyMs", payload.LatencyMs.ToString())
                    });

                return ExitCodes.Success;
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                services.Console.Error.WriteLine($"Connection test failed: {ex.Message}");
                return ExitCodes.ConnectionFailed;
            }
        }

        private static int ExecuteFiles(ParsedCliArgs args, CliRuntimeServices services)
        {
            var files = services.ConnectionService.LoadConnectionFiles();
            var payload = files.Select(f => new
            {
                f.Name,
                f.Path,
                ConnectionCount = f.Connections?.Connections?.Count ?? 0,
                f.LastUsed
            }).ToList();

            OutputFormatter.WriteData(
                services.Console,
                args.Global.Format,
                payload,
                new[] { "Name", "Count", "Path" },
                payload.Select(p => new[] { p.Name ?? string.Empty, p.ConnectionCount.ToString(), p.Path ?? string.Empty }));

            return ExitCodes.Success;
        }
    }
}
