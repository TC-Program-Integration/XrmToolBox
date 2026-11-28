using McTools.Xrm.Connection;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.CSharp;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using System;
using System.CodeDom.Compiler;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.IO;
using System.IO.Packaging;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using XrmToolBox.Cli.Infrastructure;
using XrmToolBox.Core.Configuration;
using XrmToolBox.Core.Connections;
using XrmToolBox.Core.Plugins;
using XrmToolBox.Extensibility;
using Xunit;

namespace XrmToolBox.Cli.Tests
{
    [CollectionDefinition("XtbWorkspace", DisableParallelization = true)]
    public class XtbWorkspaceCollection : ICollectionFixture<object>
    {
    }

    internal sealed class TempXtbWorkspace : IDisposable
    {
        private readonly string previousRootPath;

        public TempXtbWorkspace()
        {
            try
            {
                if (Directory.Exists(Paths.XrmToolBoxPath))
                {
                    previousRootPath = Paths.XrmToolBoxPath;
                }
            }
            catch
            {
                previousRootPath = null;
            }

            RootPath = Path.Combine(Path.GetTempPath(), "XtbCliTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(RootPath);
            Directory.CreateDirectory(Path.Combine(RootPath, "Plugins"));
            Directory.CreateDirectory(Path.Combine(RootPath, "Settings"));
            Directory.CreateDirectory(Path.Combine(RootPath, "Connections"));
            Directory.CreateDirectory(Path.Combine(RootPath, "Logs"));

            Paths.OverrideRootPath(RootPath);
        }

        public string RootPath { get; }
        public string PluginsPath => Paths.PluginsPath;
        public string SettingsPath => Paths.SettingsPath;
        public string ConnectionsPath => Paths.ConnectionsPath;
        public string LogsPath => Paths.LogsPath;

        public CliRuntimeServices CreateServices(
            BufferedCliConsole console = null,
            Func<ConnectionResolveRequest, Action<string>, CancellationToken, Task<ConnectedOrganizationResult>> connector = null,
            ItSecurityChecker securityChecker = null)
        {
            return new CliRuntimeServices(
                console: console ?? new BufferedCliConsole(),
                settingsService: new XrmToolBoxSettingsService(),
                connectionService: new HeadlessConnectionService(),
                pluginCatalog: new PluginCatalogService(),
                securityChecker: securityChecker ?? new ItSecurityChecker(),
                connector: connector);
        }

        public void Dispose()
        {
            try
            {
                if (!string.IsNullOrEmpty(previousRootPath) && Directory.Exists(previousRootPath))
                {
                    Paths.OverrideRootPath(previousRootPath);
                }
            }
            catch
            {
            }

            try
            {
                if (Directory.Exists(RootPath))
                {
                    Directory.Delete(RootPath, recursive: true);
                }
            }
            catch
            {
                // Loaded dynamic plugin DLLs stay mapped until AppDomain teardown.
            }
        }
    }

    internal sealed class BufferedCliConsole : ICliConsole
    {
        private readonly StringWriter stdout = new StringWriter();
        private readonly StringWriter stderr = new StringWriter();

        public BufferedCliConsole(string stdinText = "", bool isInputRedirected = false)
        {
            In = new StringReader(stdinText ?? string.Empty);
            IsInputRedirected = isInputRedirected;
        }

        public Queue<string> Secrets { get; } = new Queue<string>();
        public Queue<bool> Confirms { get; } = new Queue<bool>();

        public TextWriter Out => stdout;
        public TextWriter Error => stderr;
        public TextReader In { get; set; }
        public bool IsInputRedirected { get; set; }

        public string StdOut => stdout.ToString();
        public string StdErr => stderr.ToString();

        public string ReadLine() => In.ReadLine();

        public string ReadSecret(string prompt)
        {
            return Secrets.Count > 0 ? Secrets.Dequeue() : In.ReadLine();
        }

        public bool Confirm(string prompt, bool defaultYes = false)
        {
            if (Confirms.Count > 0)
            {
                return Confirms.Dequeue();
            }
            return !IsInputRedirected && defaultYes;
        }
    }

    internal static class MetadataReflectionHelper
    {
        public static void SetNonPublicProperty(object target, string propertyName, object value)
        {
            var prop = target.GetType().GetProperty(
                propertyName,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (prop == null)
            {
                throw new MissingMemberException(target.GetType().FullName, propertyName);
            }

            var setter = prop.GetSetMethod(true);
            if (setter == null)
            {
                throw new InvalidOperationException($"Property '{target.GetType().FullName}.{propertyName}' has no setter.");
            }

            setter.Invoke(target, new[] { value });
        }

        public static Label CreateLabel(string text)
        {
            return new Label(new LocalizedLabel(text, 1033), Array.Empty<LocalizedLabel>());
        }

        public static EntityMetadata CreateEntityMetadata(
            string logicalName,
            string schemaName,
            string displayName,
            int objectTypeCode,
            bool isCustomEntity,
            string primaryIdAttribute,
            string primaryNameAttribute,
            params AttributeMetadata[] attributes)
        {
            var meta = new EntityMetadata
            {
                LogicalName = logicalName,
                SchemaName = schemaName,
                DisplayName = CreateLabel(displayName)
            };
            SetNonPublicProperty(meta, nameof(EntityMetadata.ObjectTypeCode), objectTypeCode);
            SetNonPublicProperty(meta, nameof(EntityMetadata.IsCustomEntity), isCustomEntity);
            SetNonPublicProperty(meta, nameof(EntityMetadata.PrimaryIdAttribute), primaryIdAttribute);
            SetNonPublicProperty(meta, nameof(EntityMetadata.PrimaryNameAttribute), primaryNameAttribute);
            SetNonPublicProperty(meta, nameof(EntityMetadata.Attributes), attributes ?? Array.Empty<AttributeMetadata>());
            return meta;
        }

        public static AttributeMetadata CreateStringAttribute(
            string logicalName,
            string schemaName,
            string displayName,
            AttributeRequiredLevel requiredLevel,
            bool isCustomAttribute)
        {
            var attr = new StringAttributeMetadata
            {
                LogicalName = logicalName,
                SchemaName = schemaName,
                DisplayName = CreateLabel(displayName),
                RequiredLevel = new AttributeRequiredLevelManagedProperty(requiredLevel),
                MaxLength = 200
            };
            SetNonPublicProperty(attr, nameof(AttributeMetadata.AttributeType), AttributeTypeCode.String);
            SetNonPublicProperty(attr, nameof(AttributeMetadata.IsCustomAttribute), isCustomAttribute);
            return attr;
        }
    }

