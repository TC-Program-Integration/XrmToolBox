using Newtonsoft.Json.Linq;
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using XrmToolBox.Cli.Infrastructure;
using XrmToolBox.Extensibility.Interfaces;
using Xunit;

namespace XrmToolBox.Cli.Tests
{
    [Collection("XtbWorkspace")]
    public class InteractiveCliTests
    {
        [Fact]
        public void ConsoleCliInteraction_PromptsSelectionsDiffAndSafetyGuards_Work()
        {
            // 1. Interactive checklist toggles, range toggle, disabled guard, PromptText default, ConfirmList, ConfirmWithText
            var stdin = string.Join("\n", new[]
            {
                "",          // PromptText -> accepts default "C:\\default"
                "3",         // SelectOne -> tries disabled item 3 first (rejected)
                "2",         // SelectOne -> selects item 2
                "2,3",       // SelectMany -> toggles item 2 (1 stays selected, 3 is blocked)
                "",          // SelectMany -> Enter confirms [1, 2]
                "MYENV",     // ConfirmWithText -> exact match
                "y"          // ConfirmList -> confirms
            });

            var console = new BufferedCliConsole(stdinText: stdin, isInputRedirected: false);
            var ui = new ConsoleCliInteraction(console, OutputFormat.Table, nonInteractive: false, autoConfirm: false, quiet: false);

            Assert.Equal("C:\\default", ui.PromptText("Repo", defaultValue: "C:\\default", required: true));

            var pickOne = ui.SelectOne("Choose", "Pick", new[]
            {
                new CliChoice<string> { Label = "First", Value = "a" },
                new CliChoice<string> { Label = "Second", Value = "b" },
                new CliChoice<string> { Label = "Blocked", Value = "c", Disabled = true, DisabledReason = "Prod" }
            });
            Assert.False(pickOne.IsCancelled);
            Assert.Equal("b", pickOne.Value);
            Assert.Contains("disabled", console.StdErr);

            var pickMany = ui.SelectMany("Changes", "Toggle", new[]
            {
                new CliChoice<string> { Label = "One", Value = "1", IsSelected = true },
                new CliChoice<string> { Label = "Two", Value = "2", IsSelected = false },
                new CliChoice<string> { Label = "Locked", Value = "3", Disabled = true, DisabledReason = "Blocked" }
            });
            Assert.False(pickMany.IsCancelled);
            Assert.Equal(new[] { "1", "2" }, pickMany.Values);

            Assert.True(ui.ConfirmWithText("Delete", "Confirm delete", "MYENV"));
            Assert.True(ui.ConfirmList("Review", "Items", new[] { "A", "B" }, warning: "Heads up"));

            ui.WriteDiff("Schema diff", "line1\nold", "line1\nnew");
            Assert.Contains("- old", console.StdOut);
            Assert.Contains("+ new", console.StdOut);

            // 2. AutoConfirm (--yes) must NOT bypass ConfirmWithText without explicit --confirm-text
            var ciConsole = new BufferedCliConsole(isInputRedirected: true);
            var ciUi = new ConsoleCliInteraction(ciConsole, OutputFormat.Json, nonInteractive: true, autoConfirm: true, quiet: false);
            Assert.True(ciUi.Confirm("Deploy", "Go ahead?"));
            Assert.False(ciUi.ConfirmWithText("Delete", "Confirm delete", "MYENV"));

            var ciUiExplicit = new ConsoleCliInteraction(ciConsole, OutputFormat.Json, nonInteractive: true, autoConfirm: true, quiet: false, explicitConfirmText: "myenv");
            Assert.True(ciUiExplicit.ConfirmWithText("Delete", "Confirm delete", "MYENV"));
        }

