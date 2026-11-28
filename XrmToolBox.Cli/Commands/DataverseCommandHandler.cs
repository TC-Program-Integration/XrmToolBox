using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using XrmToolBox.Cli.Infrastructure;

namespace XrmToolBox.Cli.Commands
{
    public class DataverseCommandHandler : ICliCommandHandler
    {
        public string Name => "dataverse";
        public IReadOnlyList<string> Aliases => new[] { "dv", "crm" };
        public string Description => "Execute built-in Dataverse commands (WhoAmI, FetchXML query, metadata, solutions, publish).";

        public void WriteHelp(ICliConsole console)
        {
            console.Out.WriteLine("Usage: xtb dataverse <subcommand> [connection-options] [options]");
            console.Out.WriteLine();
            console.Out.WriteLine("Subcommands:");
            console.Out.WriteLine("  whoami                                                            Show connected user & organization info");
            console.Out.WriteLine("  query     (--fetchxml <xml> | --file <path.xml>) [--all-pages]    Execute FetchXML query");
            console.Out.WriteLine("  entities  [--search <text>] [--custom-only]                       List entity metadata");
            console.Out.WriteLine("  entity    <logicalName> [--attributes]                            Inspect entity and attribute metadata");
            console.Out.WriteLine("  solution  list [--managed | --unmanaged]                          List solutions");
            console.Out.WriteLine("  solution  export --name <uniqueName> --output <file.zip> [--managed]");
            console.Out.WriteLine("  solution  import --file <file.zip> [--overwrite] [--publish] [--async] [--timeout <sec>]");
            console.Out.WriteLine("  publish   [--entity <logicalName> | --all]                        Publish customizations");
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
                case "whoami":
                    return await ExecuteWhoAmIAsync(args, services, cancellationToken);
                case "query":
                    return await ExecuteQueryAsync(args, services, cancellationToken);
                case "entities":
                    return await ExecuteEntitiesAsync(args, services, cancellationToken);
                case "entity":
                    return await ExecuteEntityAsync(args, services, cancellationToken);
                case "solution":
                case "solutions":
                    return await ExecuteSolutionAsync(args, services, cancellationToken);
                case "publish":
                    return await ExecutePublishAsync(args, services, cancellationToken);
                default:
                    services.Console.Error.WriteLine($"Unknown dataverse subcommand '{sub}'.");
                    WriteHelp(services.Console);
                    return ExitCodes.InvalidArguments;
            }
        }

        private static async Task<int> ExecuteWhoAmIAsync(ParsedCliArgs args, CliRuntimeServices services, CancellationToken ct)
        {
            var conn = await ConnectionArgumentHelper.ConnectAsync(services, args, ct);
            var whoAmI = (WhoAmIResponse)conn.Service.Execute(new WhoAmIRequest());

            var payload = new
            {
                whoAmI.UserId,
                whoAmI.BusinessUnitId,
                whoAmI.OrganizationId,
                ConnectionName = conn.ConnectionDetail?.ConnectionName,
                OrganizationFriendlyName = conn.OrganizationFriendlyName ?? conn.ConnectionDetail?.OrganizationFriendlyName,
                OrganizationVersion = conn.ConnectionDetail?.OrganizationVersion,
                EnvironmentId = conn.ConnectionDetail?.EnvironmentId,
                WebApplicationUrl = conn.ConnectionDetail?.WebApplicationUrl
            };

            OutputFormatter.WriteObject(
                services.Console,
                args.Global.Format,
                payload,
                new[]
                {
                    new KeyValuePair<string, string>("UserId", payload.UserId.ToString()),
                    new KeyValuePair<string, string>("BusinessUnitId", payload.BusinessUnitId.ToString()),
                    new KeyValuePair<string, string>("OrganizationId", payload.OrganizationId.ToString()),
                    new KeyValuePair<string, string>("ConnectionName", payload.ConnectionName ?? string.Empty),
                    new KeyValuePair<string, string>("Organization", payload.OrganizationFriendlyName ?? string.Empty),
                    new KeyValuePair<string, string>("Version", payload.OrganizationVersion ?? string.Empty),
                    new KeyValuePair<string, string>("EnvironmentId", payload.EnvironmentId ?? string.Empty),
                    new KeyValuePair<string, string>("WebApplicationUrl", payload.WebApplicationUrl ?? string.Empty)
                });

            return ExitCodes.Success;
        }