    internal sealed class FakeOrganizationService : IOrganizationService
    {
        public FakeOrganizationService()
        {
            Entities = new List<EntityMetadata>
            {
                MetadataReflectionHelper.CreateEntityMetadata(
                    "account",
                    "Account",
                    "Account",
                    1,
                    false,
                    "accountid",
                    "name",
                    MetadataReflectionHelper.CreateStringAttribute("name", "Name", "Account Name", AttributeRequiredLevel.ApplicationRequired, false),
                    MetadataReflectionHelper.CreateStringAttribute("accountnumber", "AccountNumber", "Account Number", AttributeRequiredLevel.None, false)),
                MetadataReflectionHelper.CreateEntityMetadata(
                    "new_invoice",
                    "new_invoice",
                    "Invoice Custom",
                    10042,
                    true,
                    "new_invoiceid",
                    "new_name",
                    MetadataReflectionHelper.CreateStringAttribute("new_name", "new_name", "Invoice Name", AttributeRequiredLevel.SystemRequired, true))
            };

            Solutions = new List<Entity>
            {
                CreateSolutionEntity("Active", "Active Solution", "1.0.0.0", false, "Default Publisher"),
                CreateSolutionEntity("ContosoCore", "Contoso Core", "2.1.4.0", true, "Contoso")
            };
        }

        public Guid UserId { get; set; } = Guid.Parse("11111111-1111-1111-1111-111111111111");
        public Guid BusinessUnitId { get; set; } = Guid.Parse("22222222-2222-2222-2222-222222222222");
        public Guid OrganizationId { get; set; } = Guid.Parse("33333333-3333-3333-3333-333333333333");
        public byte[] ExportedSolutionBytes { get; set; } = Encoding.UTF8.GetBytes("FAKE-SOLUTION-ZIP-CONTENT");

        public List<OrganizationRequest> ExecutedRequests { get; } = new List<OrganizationRequest>();
        public List<QueryBase> ExecutedQueries { get; } = new List<QueryBase>();
        public Queue<(int StateCode, int StatusCode, string FriendlyMessage)> AsyncOperationResponses { get; } = new Queue<(int, int, string)>();
        public List<EntityMetadata> Entities { get; }
        public List<Entity> Solutions { get; }

        private static Entity CreateSolutionEntity(string uniqueName, string friendlyName, string version, bool isManaged, string publisherName)
        {
            var e = new Entity("solution", Guid.NewGuid());
            e["uniquename"] = uniqueName;
            e["friendlyname"] = friendlyName;
            e["version"] = version;
            e["ismanaged"] = isManaged;
            e["publisherid"] = new EntityReference("publisher", Guid.NewGuid()) { Name = publisherName };
            e["installedon"] = new DateTime(2026, 1, 15, 10, 30, 0, DateTimeKind.Utc);
            return e;
        }

        public ConnectedOrganizationResult CreateConnectionResult(string name = "FAKE-DEV")
        {
            return new ConnectedOrganizationResult
            {
                Service = this,
                OrganizationFriendlyName = "Fake Contoso Org",
                OrganizationId = OrganizationId,
                UserId = UserId,
                BusinessUnitId = BusinessUnitId,
                ConnectionDetail = new ConnectionDetail
                {
                    ConnectionId = Guid.NewGuid(),
                    ConnectionName = name,
                    OrganizationFriendlyName = "Fake Contoso Org",
                    OrganizationVersion = "9.2.2601.100",
                    EnvironmentId = "env-fake-001",
                    WebApplicationUrl = "https://fake-dev.crm.dynamics.com"
                }
            };
        }

        public Guid Create(Entity entity) => Guid.NewGuid();
        public Entity Retrieve(string entityName, Guid id, ColumnSet columnSet)
        {
            if (string.Equals(entityName, "asyncoperation", StringComparison.OrdinalIgnoreCase))
            {
                var step = AsyncOperationResponses.Count > 0
                    ? AsyncOperationResponses.Dequeue()
                    : (3, 30, null);
                var op = new Entity("asyncoperation", id);
                op["statecode"] = new OptionSetValue(step.Item1);
                op["statuscode"] = new OptionSetValue(step.Item2);
                if (!string.IsNullOrEmpty(step.Item3))
                {
                    op["friendlymessage"] = step.Item3;
                }
                return op;
            }

            return new Entity(entityName, id);
        }
        public void Update(Entity entity) { }
        public void Delete(string entityName, Guid id) { }
        public void Associate(string entityName, Guid entityId, Relationship relationship, EntityReferenceCollection relatedEntities) { }
        public void Disassociate(string entityName, Guid entityId, Relationship relationship, EntityReferenceCollection relatedEntities) { }