        [Fact]
        public async Task InteractiveDualPlugin_SupportsLazyConnectionChecklistTypeConfirmAndWinFormsControl()
        {
            using (var ws = new TempXtbWorkspace())
            {
                var dllPath = DynamicPluginCompiler.CompileInteractiveDualPluginAssembly(ws.PluginsPath);
                Assert.True(File.Exists(dllPath));

                var app = new CliApplication();
                var fakeOrg = new FakeOrganizationService();

                // 1. Discover interactive capability via plugin info --json
                var rescanConsole = new BufferedCliConsole();
                using (var svc = ws.CreateServices(rescanConsole))
                {
                    Assert.Equal(ExitCodes.Success, await app.RunAsync(new[] { "plugin", "rescan", "--json" }, svc, runStartupHousekeeping: false));
                }

                var infoConsole = new BufferedCliConsole();
                using (var svc = ws.CreateServices(infoConsole))
                {
                    Assert.Equal(ExitCodes.Success, await app.RunAsync(new[] { "plugin", "info", "dual-tool", "--json" }, svc, runStartupHousekeeping: false));
                    var json = JObject.Parse(infoConsole.StdOut);
                    Assert.True(json["SupportsCli"]?.Value<bool>() ?? false);
                    Assert.True(json["SupportsInteractiveCli"]?.Value<bool>() ?? false);
                }

                // Verify WinForms control instantiation STILL works cleanly on STA thread!
                var lazy = ws.CreateServices(new BufferedCliConsole()).PluginCatalog.FindPlugin("Interactive Dual Tool");
                Assert.NotNull(lazy);
                Exception uiErr = null;
                var sta = new System.Threading.Thread(() =>
                {
                    try
                    {
                        var ctrl = lazy.Value.GetControl();
                        Assert.NotNull(ctrl);
                    }
                    catch (Exception ex) { uiErr = ex; }
                });
                sta.SetApartmentState(System.Threading.ApartmentState.STA);
                sta.Start();
                sta.Join();
                Assert.Null(uiErr);

                // 2. Run -i WITHOUT passing -c up front -> plugin uses EnsureConnectedAsync (auto-picks or prompts), toggles delete item #2, types MYORG!
                using (var seedSvc = ws.CreateServices(new BufferedCliConsole()))
                {
                    seedSvc.ConnectionService.AddConnection(new Core.Connections.ConnectionCreateRequest
                    {
                        Name = "TestEnv",
                        Url = "https://test.crm.dynamics.com",
                        AuthType = Microsoft.Xrm.Tooling.Connector.AuthenticationType.ClientSecret,
                        ClientId = Guid.NewGuid(),
                        ClientSecret = "secret"
                    });
                }

                var stdin = string.Join("\n", new[]
                {
                    "D:\\MySchemaRepo", // PromptText for Repo folder
                    "1",                // EnsureConnectedAsync -> chooses saved connection [1] TestEnv
                    "2",                // SelectMany -> enable item #2 (delete_old) alongside pre-selected #1
                    "",                 // Enter -> confirm checklist
                    "MYORG"             // ConfirmWithText -> confirm destructive delete
                });
                var runConsole = new BufferedCliConsole(stdinText: stdin, isInputRedirected: false);
                using (var svc = ws.CreateServices(
                    runConsole,
                    connector: (req, step, ct) => Task.FromResult(fakeOrg.CreateConnectionResult(req.ConnectionNameOrId))))
                {
                    var code = await app.RunAsync(new[] { "run", "dual-tool", "-i" }, svc, runStartupHousekeeping: false);
                    Assert.Equal(ExitCodes.Success, code);
                    Assert.Contains($"INTERACTIVE=applied:create_widget,delete_old:{fakeOrg.UserId}", runConsole.StdOut);
                    Assert.Contains("--- environment", runConsole.StdOut);
                    Assert.Contains("D:\\MySchemaRepo", runConsole.StdOut);
                }

                // 3. Combining -i with --non-interactive fails cleanly with InvalidArguments
                var badConsole = new BufferedCliConsole(isInputRedirected: true);
                using (var svc = ws.CreateServices(badConsole))
                {
                    var code = await app.RunAsync(new[] { "run", "dual-tool", "-i", "--non-interactive" }, svc, runStartupHousekeeping: false);
                    Assert.Equal(ExitCodes.InvalidArguments, code);
                }

                // 4. --json after '--' sets JsonOutput and OutputFormat.Json
                var jsonConsole = new BufferedCliConsole(isInputRedirected: true);
                using (var svc = ws.CreateServices(
                    jsonConsole,
                    connector: (req, step, ct) => Task.FromResult(fakeOrg.CreateConnectionResult("TestEnv"))))
                {
                    var code = await app.RunAsync(new[] { "run", "dual-tool", "-c", "TestEnv", "--yes", "--non-interactive", "--", "apply", "--repo", "R:\\", "--json" }, svc, runStartupHousekeeping: false);
                    Assert.Equal(ExitCodes.Success, code);
                    Assert.Contains("\"HasChanges\": true", jsonConsole.StdOut);
                }
            }
        }

