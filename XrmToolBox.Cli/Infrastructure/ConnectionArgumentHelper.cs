using McTools.Xrm.Connection;
using Microsoft.Xrm.Tooling.Connector;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using XrmToolBox.Core.Connections;

namespace XrmToolBox.Cli.Infrastructure
{
    public sealed class CliConnectionException : Exception
    {
        public CliConnectionException(string message, Exception innerException = null)
            : base(message, innerException)
        {
        }
    }

    public static class ConnectionArgumentHelper
    {
        public static bool HasConnectionArguments(ParsedCliArgs args)
        {
            return !string.IsNullOrWhiteSpace(args.GetOption("connection", "c"))
                || !string.IsNullOrWhiteSpace(args.Global.ProtocolConnection)
                || !string.IsNullOrWhiteSpace(args.GetOption("connection-string", "cs"))
                || !string.IsNullOrWhiteSpace(args.GetOption("url"))
                || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("XTB_CONNECTION_STRING"));
        }

        public static ConnectionResolveRequest BuildResolveRequest(
            ParsedCliArgs args,
            ICliConsole console,
            string connectionOverride = null,
            bool includeFileOption = true)
        {
            var connectionNameOrId = connectionOverride
                ?? args.GetOption("connection", "c")
                ?? args.Global.ProtocolConnection;

            var connString = args.GetOption("connection-string", "cs");
            var url = args.GetOption("url");
            var authTypeText = args.GetOption("auth-type");
            AuthenticationType? authType = null;
            if (!string.IsNullOrWhiteSpace(authTypeText))
            {
                if (!Enum.TryParse<AuthenticationType>(authTypeText, true, out var parsedAuth))
                {
                    throw new ArgumentException($"Invalid auth-type '{authTypeText}'. Valid values: {string.Join(", ", Enum.GetNames(typeof(AuthenticationType)))}.");
                }
                authType = parsedAuth;
            }

            Guid? clientId = ParseOptionalGuid(args.GetOption("client-id"), "client-id");
            Guid? tenantId = ParseOptionalGuid(args.GetOption("tenant-id"), "tenant-id");

            var password = args.GetOption("password", "p");
            var clientSecret = args.GetOption("client-secret");

            if (args.HasFlag("secret-stdin", "password-stdin"))
            {
                var line = console.In.ReadLine()
                    ?? throw new ArgumentException("No secret input received on standard input.");
                if (authType == AuthenticationType.ClientSecret || !string.IsNullOrEmpty(args.GetOption("client-id")))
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
                    throw new ArgumentException($"Invalid --timeout '{timeoutText}'.");
                }
                timeout = parsedTimeout;
            }

            return new ConnectionResolveRequest
            {
                ConnectionNameOrId = connectionNameOrId,
                FileName = includeFileOption ? args.GetOption("connection-file", "file") : args.GetOption("connection-file"),
                ConnectionString = connString,
                Url = url,
                AuthType = authType,
                ClientId = clientId,
                ClientSecret = clientSecret,
                TenantId = tenantId,
                UserName = args.GetOption("username", "u"),
                UserDomain = args.GetOption("domain"),
                Password = password,
                CertificateThumbprint = args.GetOption("cert-thumbprint"),
                HomeRealmUrl = args.GetOption("home-realm-url"),
                ReplyUrl = args.GetOption("reply-url"),
                Timeout = timeout,
                ImpersonateUserId = args.GetOption("impersonate"),
                UseMfa = args.HasFlag("use-mfa", "mfa"),
                SecretPromptCallback = detail =>
                {
                    if (args.Global.NonInteractive)
                    {
                        return null;
                    }

                    var kind = detail.NewAuthType == AuthenticationType.ClientSecret ? "client secret" : "password";
                    return console.ReadSecret($"Enter {kind} for '{detail.ConnectionName}': ");
                }
            };
        }

        public static async Task<ConnectedOrganizationResult> ConnectAsync(
            CliRuntimeServices services,
            ParsedCliArgs args,
            CancellationToken ct,
            string connectionOverride = null,
            bool includeFileOption = true)
        {
            var req = BuildResolveRequest(args, services.Console, connectionOverride, includeFileOption);
            if (string.IsNullOrWhiteSpace(req.ConnectionNameOrId) &&
                string.IsNullOrWhiteSpace(req.ConnectionString) &&
                string.IsNullOrWhiteSpace(req.Url) &&
                string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("XTB_CONNECTION_STRING")))
            {
                if (args.Global.NonInteractive)
                {
                    throw new InvalidOperationException("No connection specified. Use --connection, --connection-string, or --url.");
                }

                var saved = services.ConnectionService.ListConnections();
                if (saved.Count == 0)
                {
                    throw new InvalidOperationException("No saved connections found. Add one via 'connection add' or pass --connection-string / --url.");
                }

                services.Console.Error.WriteLine("Select a connection:");
                for (int i = 0; i < saved.Count; i++)
                {
                    services.Console.Error.WriteLine($"  [{i + 1}] {saved[i].Detail.ConnectionName} ({saved[i].Detail.WebApplicationUrl ?? saved[i].Detail.OriginalUrl})");
                }
                services.Console.Error.Write("Choice [1-" + saved.Count + ", q=cancel]: ");
                var choiceText = services.Console.ReadLine();
                if (choiceText == null)
                {
                    throw new OperationCanceledException("Connection selection cancelled (end of input).");
                }

                var trimmed = choiceText.Trim();
                if (string.IsNullOrEmpty(trimmed) ||
                    string.Equals(trimmed, "q", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(trimmed, "cancel", StringComparison.OrdinalIgnoreCase) ||
                    trimmed == "0")
                {
                    throw new OperationCanceledException("Connection selection cancelled.");
                }

                if (!int.TryParse(trimmed, out var choice) || choice < 1 || choice > saved.Count)
                {
                    throw new InvalidOperationException("Invalid connection selection.");
                }

                req.ConnectionNameOrId = saved[choice - 1].Detail.ConnectionId?.ToString() ?? saved[choice - 1].Detail.ConnectionName;
            }

            Action<string> stepLogger = step =>
            {
                if (args.Global.Verbose && !args.Global.Quiet && !string.IsNullOrWhiteSpace(step))
                {
                    services.Console.Error.WriteLine($"[connect] {step}");
                }
            };

            try
            {
                return await services.Connector(req, stepLogger, ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (KeyNotFoundException)
            {
                throw;
            }
            catch (ArgumentException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new CliConnectionException(ex.Message, ex);
            }
        }

        public static Guid? ParseOptionalGuid(string value, string optionName)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            if (!Guid.TryParse(value, out var g))
            {
                throw new ArgumentException($"Option '--{optionName}' must be a valid GUID.");
            }
            return g;
        }
    }
}