        public OrganizationResponse Execute(OrganizationRequest request)
        {
            ExecutedRequests.Add(request);

            if (request is ExecuteAsyncRequest)
            {
                var resp = new ExecuteAsyncResponse();
                resp.Results["AsyncJobId"] = Guid.NewGuid();
                return resp;
            }

            if (request is WhoAmIRequest)
            {
                var resp = new WhoAmIResponse();
                resp.Results["UserId"] = UserId;
                resp.Results["BusinessUnitId"] = BusinessUnitId;
                resp.Results["OrganizationId"] = OrganizationId;
                return resp;
            }

            if (request is RetrieveAllEntitiesRequest)
            {
                var resp = new RetrieveAllEntitiesResponse();
                resp.Results["EntityMetadata"] = Entities.ToArray();
                return resp;
            }

            if (request is RetrieveEntityRequest retrieveEntity)
            {
                var found = Entities.FirstOrDefault(e =>
                    string.Equals(e.LogicalName, retrieveEntity.LogicalName, StringComparison.OrdinalIgnoreCase));
                var resp = new RetrieveEntityResponse();
                resp.Results["EntityMetadata"] = found;
                return resp;
            }

            if (request is ExportSolutionRequest)
            {
                var resp = new ExportSolutionResponse();
                resp.Results["ExportSolutionFile"] = ExportedSolutionBytes;
                return resp;
            }

            if (request is ImportSolutionRequest)
            {
                return new ImportSolutionResponse();
            }

            if (request is PublishXmlRequest)
            {
                return new PublishXmlResponse();
            }

            if (request is PublishAllXmlRequest)
            {
                return new PublishAllXmlResponse();
            }

            return new OrganizationResponse();
        }

        public EntityCollection RetrieveMultiple(QueryBase query)
        {
            ExecutedQueries.Add(query);

            if (query is FetchExpression fetch)
            {
                return HandleFetch(fetch.Query);
            }

            if (query is QueryExpression qe && string.Equals(qe.EntityName, "solution", StringComparison.OrdinalIgnoreCase))
            {
                IEnumerable<Entity> list = Solutions;
                foreach (var cond in qe.Criteria.Conditions)
                {
                    if (string.Equals(cond.AttributeName, "ismanaged", StringComparison.OrdinalIgnoreCase) && cond.Values.Count > 0)
                    {
                        var expected = (bool)cond.Values[0];
                        list = list.Where(s => s.GetAttributeValue<bool>("ismanaged") == expected);
                    }
                }
                return new EntityCollection(list.ToList()) { EntityName = "solution" };
            }

            return new EntityCollection();
        }

        private static EntityCollection HandleFetch(string fetchXml)
        {
            var isPage2 = fetchXml.IndexOf("paging-cookie", StringComparison.OrdinalIgnoreCase) >= 0 ||
                          fetchXml.IndexOf("page=\"2\"", StringComparison.OrdinalIgnoreCase) >= 0;

            if (!isPage2)
            {
                var a1 = new Entity("account", Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001"));
                a1["name"] = "Contoso Ltd";
                a1["industrycode"] = new OptionSetValue(1);
                a1.FormattedValues["industrycode"] = "Accounting";
                a1["revenue"] = new Money(1250000.50m);
                a1["primarycontactid"] = new EntityReference("contact", Guid.Parse("bbbbbbbb-0000-0000-0000-000000000001")) { Name = "Ada Lovelace" };
                a1["owner.fullname"] = new AliasedValue("systemuser", "fullname", "Grace Hopper");

                var a2 = new Entity("account", Guid.Parse("aaaaaaaa-0000-0000-0000-000000000002"));
                a2["name"] = "Northwind Traders";
                a2["revenue"] = new Money(500m);

                return new EntityCollection(new[] { a1, a2 })
                {
                    EntityName = "account",
                    MoreRecords = true,
                    PagingCookie = "<cookie page=\"1\"><accountid last=\"{aaaaaaaa-0000-0000-0000-000000000002}\" first=\"{aaaaaaaa-0000-0000-0000-000000000001}\" /></cookie>"
                };
            }

            var a3 = new Entity("account", Guid.Parse("aaaaaaaa-0000-0000-0000-000000000003"));
            a3["name"] = "Tailspin Toys";
            a3["revenue"] = new Money(75000m);

            return new EntityCollection(new[] { a3 })
            {
                EntityName = "account",
                MoreRecords = false
            };
        }
    }

    internal static class DynamicPluginCompiler
    {
        public static string CompileMarkerAssembly(string outputPath, string assemblyName, string version = "1.0.0.0")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath));
            var source = string.Format(@"
[assembly: System.Reflection.AssemblyVersion(""{0}"")]
[assembly: System.Reflection.AssemblyFileVersion(""{0}"")]
namespace {1}
{{
    public static class AssemblyMarker
    {{
        public const string Version = ""{0}"";
    }}
}}
", version, assemblyName);

            var parameters = new CompilerParameters
            {
                GenerateExecutable = false,
                OutputAssembly = outputPath,
                IncludeDebugInformation = false
            };

            using (var provider = new CSharpCodeProvider())
            {
                var results = provider.CompileAssemblyFromSource(parameters, source);
                if (results.Errors.HasErrors)
                {
                    var errors = string.Join(Environment.NewLine, results.Errors.Cast<CompilerError>().Select(e => e.ToString()));
                    throw new InvalidOperationException($"Marker assembly compilation failed:{Environment.NewLine}{errors}");
                }
            }

            return outputPath;
        }