        [Fact]
        public async Task StandardCliPlugin_GetsBuiltInInteractiveCommandMenu_WithOptionPrompting()
        {
            using (var ws = new TempXtbWorkspace())
            {
                DynamicPluginCompiler.CompileCliAndWinFormsPluginAssembly(ws.PluginsPath);
                var app = new CliApplication();
                var fakeOrg = new FakeOrganizationService();

                var rescan = new BufferedCliConsole();
                using (var svc = ws.CreateServices(rescan))
                {
                    Assert.Equal(ExitCodes.Success, await app.RunAsync(new[] { "plugin", "rescan" }, svc, runStartupHousekeeping: false));
                }

                // Select option [2] (ping), then [1] (echo), then 'q' to exit menu
                var stdin = string.Join("\n", new[]
                {
                    "2",
                    "1",
                    "q"
                });
                var console = new BufferedCliConsole(stdinText: stdin, isInputRedirected: false);
                using (var svc = ws.CreateServices(
                    console,
                    connector: (req, step, ct) => Task.FromResult(fakeOrg.CreateConnectionResult("Direct"))))
                {
                    var code = await app.RunAsync(new[] { "run", "dyn-tool", "-i", "--url", "https://fake.crm.dynamics.com" }, svc, runStartupHousekeeping: false);
                    Assert.Equal(ExitCodes.Success, code);
                    Assert.Contains("pong:", console.StdOut);
                    Assert.Contains($"echo:none:{fakeOrg.UserId}", console.StdOut);
                }
            }
        }