        private static async Task<int> ExecuteQueryAsync(ParsedCliArgs args, CliRuntimeServices services, CancellationToken ct)
        {
            var fetchXml = args.GetOption("fetchxml", "fetch");
            var fetchFile = args.GetOption("file", "f");
            if (string.IsNullOrWhiteSpace(fetchXml) && !string.IsNullOrWhiteSpace(fetchFile))
            {
                if (!File.Exists(fetchFile))
                {
                    services.Console.Error.WriteLine($"FetchXML file '{fetchFile}' not found.");
                    return ExitCodes.NotFound;
                }
                fetchXml = File.ReadAllText(fetchFile);
            }
            if (string.IsNullOrWhiteSpace(fetchXml) && args.Positionals.Count > 2)
            {
                fetchXml = args.Positionals[2];
            }
            if (string.IsNullOrWhiteSpace(fetchXml))
            {
                services.Console.Error.WriteLine("Provide --fetchxml <xml> or --file <path.xml>.");
                return ExitCodes.InvalidArguments;
            }

            var allPages = args.HasFlag("all-pages");
            var conn = await ConnectionArgumentHelper.ConnectAsync(services, args, ct);

            var entities = new List<Entity>();
            var currentXml = fetchXml;
            int page = 1;
            string pagingCookie = null;

            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var pagedXml = allPages && (page > 1 || pagingCookie != null)
                    ? ApplyPagingToFetchXml(currentXml, page, pagingCookie)
                    : currentXml;

                var ec = conn.Service.RetrieveMultiple(new FetchExpression(pagedXml));
                entities.AddRange(ec.Entities);

                if (!allPages || !ec.MoreRecords || string.IsNullOrEmpty(ec.PagingCookie))
                {
                    break;
                }

                pagingCookie = ec.PagingCookie;
                page++;
            }

            var columns = entities
                .SelectMany(e => e.Attributes.Keys)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var jsonRecords = entities.Select(DataverseValueFormatter.EntityToJsonDictionary).ToList();
            var headers = new[] { "Id" }.Concat(columns).ToArray();
            var rows = entities.Select(e =>
            {
                var row = new string[headers.Length];
                row[0] = e.Id.ToString();
                for (int i = 0; i < columns.Count; i++)
                {
                    row[i + 1] = DataverseValueFormatter.ToDisplayString(e, columns[i]);
                }
                return row;
            });