        public static string CompileCliAndWinFormsPluginAssembly(string outputDirectory, string assemblyBaseName = null, string version = "1.2.3.4")
        {
            Directory.CreateDirectory(outputDirectory);
            var uniqueName = assemblyBaseName ?? $"TestDynamicPlugin_{Guid.NewGuid():N}";
            var outputDll = Path.Combine(outputDirectory, $"{uniqueName}.dll");

            var source = $@"
using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using McTools.Xrm.Connection;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using XrmToolBox.Extensibility;
using XrmToolBox.Extensibility.Args;
using XrmToolBox.Extensibility.Interfaces;

[assembly: System.Reflection.AssemblyTitle(""Test Dynamic Plugin"")]
[assembly: System.Reflection.AssemblyDescription(""Dynamically compiled XrmToolBox test plugin"")]
[assembly: System.Reflection.AssemblyCompany(""Contoso"")]
[assembly: System.Reflection.AssemblyVersion(""{version}"")]
[assembly: System.Reflection.AssemblyFileVersion(""{version}"")]

namespace {uniqueName}
{{
    [Export(typeof(IXrmToolBoxPlugin)),
     ExportMetadata(""Name"", ""Dynamic CLI Tool""),
     ExportMetadata(""Description"", ""Test CLI and GUI plugin""),
     ExportMetadata(""SmallImageBase64"", """"),
     ExportMetadata(""BigImageBase64"", """"),
     ExportMetadata(""BackgroundColor"", ""White""),
     ExportMetadata(""PrimaryFontColor"", ""Black""),
     ExportMetadata(""SecondaryFontColor"", ""Gray"")]
    public class DynamicCliPlugin : PluginBase, IXrmToolBoxCliPlugin
    {{
        public string CliCommandName
        {{
            get {{ return ""dyn-tool""; }}
        }}

        public IReadOnlyList<CliCommandDescriptor> GetCliCommands()
        {{
            return new[]
            {{
                new CliCommandDescriptor
                {{
                    Name = ""echo"",
                    Description = ""Echo options with optional Dataverse WhoAmI"",
                    RequiresConnection = true
                }},
                new CliCommandDescriptor
                {{
                    Name = ""ping"",
                    Description = ""Connection-free ping"",
                    RequiresConnection = false
                }}
            }};
        }}

        public Task<int> ExecuteCliAsync(CliExecutionContext context, CancellationToken cancellationToken)
        {{
            if (string.Equals(context.Command, ""ping"", StringComparison.OrdinalIgnoreCase))
            {{
                context.Output.WriteLine(""pong:"" + (context.RawPayload ?? string.Empty));
                return Task.FromResult(0);
            }}

            var who = (WhoAmIResponse)context.Service.Execute(new WhoAmIRequest());
            string msg;
            if (!context.Options.TryGetValue(""msg"", out msg))
            {{
                msg = ""none"";
            }}
            context.Output.WriteLine(string.Format(""echo:{{0}}:{{1}}:extra={{2}}:conn={{3}}"", msg, who.UserId, context.Arguments.Count, context.AdditionalConnections.Count));
            return Task.FromResult(0);
        }}

        public override IXrmToolBoxPluginControl GetControl()
        {{
            return new DynamicLegacyControl();
        }}
    }}

    [Export(typeof(IXrmToolBoxPlugin)),
     ExportMetadata(""Name"", ""Legacy WinForms Tool""),
     ExportMetadata(""Description"", ""Legacy UI-only plugin for headless invoker testing""),
     ExportMetadata(""SmallImageBase64"", """"),
     ExportMetadata(""BigImageBase64"", """"),
     ExportMetadata(""BackgroundColor"", ""White""),
     ExportMetadata(""PrimaryFontColor"", ""Black""),
     ExportMetadata(""SecondaryFontColor"", ""Gray"")]
    public class LegacyOnlyPlugin : PluginBase
    {{
        public override IXrmToolBoxPluginControl GetControl()
        {{
            return new DynamicLegacyControl();
        }}
    }}

    public class DynamicLegacyControl : PluginControlBase, IMessageBusHost, IStatusBarMessenger
    {{
        public string LastMessage {{ get; private set; }}

        public event EventHandler<MessageBusEventArgs> OnOutgoingMessage;

        public event EventHandler<StatusBarMessageEventArgs> SendMessageToStatusBar;

        public void SyncNow()
        {{
            WorkAsync(new WorkAsyncInfo
            {{
                Message = ""Executing action SyncNow"",
                Work = (worker, args) =>
                {{
                    var who = (WhoAmIResponse)Service.Execute(new WhoAmIRequest());
                    args.Result = who.UserId;
                }},
                PostWorkCallBack = args =>
                {{
                    var handler = SendMessageToStatusBar;
                    if (handler != null)
                    {{
                        handler(this, new StatusBarMessageEventArgs(""Completed:"" + args.Result));
                    }}
                    CloseTool();
                }}
            }});
        }}

        public void OnIncomingMessage(MessageBusEventArgs message)
        {{
            LastMessage = message != null ? message.TargetArgument : null;
            var handler = SendMessageToStatusBar;
            if (handler != null)
            {{
                handler(this, new StatusBarMessageEventArgs(""Bus:"" + LastMessage));
            }}
        }}
    }}
}}";

            var parameters = new CompilerParameters
            {
                GenerateExecutable = false,
                OutputAssembly = outputDll,
                IncludeDebugInformation = false
            };

            parameters.ReferencedAssemblies.Add("System.dll");
            parameters.ReferencedAssemblies.Add("System.Core.dll");
            parameters.ReferencedAssemblies.Add("System.Drawing.dll");
            parameters.ReferencedAssemblies.Add("System.Runtime.Serialization.dll");
            parameters.ReferencedAssemblies.Add("Microsoft.CSharp.dll");
            parameters.ReferencedAssemblies.Add("System.Windows.Forms.dll");
            parameters.ReferencedAssemblies.Add(typeof(ExportAttribute).Assembly.Location);
            parameters.ReferencedAssemblies.Add(typeof(PluginBase).Assembly.Location);
            parameters.ReferencedAssemblies.Add(typeof(IOrganizationService).Assembly.Location);
            parameters.ReferencedAssemblies.Add(typeof(WhoAmIRequest).Assembly.Location);
            parameters.ReferencedAssemblies.Add(typeof(ConnectionDetail).Assembly.Location);

            using (var provider = new CSharpCodeProvider())
            {
                var results = provider.CompileAssemblyFromSource(parameters, source);
                if (results.Errors.HasErrors)
                {
                    var errors = string.Join(Environment.NewLine, results.Errors.Cast<CompilerError>().Select(e => e.ToString()));
                    throw new InvalidOperationException($"Dynamic plugin compilation failed:{Environment.NewLine}{errors}");
                }
            }

            return outputDll;
        }

        public static string CompileInteractiveDualPluginAssembly(string outputDirectory, string assemblyBaseName = null)
        {
            Directory.CreateDirectory(outputDirectory);
            var uniqueName = assemblyBaseName ?? ("TestInteractivePlugin_" + Guid.NewGuid().ToString("N"));
            var outputDll = Path.Combine(outputDirectory, uniqueName + ".dll");

            var source = @"
using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Threading;
using System.Threading.Tasks;
using McTools.Xrm.Connection;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using XrmToolBox.Extensibility;
using XrmToolBox.Extensibility.Interfaces;

[assembly: System.Reflection.AssemblyTitle(""Interactive Dual Plugin"")]
[assembly: System.Reflection.AssemblyDescription(""Dual WinForms + Interactive CLI plugin"")]
[assembly: System.Reflection.AssemblyCompany(""Contoso"")]
[assembly: System.Reflection.AssemblyVersion(""1.0.0.0"")]
[assembly: System.Reflection.AssemblyFileVersion(""1.0.0.0"")]

namespace " + uniqueName + @"
{
    public class SharedWorkflowEngine
    {
        public string Preview(string repo, ICliInteraction ui, IOrganizationService svc)
        {
            var items = new List<CliChoice<string>>
            {
                new CliChoice<string> { Label = ""table:new_widget"", Description = ""Create"", Value = ""create_widget"", IsSelected = true },
                new CliChoice<string> { Label = ""column:new_old"", Description = ""Delete"", Value = ""delete_old"", IsSelected = false },
                new CliChoice<string> { Label = ""table:systemuser"", Description = ""Managed"", Value = ""managed"", Disabled = true, DisabledReason = ""Blocked"" }
            };

            ui.WriteDiff(""Plan diff"", ""col: v1"", ""col: v2"");
            var picked = ui.SelectMany(""Select items"", ""Toggle"", items);
            if (picked.IsCancelled) return ""cancelled"";

            var hasDelete = false;
            foreach (var v in picked.Values)
            {
                if (v == ""delete_old"") hasDelete = true;
            }

            if (hasDelete)
            {
                var ok = ui.ConfirmWithText(""Destructive"", ""Confirm delete"", ""MYORG"");
                if (!ok) return ""aborted-delete"";
            }

            var who = svc != null ? ((WhoAmIResponse)svc.Execute(new WhoAmIRequest())).UserId.ToString() : ""offline"";
            ui.WriteTable(new[] { ""Repo"", ""Count"", ""User"" }, new[] { new[] { repo, picked.Values.Count.ToString(), who } });
            return ""applied:"" + string.Join("","", picked.Values) + "":"" + who;
        }
    }

    public class DualWinFormsControl : PluginControlBase
    {
        public SharedWorkflowEngine Engine { get { return new SharedWorkflowEngine(); } }
    }

    [Export(typeof(IXrmToolBoxPlugin)),
     ExportMetadata(""Name"", ""Interactive Dual Tool""),
     ExportMetadata(""Description"", ""Plugin with WinForms UI and interactive CLI""),
     ExportMetadata(""SmallImageBase64"", """"),
     ExportMetadata(""BigImageBase64"", """"),
     ExportMetadata(""BackgroundColor"", ""White""),
     ExportMetadata(""PrimaryFontColor"", ""Black""),
     ExportMetadata(""SecondaryFontColor"", ""Gray"")]
    public class InteractiveDualPlugin : PluginBase, IXrmToolBoxInteractiveCliPlugin
    {
        public string CliCommandName { get { return ""dual-tool""; } }

        public IReadOnlyList<CliCommandDescriptor> GetCliCommands()
        {
            return new[]
            {
                new CliCommandDescriptor
                {
                    Name = ""apply"",
                    Description = ""Plan and apply changes"",
                    RequiresConnection = true
                }
            };
        }

        public Task<int> ExecuteCliAsync(CliExecutionContext context, CancellationToken cancellationToken)
        {
            string repo;
            if (!context.Options.TryGetValue(""repo"", out repo) || string.IsNullOrEmpty(repo))
            {
                repo = context.Interaction.PromptText(""Repo folder"", ""."", true);
            }
            var res = new SharedWorkflowEngine().Preview(repo, context.Interaction, context.Service);
            context.Output.WriteLine(""RESULT="" + res);
            return Task.FromResult(res.StartsWith(""applied:"") ? 0 : 1);
        }

        public async Task<int> RunInteractiveAsync(CliExecutionContext context, CancellationToken cancellationToken)
        {
            var ui = context.Interaction;
            var repo = ui.PromptText(""Repo folder"", ""C:\\repo"", true);
            if (!await context.EnsureConnectedAsync(""Connect for interactive apply"", cancellationToken))
            {
                return 4;
            }
            var res = new SharedWorkflowEngine().Preview(repo, ui, context.Service);
            context.Output.WriteLine(""INTERACTIVE="" + res);
            return 0;
        }

        public override IXrmToolBoxPluginControl GetControl()
        {
            return new DualWinFormsControl();
        }
    }
}";

            var parameters = new CompilerParameters
            {
                GenerateExecutable = false,
                OutputAssembly = outputDll,
                IncludeDebugInformation = false
            };

            parameters.ReferencedAssemblies.Add("System.dll");
            parameters.ReferencedAssemblies.Add("System.Core.dll");
            parameters.ReferencedAssemblies.Add("System.Drawing.dll");
            parameters.ReferencedAssemblies.Add("System.Runtime.Serialization.dll");
            parameters.ReferencedAssemblies.Add("Microsoft.CSharp.dll");
            parameters.ReferencedAssemblies.Add("System.Windows.Forms.dll");
            parameters.ReferencedAssemblies.Add(typeof(ExportAttribute).Assembly.Location);
            parameters.ReferencedAssemblies.Add(typeof(PluginBase).Assembly.Location);
            parameters.ReferencedAssemblies.Add(typeof(IOrganizationService).Assembly.Location);
            parameters.ReferencedAssemblies.Add(typeof(WhoAmIRequest).Assembly.Location);
            parameters.ReferencedAssemblies.Add(typeof(ConnectionDetail).Assembly.Location);

            using (var provider = new CSharpCodeProvider())
            {
                var results = provider.CompileAssemblyFromSource(parameters, source);
                if (results.Errors.HasErrors)
                {
                    var errors = string.Join(Environment.NewLine, results.Errors.Cast<CompilerError>().Select(e => e.ToString()));
                    throw new InvalidOperationException("Interactive plugin compilation failed:" + Environment.NewLine + errors);
                }
            }

            return outputDll;
        }

        public static string CompileMetadataCliPluginAssembly(string outputDirectory, string assemblyBaseName = null)
        {
            Directory.CreateDirectory(outputDirectory);
            var uniqueName = assemblyBaseName ?? ("TestMetadataCliPlugin_" + Guid.NewGuid().ToString("N"));
            var outputDll = Path.Combine(outputDirectory, uniqueName + ".dll");

            var source = @"
using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Threading;
using System.Threading.Tasks;
using XrmToolBox.Extensibility;
using XrmToolBox.Extensibility.Interfaces;

[assembly: System.Reflection.AssemblyTitle(""Metadata CLI Plugin"")]
[assembly: System.Reflection.AssemblyDescription(""Single-DLL stock+CLI plugin"")]
[assembly: System.Reflection.AssemblyCompany(""Contoso"")]
[assembly: System.Reflection.AssemblyVersion(""1.0.0.0"")]
[assembly: System.Reflection.AssemblyFileVersion(""1.0.0.0"")]

namespace DynamicMetadataPlugin
{
    public class MetadataWinFormsControl : PluginControlBase
    {
    }

    [Export(typeof(IXrmToolBoxPlugin)),
     ExportMetadata(""Name"", ""Metadata Dual Tool""),
     ExportMetadata(""Description"", ""Plugin using ExportMetadata + PartNotDiscoverable CLI workflow""),
     ExportMetadata(""SmallImageBase64"", """"),
     ExportMetadata(""BigImageBase64"", """"),
     ExportMetadata(""BackgroundColor"", ""White""),
     ExportMetadata(""PrimaryFontColor"", ""Black""),
     ExportMetadata(""SecondaryFontColor"", ""Gray""),
     ExportMetadata(""CliCommandName"", ""meta-tool""),
     ExportMetadata(""CliWorkflowType"", ""DynamicMetadataPlugin.MetaCliWorkflow"")]
    public class MetadataDualPlugin : PluginBase
    {
        public override IXrmToolBoxPluginControl GetControl()
        {
            return new MetadataWinFormsControl();
        }
    }

    [PartNotDiscoverable]
    internal static class MetaCliWorkflow
    {
        public static IReadOnlyList<CliCommandDescriptor> GetCommands()
        {
            return new[]
            {
                new CliCommandDescriptor
                {
                    Name = ""ping"",
                    Description = ""Offline ping subcommand"",
                    RequiresConnection = false
                }
            };
        }

        public static Task<int> ExecuteAsync(CliExecutionContext context, CancellationToken cancellationToken)
        {
            context.Output.WriteLine(""META_EXEC:"" + (context.Command ?? string.Empty));
            return Task.FromResult(0);
        }

        public static Task<int> RunInteractiveAsync(CliExecutionContext context, CancellationToken cancellationToken)
        {
            context.Output.WriteLine(""META_INTERACTIVE:"" + (context.Interaction != null));
            return Task.FromResult(0);
        }
    }
}";

            var parameters = new CompilerParameters
            {
                GenerateExecutable = false,
                OutputAssembly = outputDll,
                IncludeDebugInformation = false
            };

            parameters.ReferencedAssemblies.Add("System.dll");
            parameters.ReferencedAssemblies.Add("System.Core.dll");
            parameters.ReferencedAssemblies.Add("System.Drawing.dll");
            parameters.ReferencedAssemblies.Add("System.Windows.Forms.dll");
            parameters.ReferencedAssemblies.Add(typeof(ExportAttribute).Assembly.Location);
            parameters.ReferencedAssemblies.Add(typeof(PluginBase).Assembly.Location);

            using (var provider = new CSharpCodeProvider())
            {
                var results = provider.CompileAssemblyFromSource(parameters, source);
                if (results.Errors.HasErrors)
                {
                    var errors = string.Join(Environment.NewLine, results.Errors.Cast<CompilerError>().Select(e => e.ToString()));
                    throw new InvalidOperationException("Metadata CLI plugin compilation failed:" + Environment.NewLine + errors);
                }
            }

            return outputDll;
        }

        public static (string PluginDllPath, string MissingDependencyName) CompileBrokenDependencyPluginAssembly(string outputDirectory, string assemblyBaseName = null)
        {
            Directory.CreateDirectory(outputDirectory);
            var suffix = Guid.NewGuid().ToString("N");
            var missingDepName = $"MissingDep_{suffix}";
            var scratchDir = Path.Combine(Path.GetTempPath(), "XtbMissingDepScratch", suffix);
            Directory.CreateDirectory(scratchDir);
            var depDllPath = Path.Combine(scratchDir, $"{missingDepName}.dll");

            try
            {
                var depSource = $@"
using System.Windows.Forms;

[assembly: System.Reflection.AssemblyVersion(""1.0.0.0"")]
[assembly: System.Reflection.AssemblyFileVersion(""1.0.0.0"")]

namespace {missingDepName}
{{
    public abstract class MissingBaseControl : UserControl
    {{
    }}
}}";

                var depParams = new CompilerParameters
                {
                    GenerateExecutable = false,
                    OutputAssembly = depDllPath,
                    IncludeDebugInformation = false
                };
                depParams.ReferencedAssemblies.Add("System.dll");
                depParams.ReferencedAssemblies.Add("System.Windows.Forms.dll");

                using (var provider = new CSharpCodeProvider())
                {
                    var depResults = provider.CompileAssemblyFromSource(depParams, depSource);
                    if (depResults.Errors.HasErrors)
                    {
                        var errors = string.Join(Environment.NewLine, depResults.Errors.Cast<CompilerError>().Select(e => e.ToString()));
                        throw new InvalidOperationException($"Missing dependency compilation failed:{Environment.NewLine}{errors}");
                    }
                }

                var pluginName = assemblyBaseName ?? $"BrokenDepPlugin_{suffix}";
                var pluginDllPath = Path.Combine(outputDirectory, $"{pluginName}.dll");
                var pluginSource = $@"
using System.ComponentModel.Composition;
using XrmToolBox.Extensibility;
using XrmToolBox.Extensibility.Interfaces;
using {missingDepName};

[assembly: System.Reflection.AssemblyVersion(""1.0.0.0"")]
[assembly: System.Reflection.AssemblyFileVersion(""1.0.0.0"")]

namespace {pluginName}
{{
    public class BrokenControl : MissingBaseControl
    {{
    }}

    [Export(typeof(IXrmToolBoxPlugin)),
     ExportMetadata(""Name"", ""Broken Dependency Tool""),
     ExportMetadata(""Description"", ""Plugin with a missing runtime dependency""),
     ExportMetadata(""SmallImageBase64"", """"),
     ExportMetadata(""BigImageBase64"", """"),
     ExportMetadata(""BackgroundColor"", ""White""),
     ExportMetadata(""PrimaryFontColor"", ""Black""),
     ExportMetadata(""SecondaryFontColor"", ""Gray"")]
    public class BrokenDepPlugin : PluginBase
    {{
        public override IXrmToolBoxPluginControl GetControl() {{ return null; }}
    }}
}}";

                var pluginParams = new CompilerParameters
                {
                    GenerateExecutable = false,
                    OutputAssembly = pluginDllPath,
                    IncludeDebugInformation = false
                };
                pluginParams.ReferencedAssemblies.Add("System.dll");
                pluginParams.ReferencedAssemblies.Add("System.Windows.Forms.dll");
                pluginParams.ReferencedAssemblies.Add(typeof(ExportAttribute).Assembly.Location);
                pluginParams.ReferencedAssemblies.Add(typeof(PluginBase).Assembly.Location);
                pluginParams.ReferencedAssemblies.Add(depDllPath);

                using (var provider = new CSharpCodeProvider())
                {
                    var pluginResults = provider.CompileAssemblyFromSource(pluginParams, pluginSource);
                    if (pluginResults.Errors.HasErrors)
                    {
                        var errors = string.Join(Environment.NewLine, pluginResults.Errors.Cast<CompilerError>().Select(e => e.ToString()));
                        throw new InvalidOperationException($"Broken dependency plugin compilation failed:{Environment.NewLine}{errors}");
                    }
                }

                return (pluginDllPath, missingDepName);
            }
            finally
            {
                try
                {
                    if (Directory.Exists(scratchDir))
                    {
                        Directory.Delete(scratchDir, recursive: true);
                    }
                }
                catch
                {
                }
            }
        }

        public static string CompileThrowingConstructorPluginAssembly(string outputDirectory, string assemblyBaseName = null)
        {
            Directory.CreateDirectory(outputDirectory);
            var uniqueName = assemblyBaseName ?? $"ThrowingCtorPlugin_{Guid.NewGuid():N}";
            var outputDll = Path.Combine(outputDirectory, $"{uniqueName}.dll");

            var source = $@"
using System;
using System.ComponentModel.Composition;
using XrmToolBox.Extensibility;
using XrmToolBox.Extensibility.Interfaces;

[assembly: System.Reflection.AssemblyVersion(""1.0.0.0"")]
[assembly: System.Reflection.AssemblyFileVersion(""1.0.0.0"")]

namespace {uniqueName}
{{
    [Export(typeof(IXrmToolBoxPlugin)),
     ExportMetadata(""Name"", ""Throwing Ctor Tool""),
     ExportMetadata(""Description"", ""Plugin whose constructor throws during scan""),
     ExportMetadata(""SmallImageBase64"", """"),
     ExportMetadata(""BigImageBase64"", """"),
     ExportMetadata(""BackgroundColor"", ""White""),
     ExportMetadata(""PrimaryFontColor"", ""Black""),
     ExportMetadata(""SecondaryFontColor"", ""Gray"")]
    public class ThrowingCtorPlugin : PluginBase
    {{
        public ThrowingCtorPlugin()
        {{
            throw new InvalidOperationException(""Simulated plugin constructor failure"");
        }}

        public override IXrmToolBoxPluginControl GetControl() {{ return null; }}
    }}
}}";

            var parameters = new CompilerParameters
            {
                GenerateExecutable = false,
                OutputAssembly = outputDll,
                IncludeDebugInformation = false
            };
            parameters.ReferencedAssemblies.Add("System.dll");
            parameters.ReferencedAssemblies.Add(typeof(ExportAttribute).Assembly.Location);
            parameters.ReferencedAssemblies.Add(typeof(PluginBase).Assembly.Location);

            using (var provider = new CSharpCodeProvider())
            {
                var results = provider.CompileAssemblyFromSource(parameters, source);
                if (results.Errors.HasErrors)
                {
                    var errors = string.Join(Environment.NewLine, results.Errors.Cast<CompilerError>().Select(e => e.ToString()));
                    throw new InvalidOperationException($"Throwing constructor plugin compilation failed:{Environment.NewLine}{errors}");
                }
            }

            return outputDll;
        }

        public static string CompilePluginReferencingXrmToolBoxExe(string outputDirectory, string xrmToolBoxExePath, string assemblyBaseName = null)
        {
            Directory.CreateDirectory(outputDirectory);
            var uniqueName = assemblyBaseName ?? $"XtbRefPlugin_{Guid.NewGuid():N}";
            var outputDll = Path.Combine(outputDirectory, $"{uniqueName}.dll");

            var source = $@"
using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Threading;
using System.Threading.Tasks;
using XrmToolBox.Extensibility;
using XrmToolBox.Extensibility.Interfaces;

[assembly: System.Reflection.AssemblyTitle(""Xtb Exe Ref Plugin"")]
[assembly: System.Reflection.AssemblyDescription(""Plugin referencing XrmToolBox.exe"")]
[assembly: System.Reflection.AssemblyCompany(""Contoso"")]
[assembly: System.Reflection.AssemblyVersion(""1.0.0.0"")]
[assembly: System.Reflection.AssemblyFileVersion(""1.0.0.0"")]

namespace {uniqueName}
{{
    [Export(typeof(IXrmToolBoxPlugin)),
     ExportMetadata(""Name"", ""XrmToolBox Exe Ref Tool""),
     ExportMetadata(""Description"", ""CLI plugin referencing XrmToolBox.exe""),
     ExportMetadata(""SmallImageBase64"", """"),
     ExportMetadata(""BigImageBase64"", """"),
     ExportMetadata(""BackgroundColor"", ""White""),
     ExportMetadata(""PrimaryFontColor"", ""Black""),
     ExportMetadata(""SecondaryFontColor"", ""Gray"")]
    public class XtbExeRefPlugin : PluginBase, IXrmToolBoxCliPlugin
    {{
        public XrmToolBox.DisplayIcons IconSize = XrmToolBox.DisplayIcons.Large;

        public string CliCommandName {{ get {{ return ""xtb-ref-tool""; }} }}

        public IReadOnlyList<CliCommandDescriptor> GetCliCommands()
        {{
            return new[]
            {{
                new CliCommandDescriptor
                {{
                    Name = ""ping"",
                    Description = ""Connection-free ping using XrmToolBox.exe type"",
                    RequiresConnection = false
                }}
            }};
        }}

        public Task<int> ExecuteCliAsync(CliExecutionContext context, CancellationToken cancellationToken)
        {{
            context.Output.WriteLine(""xtb-ref-ok:"" + IconSize);
            return Task.FromResult(0);
        }}

        public override IXrmToolBoxPluginControl GetControl() {{ return null; }}
    }}
}}";

            var parameters = new CompilerParameters
            {
                GenerateExecutable = false,
                OutputAssembly = outputDll,
                IncludeDebugInformation = false
            };
            parameters.ReferencedAssemblies.Add("System.dll");
            parameters.ReferencedAssemblies.Add("System.Core.dll");
            parameters.ReferencedAssemblies.Add("System.Drawing.dll");
            parameters.ReferencedAssemblies.Add("System.Windows.Forms.dll");
            parameters.ReferencedAssemblies.Add(typeof(ExportAttribute).Assembly.Location);
            parameters.ReferencedAssemblies.Add(typeof(PluginBase).Assembly.Location);
            parameters.ReferencedAssemblies.Add(xrmToolBoxExePath);

            using (var provider = new CSharpCodeProvider())
            {
                var results = provider.CompileAssemblyFromSource(parameters, source);
                if (results.Errors.HasErrors)
                {
                    var errors = string.Join(Environment.NewLine, results.Errors.Cast<CompilerError>().Select(e => e.ToString()));
                    throw new InvalidOperationException($"XrmToolBox-referencing plugin compilation failed:{Environment.NewLine}{errors}");
                }
            }

            return outputDll;
        }
    }

    internal static class NupkgTestBuilder
    {
        public static string CreatePluginNupkg(string outputPath, params (string FileName, byte[] Content)[] files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath));
            using (var package = Package.Open(outputPath, FileMode.Create))
            {
                foreach (var (fileName, content) in files)
                {
                    var partUri = PackUriHelper.CreatePartUri(new Uri($"lib/net48/Plugins/{fileName}", UriKind.Relative));
                    var part = package.CreatePart(partUri, "application/octet-stream", CompressionOption.Normal);
                    using (var stream = part.GetStream())
                    {
                        stream.Write(content, 0, content.Length);
                    }
                }
            }
            return outputPath;
        }
    }
}