        [Fact]
        public void ConsoleCliInteraction_EofConfirm_BlankConfirmWithText_RangeOverflow_DisabledDefault_AndContextHelpers()
        {
            // 1. EOF on Confirm & ConfirmList returns false even when defaultValue=true
            var eofConsole = new BufferedCliConsole(stdinText: "", isInputRedirected: false);
            var eofUi = new ConsoleCliInteraction(eofConsole, OutputFormat.Table, nonInteractive: false, autoConfirm: false, quiet: false);
            Assert.False(eofUi.Confirm("Delete", "Proceed?", defaultValue: true));
            Assert.False(eofUi.ConfirmList("Review", "Items", new[] { "ItemA" }));

            // 2. ConfirmWithText with blank expectedText fails closed even under --yes
            var yesUi = new ConsoleCliInteraction(new BufferedCliConsole(isInputRedirected: true), OutputFormat.Json, nonInteractive: true, autoConfirm: true, quiet: false);
            Assert.False(yesUi.ConfirmWithText("Delete", "Confirm delete", "   "));

            // 3. SelectOne hides Enter=1 hint when choice[0] is disabled and does not auto-pick disabled item on empty input
            var disConsole = new BufferedCliConsole(stdinText: "\n2\n", isInputRedirected: false);
            var disUi = new ConsoleCliInteraction(disConsole, OutputFormat.Table, nonInteractive: false, autoConfirm: false, quiet: false);
            var pickedOne = disUi.SelectOne("Pick", "Choose item", new[]
            {
                new CliChoice<string> { Label = "DisabledFirst", Value = "d", Disabled = true, DisabledReason = "Locked" },
                new CliChoice<string> { Label = "EnabledSecond", Value = "e" }
            }, defaultIndex: 0);
            Assert.False(pickedOne.IsCancelled);
            Assert.Equal("e", pickedOne.Value);
            Assert.DoesNotContain("Enter=1", disConsole.StdErr);

            // 4. SelectMany clamps huge range (1-2147483647) cleanly instead of overflowing into infinite loop, and shows key hint
            var rangeConsole = new BufferedCliConsole(stdinText: "1-2147483647\n\n", isInputRedirected: false);
            var rangeUi = new ConsoleCliInteraction(rangeConsole, OutputFormat.Table, nonInteractive: false, autoConfirm: false, quiet: false);
            var pickedMany = rangeUi.SelectMany("Changes", "Select", new[]
            {
                new CliChoice<string> { Label = "A", Value = "a" },
                new CliChoice<string> { Label = "B", Value = "b" }
            });
            Assert.False(pickedMany.IsCancelled);
            Assert.Equal(new[] { "a", "b" }, pickedMany.Values);
            Assert.Contains("a=all", rangeConsole.StdErr);

            // 5. CliExecutionContext helpers
            var ctx = new CliExecutionContext
            {
                OutputFormat = CliOutputFormat.Json,
                ConnectionDetail = new McTools.Xrm.Connection.ConnectionDetail { ConnectionName = "   ", OrganizationFriendlyName = "DevOrg" },
                Options = new System.Collections.Generic.Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["f"] = @"C:\data\test.csv",
                    ["flagFalse"] = "false",
                    ["flagTrue"] = "yes",
                    ["badFlag"] = "maybe"
                }
            };
            Assert.True(ctx.IsJsonOutput);
            Assert.Equal(@"C:\data\test.csv", ctx.GetOption("file", "f"));
            Assert.False(ctx.GetFlag("flagFalse"));
            Assert.True(ctx.GetFlag("flagTrue"));
            Assert.Throws<ArgumentException>(() => ctx.GetFlag("badFlag"));
            Assert.Equal("DevOrg", ctx.GetSafeEnvironmentName());
        }