            OutputFormatter.WriteData(services.Console, args.Global.Format, jsonRecords, headers, rows);
            return ExitCodes.Success;
        }

        private static async Task<int> ExecuteEntitiesAsync(ParsedCliArgs args, CliRuntimeServices services, CancellationToken ct)
        {
            var search = args.GetOption("search", "s");
            var customOnly = args.HasFlag("custom-only");

            var conn = await ConnectionArgumentHelper.ConnectAsync(services, args, ct);
            var response = (RetrieveAllEntitiesResponse)conn.Service.Execute(new RetrieveAllEntitiesRequest
            {
                EntityFilters = EntityFilters.Entity,
                RetrieveAsIfPublished = true
            });

            var list = (response.EntityMetadata ?? Array.Empty<EntityMetadata>()).AsEnumerable();
            if (customOnly)
            {
                list = list.Where(e => e.IsCustomEntity == true);
            }
            if (!string.IsNullOrWhiteSpace(search))
            {
                list = list.Where(e =>
                    (e.LogicalName ?? string.Empty).IndexOf(search, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    (e.DisplayName?.UserLocalizedLabel?.Label ?? string.Empty).IndexOf(search, StringComparison.OrdinalIgnoreCase) >= 0);
            }

            var ordered = list.OrderBy(e => e.LogicalName, StringComparer.OrdinalIgnoreCase).ToList();
            var payload = ordered.Select(e => new
            {
                e.LogicalName,
                DisplayName = e.DisplayName?.UserLocalizedLabel?.Label,
                e.SchemaName,
                e.ObjectTypeCode,
                IsCustomEntity = e.IsCustomEntity ?? false,
                e.PrimaryIdAttribute,
                e.PrimaryNameAttribute
            }).ToList();

            OutputFormatter.WriteData(
                services.Console,
                args.Global.Format,
                payload,
                new[] { "LogicalName", "DisplayName", "ETC", "Custom", "PrimaryId", "PrimaryName" },
                payload.Select(p => new[]
                {
                    p.LogicalName ?? string.Empty,
                    p.DisplayName ?? string.Empty,
                    p.ObjectTypeCode?.ToString() ?? string.Empty,
                    p.IsCustomEntity.ToString(),
                    p.PrimaryIdAttribute ?? string.Empty,
                    p.PrimaryNameAttribute ?? string.Empty
                }));

            return ExitCodes.Success;
        }

        private static async Task<int> ExecuteEntityAsync(ParsedCliArgs args, CliRuntimeServices services, CancellationToken ct)
        {
            var logicalName = args.Positionals.Count > 2 ? args.Positionals[2] : args.GetOption("name", "logical-name");
            if (string.IsNullOrWhiteSpace(logicalName))
            {
                services.Console.Error.WriteLine("Entity logical name is required.");
                return ExitCodes.InvalidArguments;
            }

            var conn = await ConnectionArgumentHelper.ConnectAsync(services, args, ct);
            var response = (RetrieveEntityResponse)conn.Service.Execute(new RetrieveEntityRequest
            {
                LogicalName = logicalName,
                EntityFilters = EntityFilters.Entity | EntityFilters.Attributes,
                RetrieveAsIfPublished = true
            });

            var meta = response.EntityMetadata;
            var attributes = (meta.Attributes ?? Array.Empty<AttributeMetadata>())
                .OrderBy(a => a.LogicalName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var payload = new
            {
                meta.LogicalName,
                meta.SchemaName,
                DisplayName = meta.DisplayName?.UserLocalizedLabel?.Label,
                meta.ObjectTypeCode,
                IsCustomEntity = meta.IsCustomEntity ?? false,
                meta.PrimaryIdAttribute,
                meta.PrimaryNameAttribute,
                Attributes = attributes.Select(a => new
                {
                    a.LogicalName,
                    a.SchemaName,
                    DisplayName = a.DisplayName?.UserLocalizedLabel?.Label,
                    AttributeType = a.AttributeType?.ToString(),
                    RequiredLevel = a.RequiredLevel?.Value.ToString(),
                    IsCustomAttribute = a.IsCustomAttribute ?? false
                }).ToList()
            };

            if (args.Global.Format == OutputFormat.Json)
            {
                OutputFormatter.WriteObject(services.Console, OutputFormat.Json, payload, Array.Empty<KeyValuePair<string, string>>());
                return ExitCodes.Success;
            }

            if (args.HasFlag("attributes"))
            {
                OutputFormatter.WriteData(
                    services.Console,
                    args.Global.Format,
                    payload.Attributes,
                    new[] { "LogicalName", "DisplayName", "Type", "Required", "Custom" },
                    payload.Attributes.Select(a => new[]
                    {
                        a.LogicalName ?? string.Empty,
                        a.DisplayName ?? string.Empty,
                        a.AttributeType ?? string.Empty,
                        a.RequiredLevel ?? string.Empty,
                        a.IsCustomAttribute.ToString()
                    }));
                return ExitCodes.Success;
            }

            OutputFormatter.WriteObject(
                services.Console,
                args.Global.Format,
                payload,
                new[]
                {
                    new KeyValuePair<string, string>("LogicalName", payload.LogicalName),
                    new KeyValuePair<string, string>("SchemaName", payload.SchemaName),
                    new KeyValuePair<string, string>("DisplayName", payload.DisplayName ?? string.Empty),
                    new KeyValuePair<string, string>("ObjectTypeCode", payload.ObjectTypeCode?.ToString() ?? string.Empty),
                    new KeyValuePair<string, string>("IsCustomEntity", payload.IsCustomEntity.ToString()),
                    new KeyValuePair<string, string>("PrimaryIdAttribute", payload.PrimaryIdAttribute ?? string.Empty),
                    new KeyValuePair<string, string>("PrimaryNameAttribute", payload.PrimaryNameAttribute ?? string.Empty),
                    new KeyValuePair<string, string>("AttributeCount", attributes.Count.ToString())
                });

            if (args.Global.Format == OutputFormat.Table)
            {
                services.Console.Out.WriteLine();
                OutputFormatter.WriteTable(
                    services.Console,
                    new[] { "LogicalName", "DisplayName", "Type", "Required", "Custom" },
                    payload.Attributes.Select(a => new[]
                    {
                        a.LogicalName ?? string.Empty,
                        a.DisplayName ?? string.Empty,
                        a.AttributeType ?? string.Empty,
                        a.RequiredLevel ?? string.Empty,
                        a.IsCustomAttribute.ToString()
                    }));
            }

            return ExitCodes.Success;
        }

        private static async Task<int> ExecuteSolutionAsync(ParsedCliArgs args, CliRuntimeServices services, CancellationToken ct)
        {
            var action = args.Positionals.Count > 2 ? args.Positionals[2].ToLowerInvariant() : "list";
            switch (action)
            {
                case "list":
                case "ls":
                    return await ExecuteSolutionListAsync(args, services, ct);
                case "export":
                    return await ExecuteSolutionExportAsync(args, services, ct);
                case "import":
                    return await ExecuteSolutionImportAsync(args, services, ct);
                default:
                    services.Console.Error.WriteLine($"Unknown solution subcommand '{action}'. Supported: list, export, import.");
                    return ExitCodes.InvalidArguments;
            }
        }

        private static async Task<int> ExecuteSolutionListAsync(ParsedCliArgs args, CliRuntimeServices services, CancellationToken ct)
        {
            var conn = await ConnectionArgumentHelper.ConnectAsync(services, args, ct);
            var query = new QueryExpression("solution")
            {
                ColumnSet = new ColumnSet("uniquename", "friendlyname", "version", "ismanaged", "installedon", "publisherid"),
                Criteria = new FilterExpression()
            };
            query.Criteria.AddCondition("isvisible", ConditionOperator.Equal, true);

            if (args.HasFlag("managed"))
            {
                query.Criteria.AddCondition("ismanaged", ConditionOperator.Equal, true);
            }
            else if (args.HasFlag("unmanaged"))
            {
                query.Criteria.AddCondition("ismanaged", ConditionOperator.Equal, false);
            }

            query.AddOrder("uniquename", OrderType.Ascending);

            var ec = conn.Service.RetrieveMultiple(query);
            var payload = ec.Entities.Select(e => new
            {
                UniqueName = e.GetAttributeValue<string>("uniquename"),
                FriendlyName = e.GetAttributeValue<string>("friendlyname"),
                Version = e.GetAttributeValue<string>("version"),
                IsManaged = e.GetAttributeValue<bool>("ismanaged"),
                Publisher = e.GetAttributeValue<EntityReference>("publisherid")?.Name,
                InstalledOn = e.GetAttributeValue<DateTime?>("installedon")
            }).ToList();

            OutputFormatter.WriteData(
                services.Console,
                args.Global.Format,
                payload,
                new[] { "UniqueName", "FriendlyName", "Version", "Managed", "Publisher" },
                payload.Select(p => new[]
                {
                    p.UniqueName ?? string.Empty,
                    p.FriendlyName ?? string.Empty,
                    p.Version ?? string.Empty,
                    p.IsManaged.ToString(),
                    p.Publisher ?? string.Empty
                }));

            return ExitCodes.Success;
        }

        private static async Task<int> ExecuteSolutionExportAsync(ParsedCliArgs args, CliRuntimeServices services, CancellationToken ct)
        {
            var uniqueName = args.GetOption("name", "solution") ?? (args.Positionals.Count > 3 ? args.Positionals[3] : null);
            var outputPath = args.GetOption("output", "o");
            if (string.IsNullOrWhiteSpace(uniqueName) || string.IsNullOrWhiteSpace(outputPath))
            {
                services.Console.Error.WriteLine("Usage: xtb dataverse solution export --name <uniqueName> --output <file.zip> [--managed]");
                return ExitCodes.InvalidArguments;
            }

            var managed = args.HasFlag("managed");
            var conn = await ConnectionArgumentHelper.ConnectAsync(services, args, ct);
            var response = (ExportSolutionResponse)conn.Service.Execute(new ExportSolutionRequest
            {
                SolutionName = uniqueName,
                Managed = managed
            });

            var dir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllBytes(outputPath, response.ExportSolutionFile);

            var payload = new
            {
                SolutionName = uniqueName,
                Managed = managed,
                OutputPath = Path.GetFullPath(outputPath),
                Bytes = response.ExportSolutionFile?.Length ?? 0
            };

            OutputFormatter.WriteObject(
                services.Console,
                args.Global.Format,
                payload,
                new[]
                {
                    new KeyValuePair<string, string>("SolutionName", payload.SolutionName),
                    new KeyValuePair<string, string>("Managed", payload.Managed.ToString()),
                    new KeyValuePair<string, string>("OutputPath", payload.OutputPath),
                    new KeyValuePair<string, string>("Bytes", payload.Bytes.ToString())
                });

            return ExitCodes.Success;
        }

        private static async Task<int> ExecuteSolutionImportAsync(ParsedCliArgs args, CliRuntimeServices services, CancellationToken ct)
        {
            var filePath = args.GetOption("file", "f") ?? (args.Positionals.Count > 3 ? args.Positionals[3] : null);
            if (string.IsNullOrWhiteSpace(filePath))
            {
                services.Console.Error.WriteLine("Usage: xtb dataverse solution import --file <file.zip> [--overwrite] [--publish] [--async] [--timeout <sec>]");
                return ExitCodes.InvalidArguments;
            }

            if (!File.Exists(filePath))
            {
                services.Console.Error.WriteLine($"Solution file '{filePath}' not found.");
                return ExitCodes.NotFound;
            }

            var overwrite = args.HasFlag("overwrite");
            var publish = args.HasFlag("publish");
            var useAsync = args.HasFlag("async");
            var timeoutSeconds = 1800;
            var timeoutArg = args.GetOption("timeout");
            if (!string.IsNullOrWhiteSpace(timeoutArg) && (!int.TryParse(timeoutArg, out timeoutSeconds) || timeoutSeconds <= 0))
            {
                services.Console.Error.WriteLine("--timeout must be a positive number of seconds.");
                return ExitCodes.InvalidArguments;
            }

            var importJobId = Guid.NewGuid();
            var bytes = File.ReadAllBytes(filePath);
            var importReq = new ImportSolutionRequest
            {
                CustomizationFile = bytes,
                OverwriteUnmanagedCustomizations = overwrite,
                PublishWorkflows = publish,
                ImportJobId = importJobId
            };

            var conn = await ConnectionArgumentHelper.ConnectAsync(services, args, ct);
            Guid? asyncJobId = null;
            if (useAsync)
            {
                var asyncResp = (ExecuteAsyncResponse)conn.Service.Execute(new ExecuteAsyncRequest { Request = importReq });
                asyncJobId = asyncResp.AsyncJobId;

                var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    var op = conn.Service.Retrieve("asyncoperation", asyncJobId.Value, new ColumnSet("statecode", "statuscode", "friendlymessage", "message", "errorcode"));
                    var stateCode = op.GetAttributeValue<OptionSetValue>("statecode")?.Value ?? -1;
                    var statusCode = op.GetAttributeValue<OptionSetValue>("statuscode")?.Value ?? -1;

                    if (stateCode == 3)
                    {
                        if (statusCode == 30)
                        {
                            break;
                        }

                        var errMsg = op.GetAttributeValue<string>("friendlymessage")
                            ?? op.GetAttributeValue<string>("message")
                            ?? $"Async solution import ended with statuscode {statusCode}.";
                        services.Console.Error.WriteLine(errMsg);
                        return ExitCodes.GeneralError;
                    }

                    if (DateTime.UtcNow >= deadline)
                    {
                        services.Console.Error.WriteLine($"Timed out waiting for async solution import job {asyncJobId} after {timeoutSeconds}s.");
                        return ExitCodes.GeneralError;
                    }

                    await Task.Delay(services.AsyncOperationPollIntervalMs, ct);
                }
            }
            else
            {
                conn.Service.Execute(importReq);
            }

            if (publish)
            {
                conn.Service.Execute(new PublishAllXmlRequest());
            }

            var payload = new
            {
                Imported = true,
                Async = useAsync,
                AsyncJobId = asyncJobId,
                File = Path.GetFullPath(filePath),
                Overwrite = overwrite,
                PublishedAll = publish,
                ImportJobId = importJobId
            };

            OutputFormatter.WriteObject(
                services.Console,
                args.Global.Format,
                payload,
                new[]
                {
                    new KeyValuePair<string, string>("Imported", "True"),
                    new KeyValuePair<string, string>("Async", useAsync.ToString()),
                    new KeyValuePair<string, string>("AsyncJobId", asyncJobId?.ToString() ?? string.Empty),
                    new KeyValuePair<string, string>("File", payload.File),
                    new KeyValuePair<string, string>("PublishedAll", payload.PublishedAll.ToString()),
                    new KeyValuePair<string, string>("ImportJobId", payload.ImportJobId.ToString())
                });

            return ExitCodes.Success;
        }

        private static async Task<int> ExecutePublishAsync(ParsedCliArgs args, CliRuntimeServices services, CancellationToken ct)
        {
            var entityName = args.GetOption("entity", "e");
            var conn = await ConnectionArgumentHelper.ConnectAsync(services, args, ct);

            if (!string.IsNullOrWhiteSpace(entityName) && !args.HasFlag("all"))
            {
                conn.Service.Execute(new PublishXmlRequest
                {
                    ParameterXml = $"<importexportxml><entities><entity>{System.Security.SecurityElement.Escape(entityName)}</entity></entities></importexportxml>"
                });
            }
            else
            {
                conn.Service.Execute(new PublishAllXmlRequest());
            }

            var payload = new
            {
                Published = true,
                Scope = string.IsNullOrWhiteSpace(entityName) || args.HasFlag("all") ? "All" : entityName
            };

            OutputFormatter.WriteObject(
                services.Console,
                args.Global.Format,
                payload,
                new[]
                {
                    new KeyValuePair<string, string>("Published", "True"),
                    new KeyValuePair<string, string>("Scope", payload.Scope)
                });

            return ExitCodes.Success;
        }

        public static string ApplyPagingToFetchXml(string fetchXml, int page, string pagingCookie)
        {
            var doc = XDocument.Parse(fetchXml);
            var root = doc.Root;
            if (root == null)
            {
                return fetchXml;
            }

            root.SetAttributeValue("page", page.ToString());
            if (!string.IsNullOrEmpty(pagingCookie))
            {
                root.SetAttributeValue("paging-cookie", pagingCookie);
            }

            return doc.ToString(SaveOptions.DisableFormatting);
        }
    }
}