        [Fact]
        public async Task PluginCommandHandler_SecurityRestrictedInfo_AdditionalConnectionJsonError_ConnectionPickerEof_AndGuiArgEscaping()
        {
            using (var ws = new TempXtbWorkspace())
            {
                DynamicPluginCompiler.CompileInteractiveDualPluginAssembly(ws.PluginsPath);
                var app = new CliApplication();

                var rescan = new BufferedCliConsole();
                using (var svc = ws.CreateServices(rescan))
                {
                    Assert.Equal(ExitCodes.Success, await app.RunAsync(new[] { "plugin", "rescan" }, svc, runStartupHousekeeping: false));
                }

                // 1. plugin info respects IT security policy before instantiating blocked plugins
                var secErrConsole = new BufferedCliConsole();
                using (var svc = ws.CreateServices(secErrConsole, securityChecker: new DenyAllSecurityChecker()))
                {
                    var code = await app.RunAsync(new[] { "plugin", "info", "dual-tool", "--json" }, svc, runStartupHousekeeping: false);
                    Assert.Equal(ExitCodes.SecurityRestricted, code);
                }

                // 2. --additional-connection failure returns ExitCodes.ConnectionFailed (4) cleanly with JSON error payload when --json is set
                var addFailConsole = new BufferedCliConsole();
                using (var svc = ws.CreateServices(addFailConsole, connector: (req, step, ct) =>
                {
                    if (req.ConnectionNameOrId == "MissingSecond") throw new System.Collections.Generic.KeyNotFoundException("Not found");
                    return Task.FromResult(new FakeOrganizationService().CreateConnectionResult("Primary"));
                }))
                {
                    var code = await app.RunAsync(
                        new[] { "run", "dual-tool", "apply", "--url", "https://org.crm.dynamics.com", "--additional-connection", "MissingSecond", "--repo", "R:\\", "--yes", "--json" },
                        svc,
                        runStartupHousekeeping: false);
                    Assert.Equal(ExitCodes.ConnectionFailed, code);
                }

                // 3. EOF in interactive connection picker returns ExitCodes.Cancelled (130)
                var pickConsole = new BufferedCliConsole(stdinText: "", isInputRedirected: false);
                using (var svc = ws.CreateServices(pickConsole))
                {
                    svc.ConnectionService.AddConnection(new XrmToolBox.Core.Connections.ConnectionCreateRequest
                    {
                        Name = "SavedOrg",
                        Url = "https://saved.crm.dynamics.com"
                    });
                    var code = await app.RunAsync(new[] { "dataverse", "whoami", "--json" }, svc, runStartupHousekeeping: false);
                    Assert.Equal(ExitCodes.Cancelled, code);
                    var json = JObject.Parse(pickConsole.StdOut);
                    Assert.Equal(ExitCodes.Cancelled, json["ExitCode"]?.Value<int>());
                }

                // 4. BuildOpenGuiArguments escapes embedded quotes and strips newlines
                var guiArgs = XrmToolBox.Cli.Commands.PluginCommandHandler.BuildOpenGuiArguments("Bad\"Tool\nName", "Conn\"1", @"C:\Dir ""1""\Root");
                Assert.DoesNotContain("\n", guiArgs);
                Assert.Contains(@"/plugin:""Bad\""Tool Name""", guiArgs);
                Assert.Contains(@"/connection:""Conn\""1""", guiArgs);
                Assert.Contains(@"/overridepath:""C:\Dir \""1\""\Root""", guiArgs);
            }
        }

        [Fact]
        public async Task MetadataDeclaredCliPlugin_IsDiscoveredExecutedAndRescannedWhenStockManifestLacksCliFields()
        {
            using (var ws = new TempXtbWorkspace())
            {
                var dllPath = DynamicPluginCompiler.CompileMetadataCliPluginAssembly(ws.PluginsPath);
                Assert.True(File.Exists(dllPath));

                var app = new CliApplication();

                // 1. plugin rescan discovers meta-tool via ExportMetadata + [PartNotDiscoverable] workflow
                var rescanConsole = new BufferedCliConsole();
                using (var svc = ws.CreateServices(rescanConsole))
                {
                    Assert.Equal(ExitCodes.Success, await app.RunAsync(new[] { "plugin", "rescan", "--json" }, svc, runStartupHousekeeping: false));
                    var rescanJson = JObject.Parse(rescanConsole.StdOut);
                    Assert.Equal(1, rescanJson["CliPluginCount"]?.Value<int>());
                }

                // 2. plugin list --cli-only & plugin info report SupportsCli, SupportsInteractiveCli, and CliCommands
                var listConsole = new BufferedCliConsole();
                using (var svc = ws.CreateServices(listConsole))
                {
                    Assert.Equal(ExitCodes.Success, await app.RunAsync(new[] { "plugin", "list", "--cli-only", "--json" }, svc, runStartupHousekeeping: false));
                    var listArr = JArray.Parse(listConsole.StdOut);
                    Assert.Single(listArr);
                    Assert.Equal("meta-tool", listArr[0]["CliCommandName"]?.ToString());
                }

                var infoConsole = new BufferedCliConsole();
                using (var svc = ws.CreateServices(infoConsole))
                {
                    Assert.Equal(ExitCodes.Success, await app.RunAsync(new[] { "plugin", "info", "meta-tool", "--json" }, svc, runStartupHousekeeping: false));
                    var infoJson = JObject.Parse(infoConsole.StdOut);
                    Assert.True(infoJson["SupportsCli"]?.Value<bool>() ?? false);
                    Assert.True(infoJson["SupportsInteractiveCli"]?.Value<bool>() ?? false);
                    Assert.Equal("meta-tool", infoJson["CliCommandName"]?.ToString());
                    var cmds = infoJson["CliCommands"] as JArray;
                    Assert.NotNull(cmds);
                    Assert.NotEmpty(cmds);
                }

                // 3. Plugin class does NOT implement IXrmToolBoxCliPlugin directly, yet CliPluginResolver resolves it as interactive
                using (var svc = ws.CreateServices(new BufferedCliConsole()))
                {
                    var lazy = svc.PluginCatalog.FindPlugin("Metadata Dual Tool");
                    Assert.NotNull(lazy);
                    var instance = lazy.Value;
                    Assert.False(typeof(IXrmToolBoxCliPlugin).IsAssignableFrom(instance.GetType()));
                    Assert.True(CliPluginResolver.TryResolve(instance, out var resolved));
                    Assert.IsAssignableFrom<IXrmToolBoxInteractiveCliPlugin>(resolved);
                }

                // 4. Both headless and interactive execution dispatch through MetaCliWorkflow
                var execConsole = new BufferedCliConsole();
                using (var svc = ws.CreateServices(execConsole))
                {
                    var code = await app.RunAsync(new[] { "run", "meta-tool", "--", "ping" }, svc, runStartupHousekeeping: false);
                    Assert.Equal(ExitCodes.Success, code);
                    Assert.Contains("META_EXEC:ping", execConsole.StdOut);
                }

                var interactiveConsole = new BufferedCliConsole(isInputRedirected: false);
                using (var svc = ws.CreateServices(interactiveConsole))
                {
                    var code = await app.RunAsync(new[] { "run", "meta-tool", "-i" }, svc, runStartupHousekeeping: false);
                    Assert.Equal(ExitCodes.Success, code);
                    Assert.Contains("META_INTERACTIVE:True", interactiveConsole.StdOut);
                }

                // 5. Overwrite manifest.json with a stock-style manifest (omits CliMetadataVersion, SupportsCli=false, CliCommandName=null)
                var manifestPath = Path.Combine(ws.PluginsPath, "manifest.json");
                var manifestObj = JObject.Parse(File.ReadAllText(manifestPath));
                manifestObj.Remove("CliMetadataVersion");
                foreach (var pm in manifestObj["PluginMetadata"].Cast<JObject>())
                {
                    pm["SupportsCli"] = false;
                    pm["SupportsInteractiveCli"] = false;
                    pm["CliCommandName"] = null;
                }
                File.WriteAllText(manifestPath, manifestObj.ToString());

                var autoRescanConsole = new BufferedCliConsole();
                using (var svc = ws.CreateServices(autoRescanConsole))
                {
                    Assert.Equal(ExitCodes.Success, await app.RunAsync(new[] { "plugin", "list", "--cli-only", "--json" }, svc, runStartupHousekeeping: false));
                    var listArr = JArray.Parse(autoRescanConsole.StdOut);
                    Assert.Single(listArr);
                    Assert.Equal("meta-tool", listArr[0]["CliCommandName"]?.ToString());
                }

                var updatedManifest = JObject.Parse(File.ReadAllText(manifestPath));
                Assert.Equal(XrmToolBox.Extensibility.Manifest.Manifest.CurrentCliMetadataVersion, updatedManifest["CliMetadataVersion"]?.Value<int>());
            }
        }

        private sealed class DenyAllSecurityChecker : XrmToolBox.Extensibility.ItSecurityChecker
        {
            public override void LoadAllowedPlugins() { }
            public override bool IsPluginAllowed(string plugin) => false;
        }
    }
}
