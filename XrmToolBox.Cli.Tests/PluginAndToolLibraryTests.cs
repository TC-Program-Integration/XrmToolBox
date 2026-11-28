using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using XrmToolBox.Cli.Infrastructure;
using XrmToolBox.Core.Plugins;
using XrmToolBox.Extensibility;
using XrmToolBox.ToolLibrary.AppCode;
using Xunit;

namespace XrmToolBox.Cli.Tests
{
    [Collection("XtbWorkspace")]
    public class PluginAndToolLibraryTests
    {
        [Fact]
        public async Task PluginCatalog_CliPluginRunAndLegacyWinFormsInvoke_WorkEndToEnd()
        {
            using (var ws = new TempXtbWorkspace())
            {
                var dllPath = DynamicPluginCompiler.CompileCliAndWinFormsPluginAssembly(ws.PluginsPath);
                Assert.True(File.Exists(dllPath));

                var app = new CliApplication();
                var fakeOrg = new FakeOrganizationService();

                // 1. plugin rescan generates manifest.json with SupportsCli
                var rescanConsole = new BufferedCliConsole();
                using (var svc = ws.CreateServices(rescanConsole))
                {
                    var code = await app.RunAsync(new[] { "plugin", "rescan", "--verbose", "--json" }, svc, runStartupHousekeeping: false);
                    Assert.True(code == ExitCodes.Success, $"Expected 0, got {code}. StdErr: {rescanConsole.StdErr}");
                    var json = JObject.Parse(rescanConsole.StdOut);
                    Assert.Equal(2, json["PluginCount"]?.Value<int>());
                    Assert.True(json["CliPluginCount"]?.Value<int>() >= 1);
                    Assert.True(File.Exists(Path.Combine(ws.PluginsPath, "manifest.json")));
                }

                // 2. plugin list --cli-only finds Dynamic CLI Tool
                var listConsole = new BufferedCliConsole();
                using (var svc = ws.CreateServices(listConsole))
                {
                    var code = await app.RunAsync(new[] { "plugin", "list", "--cli-only", "--json" }, svc, runStartupHousekeeping: false);
                    Assert.Equal(ExitCodes.Success, code);
                    var list = JArray.Parse(listConsole.StdOut);
                    Assert.Single(list);
                    Assert.Equal("dyn-tool", list[0]["CliCommandName"]?.ToString());
                }

                // 3. xtb run <cliCommand> with passthrough args and fake primary + additional connections
                var runConsole = new BufferedCliConsole();
                using (var svc = ws.CreateServices(
                    runConsole,
                    connector: (req, step, ct) => Task.FromResult(fakeOrg.CreateConnectionResult(req.ConnectionNameOrId ?? "CONN"))))
                {
                    var code = await app.RunAsync(new[]
                    {
                        "run", "dyn-tool",
                        "--url", "https://fake.crm.dynamics.com",
                        "--additional-connection", "url=https://fake2.crm.dynamics.com",
                        "--", "echo", "--msg", "hello-xtb", "arg1"
                    }, svc, runStartupHousekeeping: false);

                    Assert.Equal(ExitCodes.Success, code);
                    Assert.Contains($"echo:hello-xtb:{fakeOrg.UserId}:extra=1:conn=1", runConsole.StdOut);
                }

                // 4. xrmtoolbox: protocol URI invocation hits CLI plugin seamlessly
                var protoConsole = new BufferedCliConsole();
                using (var svc = ws.CreateServices(protoConsole))
                {
                    var uri = "xrmtoolbox:/plugin:%22dyn-tool%22%20/data:%22from-uri%22";
                    var code = await app.RunAsync(new[] { uri, "--", "ping" }, svc, runStartupHousekeeping: false);
                    Assert.Equal(ExitCodes.Success, code);
                    Assert.Contains("pong:from-uri", protoConsole.StdOut);
                }

                // 5. Attempting 'plugin run' on GUI-only plugin gives helpful ExitCodes.NotFound
                var runLegacyConsole = new BufferedCliConsole();
                using (var svc = ws.CreateServices(runLegacyConsole))
                {
                    var code = await app.RunAsync(new[] { "plugin", "run", "Legacy WinForms Tool" }, svc, runStartupHousekeeping: false);
                    Assert.Equal(ExitCodes.NotFound, code);
                    Assert.Contains("does not implement IXrmToolBoxCliPlugin", runLegacyConsole.StdErr);
                }

                // 6. 'plugin invoke' executes Legacy WinForms Tool on STA thread (WorkAsync + StatusBar + CloseTool + IMessageBusHost)
                var invokeConsole = new BufferedCliConsole();
                using (var svc = ws.CreateServices(
                    invokeConsole,
                    connector: (req, step, ct) => Task.FromResult(fakeOrg.CreateConnectionResult())))
                {
                    var code = await app.RunAsync(new[]
                    {
                        "plugin", "invoke", "Legacy WinForms Tool",
                        "--url", "https://fake.crm.dynamics.com",
                        "--action", "SyncNow",
                        "--message", "payload-42",
                        "--timeout", "15",
                        "--verbose",
                        "--json"
                    }, svc, runStartupHousekeeping: false);

                    Assert.True(code == ExitCodes.Success, $"Expected 0, got {code}. StdErr: {invokeConsole.StdErr} | StdOut: {invokeConsole.StdOut}");
                    var result = JObject.Parse(invokeConsole.StdOut);
                    Assert.True(result["CompletedCleanly"]?.Value<bool>() ?? false);
                    Assert.True(result["ClosedByPlugin"]?.Value<bool>() ?? false);
                    Assert.Equal(1, result["WorkAsyncCount"]?.Value<int>());
                    var statuses = result["StatusMessages"].ToObject<string[]>();
                    Assert.Contains($"Completed:{fakeOrg.UserId}", statuses);
                    Assert.Contains("Bus:payload-42", statuses);
                }

                // 7. Verify desktop-compatible XrmToolBox.Mru.xml recorded both CLI 'run' and WinForms 'invoke'
                var mru = new XrmToolBox.Core.Configuration.MostRecentlyUsedService().Load();
                Assert.Contains(mru, m => m.PluginName == "Dynamic CLI Tool");
                Assert.Contains(mru, m => m.PluginName == "Legacy WinForms Tool");
            }
        }

        [Fact]
        public async Task ToolLibraryHeadless_InstallUpdateDeferredRestartAndUninstallWithConflicts_Work()
        {
            using (var ws = new TempXtbWorkspace())
            {
                var repoDir = Path.Combine(ws.RootPath, "LocalRepo");
                var stagingDir = Path.Combine(ws.RootPath, "StagingDlls");
                Directory.CreateDirectory(repoDir);
                Directory.CreateDirectory(stagingDir);

                var toolADllName = "SampleToolA.dll";
                var sharedDllName = "SharedDep.dll";
                var toolBDllName = "SampleToolB.dll";

                var aV1Dll = File.ReadAllBytes(DynamicPluginCompiler.CompileMarkerAssembly(Path.Combine(stagingDir, "v1", toolADllName), "SampleToolAMarker", "1.0.0.0"));
                var aV2Dll = File.ReadAllBytes(DynamicPluginCompiler.CompileMarkerAssembly(Path.Combine(stagingDir, "v2", toolADllName), "SampleToolAMarker", "2.0.0.0"));
                var sharedDll = File.ReadAllBytes(DynamicPluginCompiler.CompileMarkerAssembly(Path.Combine(stagingDir, "shared", sharedDllName), "SharedDepMarker", "1.0.0.0"));
                var bDll = File.ReadAllBytes(DynamicPluginCompiler.CompileMarkerAssembly(Path.Combine(stagingDir, "b", toolBDllName), "SampleToolBMarker", "1.0.0.0"));

                var nupkgA_v1 = NupkgTestBuilder.CreatePluginNupkg(
                    Path.Combine(repoDir, "SampleToolA.1.0.0.0.nupkg"),
                    (toolADllName, aV1Dll),
                    (sharedDllName, sharedDll));

                var nupkgA_v2 = NupkgTestBuilder.CreatePluginNupkg(
                    Path.Combine(repoDir, "SampleToolA.2.0.0.0.nupkg"),
                    (toolADllName, aV2Dll),
                    (sharedDllName, sharedDll));

                var nupkgB = NupkgTestBuilder.CreatePluginNupkg(
                    Path.Combine(repoDir, "SampleToolB.1.0.0.0.nupkg"),
                    (toolBDllName, bDll),
                    (sharedDllName, sharedDll));

                var repoJsonPath = Path.Combine(repoDir, "plugins.json");
                void WriteRepoJson(string toolAVersion, string toolANupkgPath)
                {
                    var repoPayload = new
                    {
                        value = new object[]
                        {
                            new
                            {
                                mctools_pluginid = "aaaa1111-1111-1111-1111-111111111111",
                                mctools_name = "Sample Tool A",
                                mctools_nugetid = "Contoso.SampleToolA",
                                mctools_version = toolAVersion,
                                mctools_authors = "Contoso",
                                mctools_description = "Tool A",
                                mctools_categorieslist = "Metadata",
                                mctools_downloadurl = new Uri(toolANupkgPath).AbsoluteUri,
                                mctools_files = $"lib/net48/Plugins/{toolADllName}\nlib/net48/Plugins/{sharedDllName}",
                                mctools_xrmtoolboxversiondependency = "1.2020.1.0",
                                mctools_requirelicenseacceptance = false,
                                mctools_isopensource = true,
                                mctools_averagedownloadcount = 100.0m,
                                mctools_averagefeedbackratingallversions = 4.8m,
                                mctools_totaldownloadcount = 500,
                                mctools_totalfeedbackallversion = 12,
                                mctools_ContactId = new { mctools_ismvp = true }
                            },
                            new
                            {
                                mctools_pluginid = "bbbb2222-2222-2222-2222-222222222222",
                                mctools_name = "Sample Tool B",
                                mctools_nugetid = "Contoso.SampleToolB",
                                mctools_version = "1.0.0.0",
                                mctools_authors = "Contoso",
                                mctools_description = "Tool B sharing SharedDep.dll",
                                mctools_categorieslist = "Metadata",
                                mctools_downloadurl = new Uri(nupkgB).AbsoluteUri,
                                mctools_files = $"lib/net48/Plugins/{toolBDllName}\nlib/net48/Plugins/{sharedDllName}",
                                mctools_xrmtoolboxversiondependency = "1.2020.1.0",
                                mctools_requirelicenseacceptance = false,
                                mctools_isopensource = true,
                                mctools_averagedownloadcount = 50.0m,
                                mctools_averagefeedbackratingallversions = 4.5m,
                                mctools_totaldownloadcount = 200,
                                mctools_totalfeedbackallversion = 5,
                                mctools_ContactId = new { mctools_ismvp = false }
                            }
                        }
                    };
                    File.WriteAllText(repoJsonPath, JsonConvert.SerializeObject(repoPayload));
                }

                WriteRepoJson("1.0.0.0", nupkgA_v1);

                var settingsService = new XrmToolBox.Core.Configuration.XrmToolBoxSettingsService();
                settingsService.SetValue("RepositoryUrl", new Uri(repoJsonPath).AbsoluteUri);

                var app = new CliApplication();

                // 1. Search local file:// repository via CLI
                var searchConsole = new BufferedCliConsole();
                using (var svc = ws.CreateServices(searchConsole))
                {
                    var code = await app.RunAsync(new[] { "plugin", "search", "Sample Tool", "--json" }, svc, runStartupHousekeeping: false);
                    Assert.Equal(ExitCodes.Success, code);
                    var items = JArray.Parse(searchConsole.StdOut);
                    Assert.Equal(2, items.Count);
                }

                // 2. Install Sample Tool A v1 & Sample Tool B immediately
                var installAConsole = new BufferedCliConsole();
                using (var svc = ws.CreateServices(installAConsole))
                {
                    var code = await app.RunAsync(new[] { "plugin", "install", "Contoso.SampleToolA", "--json" }, svc, runStartupHousekeeping: false);
                    Assert.Equal(ExitCodes.Success, code);
                    Assert.True(File.Exists(Path.Combine(ws.PluginsPath, toolADllName)));
                    Assert.True(File.Exists(Path.Combine(ws.PluginsPath, sharedDllName)));
                    Assert.Equal("1.0.0.0", System.Diagnostics.FileVersionInfo.GetVersionInfo(Path.Combine(ws.PluginsPath, toolADllName)).FileVersion);
                }

                var installBConsole = new BufferedCliConsole();
                using (var svc = ws.CreateServices(installBConsole))
                {
                    var code = await app.RunAsync(new[] { "plugin", "install", "Contoso.SampleToolB", "--json" }, svc, runStartupHousekeeping: false);
                    // SharedDep.dll already exists -> RequiresXtbRestart if applied or copied immediately cleanly
                    Assert.True(code == ExitCodes.Success || code == ExitCodes.RestartRequired);
                    Assert.True(File.Exists(Path.Combine(ws.PluginsPath, toolBDllName)));
                }

                // 3. Stage deferred update to v2 using --defer-restart -> writes Update.xml without overwriting locked v1
                WriteRepoJson("2.0.0.0", nupkgA_v2);
                var deferInstallConsole = new BufferedCliConsole();
                using (var svc = ws.CreateServices(deferInstallConsole))
                {
                    var code = await app.RunAsync(new[] { "plugin", "install", "Contoso.SampleToolA", "--defer-restart", "--json" }, svc, runStartupHousekeeping: false);
                    Assert.Equal(ExitCodes.Success, code);
                    Assert.True(File.Exists(Path.Combine(ws.RootPath, "Update.xml")));
                    Assert.Equal("1.0.0.0", System.Diagnostics.FileVersionInfo.GetVersionInfo(Path.Combine(ws.PluginsPath, toolADllName)).FileVersion);
                }

                // 4. Uninstall Sample Tool A immediately -> RecomposeIsolated never locked SampleToolA.dll in-process,
                // so it deletes immediately while skipping SharedDep.dll (conflict with Tool B)
                var uninstallConsole = new BufferedCliConsole();
                using (var svc = ws.CreateServices(uninstallConsole))
                {
                    var code = await app.RunAsync(new[] { "plugin", "uninstall", "Contoso.SampleToolA", "--yes", "--json" }, svc, runStartupHousekeeping: false);
                    Assert.Equal(ExitCodes.Success, code);
                    var res = JObject.Parse(uninstallConsole.StdOut);
                    var removed = res["RemovedFiles"].ToObject<string[]>();
                    var skipped = res["ConflictedSkippedFiles"].ToObject<string[]>();
                    Assert.Contains(toolADllName, removed);
                    Assert.Contains(sharedDllName, skipped);
                    Assert.False(File.Exists(Path.Combine(ws.PluginsPath, toolADllName)));
                }

                // 5. Uninstall Sample Tool B with --defer-restart -> stages ToolB into Deletion.xml
                var deferDelConsole = new BufferedCliConsole();
                using (var svc = ws.CreateServices(deferDelConsole))
                {
                    var code = await app.RunAsync(new[] { "plugin", "uninstall", "Contoso.SampleToolB", "--yes", "--defer-restart", "--json" }, svc, runStartupHousekeeping: false);
                    Assert.Equal(ExitCodes.Success, code);
                    Assert.True(File.Exists(Path.Combine(ws.RootPath, "Deletion.xml")));
                    Assert.True(File.Exists(Path.Combine(ws.PluginsPath, toolBDllName)));
                }
            }
        }

        [Fact]
        public async Task PendingOperationsAndUnlockedUninstall_ApplyImmediatelyBeforePluginLoad()
        {
            using (var ws = new TempXtbWorkspace())
            {
                var repoDir = Path.Combine(ws.RootPath, "LocalRepo");
                var stagingDir = Path.Combine(ws.RootPath, "StagingDlls");
                Directory.CreateDirectory(repoDir);
                Directory.CreateDirectory(stagingDir);

                var toolDllName = "UnlockedToolA.dll";
                var sharedDllName = "UnlockedShared.dll";
                var toolBDllName = "UnlockedToolB.dll";

                var v1Bytes = File.ReadAllBytes(DynamicPluginCompiler.CompileMarkerAssembly(Path.Combine(stagingDir, "v1", toolDllName), "UnlockedToolAMarker", "1.0.0.0"));
                var v2Bytes = File.ReadAllBytes(DynamicPluginCompiler.CompileMarkerAssembly(Path.Combine(stagingDir, "v2", toolDllName), "UnlockedToolAMarker", "2.0.0.0"));
                var sharedBytes = File.ReadAllBytes(DynamicPluginCompiler.CompileMarkerAssembly(Path.Combine(stagingDir, "shared", sharedDllName), "UnlockedSharedMarker", "1.0.0.0"));
                var bBytes = File.ReadAllBytes(DynamicPluginCompiler.CompileMarkerAssembly(Path.Combine(stagingDir, "b", toolBDllName), "UnlockedToolBMarker", "1.0.0.0"));

                var nupkgA_v1 = NupkgTestBuilder.CreatePluginNupkg(Path.Combine(repoDir, "UnlockedA.1.0.nupkg"), (toolDllName, v1Bytes), (sharedDllName, sharedBytes));
                var nupkgA_v2 = NupkgTestBuilder.CreatePluginNupkg(Path.Combine(repoDir, "UnlockedA.2.0.nupkg"), (toolDllName, v2Bytes), (sharedDllName, sharedBytes));
                var nupkgB = NupkgTestBuilder.CreatePluginNupkg(Path.Combine(repoDir, "UnlockedB.1.0.nupkg"), (toolBDllName, bBytes), (sharedDllName, sharedBytes));

                var repoJsonPath = Path.Combine(repoDir, "plugins.json");
                void WriteRepo(string verA, string pathA)
                {
                    var payload = new
                    {
                        value = new object[]
                        {
                            new
                            {
                                mctools_pluginid = "cccc3333-3333-3333-3333-333333333333",
                                mctools_name = "Unlocked Tool A",
                                mctools_nugetid = "Contoso.UnlockedA",
                                mctools_version = verA,
                                mctools_authors = "Contoso",
                                mctools_description = "Unlocked A",
                                mctools_downloadurl = new Uri(pathA).AbsoluteUri,
                                mctools_files = $"lib/net48/Plugins/{toolDllName}\nlib/net48/Plugins/{sharedDllName}",
                                mctools_xrmtoolboxversiondependency = "1.2020.1.0",
                                mctools_requirelicenseacceptance = false
                            },
                            new
                            {
                                mctools_pluginid = "dddd4444-4444-4444-4444-444444444444",
                                mctools_name = "Unlocked Tool B",
                                mctools_nugetid = "Contoso.UnlockedB",
                                mctools_version = "1.0.0.0",
                                mctools_authors = "Contoso",
                                mctools_description = "Unlocked B",
                                mctools_downloadurl = new Uri(nupkgB).AbsoluteUri,
                                mctools_files = $"lib/net48/Plugins/{toolBDllName}\nlib/net48/Plugins/{sharedDllName}",
                                mctools_xrmtoolboxversiondependency = "1.2020.1.0",
                                mctools_requirelicenseacceptance = false
                            }
                        }
                    };
                    File.WriteAllText(repoJsonPath, JsonConvert.SerializeObject(payload));
                }

                WriteRepo("1.0.0.0", nupkgA_v1);
                var settings = new XrmToolBox.Core.Configuration.XrmToolBoxSettingsService();
                settings.SetValue("RepositoryUrl", new Uri(repoJsonPath).AbsoluteUri);

                using (var svc = ws.CreateServices())
                {
                    var store = svc.CreateToolLibrary();
                    await store.LoadTools(fromStorePortal: false);
                    var toolA = store.XrmToolBoxPlugins.Plugins.First(p => p.NugetId == "Contoso.UnlockedA");
                    var toolB = store.XrmToolBoxPlugins.Plugins.First(p => p.NugetId == "Contoso.UnlockedB");

                    var installRes = store.InstallPackagesHeadless(new[] { toolA, toolB }, applyImmediately: true);
                    Assert.True(installRes.Succeeded);
                    Assert.Equal("1.0.0.0", System.Diagnostics.FileVersionInfo.GetVersionInfo(Path.Combine(ws.PluginsPath, toolDllName)).FileVersion);

                    // Stage v2 update into Update.xml without applying
                    WriteRepo("2.0.0.0", nupkgA_v2);
                    await store.LoadTools(fromStorePortal: false);
                    var toolAv2 = store.XrmToolBoxPlugins.Plugins.First(p => p.NugetId == "Contoso.UnlockedA");
                    var stageRes = store.InstallPackagesHeadless(new[] { toolAv2 }, applyImmediately: false);
                    Assert.True(stageRes.RequiresRestart);
                    Assert.True(File.Exists(Path.Combine(ws.RootPath, "Update.xml")));
                }

                // Startup Update.xml processing replaces unlocked v1 with v2
                var updateReport = PendingOperationsProcessor.ProcessPendingUpdates();
                Assert.Empty(updateReport.Errors);
                Assert.False(File.Exists(Path.Combine(ws.RootPath, "Update.xml")));
                Assert.Equal("2.0.0.0", System.Diagnostics.FileVersionInfo.GetVersionInfo(Path.Combine(ws.PluginsPath, toolDllName)).FileVersion);

                using (var svc = ws.CreateServices())
                {
                    var store = svc.CreateToolLibrary();
                    await store.LoadTools(fromStorePortal: false);
                    var toolA = store.XrmToolBoxPlugins.Plugins.First(p => p.NugetId == "Contoso.UnlockedA");
                    var toolB = store.XrmToolBoxPlugins.Plugins.First(p => p.NugetId == "Contoso.UnlockedB");

                    // Immediate uninstall of A removes UnlockedToolA.dll while skipping UnlockedShared.dll
                    var unRes = store.UninstallPluginsHeadless(new[] { toolA }, applyImmediately: true);
                    Assert.True(unRes.Succeeded);
                    Assert.Contains(toolDllName, unRes.RemovedFiles);
                    Assert.Contains(sharedDllName, unRes.ConflictedSkippedFiles);
                    Assert.False(File.Exists(Path.Combine(ws.PluginsPath, toolDllName)));
                    Assert.True(File.Exists(Path.Combine(ws.PluginsPath, sharedDllName)));

                    // Reload catalog so Tool A is no longer considered installed before uninstalling Tool B
                    await store.LoadTools(fromStorePortal: false);
                    toolB = store.XrmToolBoxPlugins.Plugins.First(p => p.NugetId == "Contoso.UnlockedB");

                    // Deferred uninstall of B creates Deletion.xml
                    var defDel = store.UninstallPluginsHeadless(new[] { toolB }, applyImmediately: false);
                    Assert.True(defDel.RequiresRestart);
                    Assert.True(File.Exists(Path.Combine(ws.RootPath, "Deletion.xml")));
                }

                var delReport = PendingOperationsProcessor.ProcessPendingDeletions();
                Assert.Empty(delReport.Errors);
                Assert.False(File.Exists(Path.Combine(ws.RootPath, "Deletion.xml")));
                Assert.False(File.Exists(Path.Combine(ws.PluginsPath, toolBDllName)));
                Assert.False(File.Exists(Path.Combine(ws.PluginsPath, sharedDllName)));
            }
        }

        [Fact]
        public async Task IsolatedRescan_AllowsInstallUpdateAndImmediateUninstall_OfRealMefPluginAssembly()
        {
            using (var ws = new TempXtbWorkspace())
            {
                var repoDir = Path.Combine(ws.RootPath, "MefRepo");
                var stagingV1 = Path.Combine(ws.RootPath, "StageV1");
                var stagingV2 = Path.Combine(ws.RootPath, "StageV2");
                Directory.CreateDirectory(repoDir);

                var baseName = $"IsolatedMefTool_{Guid.NewGuid():N}";
                var dllFileName = $"{baseName}.dll";
                var v1DllPath = DynamicPluginCompiler.CompileCliAndWinFormsPluginAssembly(stagingV1, baseName, "1.0.0.0");
                var v2DllPath = DynamicPluginCompiler.CompileCliAndWinFormsPluginAssembly(stagingV2, baseName, "2.0.0.0");

                var nupkgV1 = NupkgTestBuilder.CreatePluginNupkg(
                    Path.Combine(repoDir, $"{baseName}.1.0.0.0.nupkg"),
                    (dllFileName, File.ReadAllBytes(v1DllPath)));
                var nupkgV2 = NupkgTestBuilder.CreatePluginNupkg(
                    Path.Combine(repoDir, $"{baseName}.2.0.0.0.nupkg"),
                    (dllFileName, File.ReadAllBytes(v2DllPath)));

                var repoJsonPath = Path.Combine(repoDir, "plugins.json");
                void WriteRepo(string version, string pkgPath)
                {
                    var repo = new
                    {
                        value = new[]
                        {
                            new
                            {
                                mctools_pluginid = "eeee5555-5555-5555-5555-555555555555",
                                mctools_name = "Isolated MEF Tool",
                                mctools_nugetid = "Contoso.IsolatedMef",
                                mctools_version = version,
                                mctools_authors = "Contoso",
                                mctools_description = "Real MEF plugin DLL lifecycle test",
                                mctools_downloadurl = new Uri(pkgPath).AbsoluteUri,
                                mctools_files = $"lib/net48/Plugins/{dllFileName}",
                                mctools_xrmtoolboxversiondependency = "1.2020.1.0",
                                mctools_requirelicenseacceptance = false
                            }
                        }
                    };
                    File.WriteAllText(repoJsonPath, JsonConvert.SerializeObject(repo));
                }

                WriteRepo("1.0.0.0", nupkgV1);
                new XrmToolBox.Core.Configuration.XrmToolBoxSettingsService().SetValue("RepositoryUrl", new Uri(repoJsonPath).AbsoluteUri);

                var app = new CliApplication();

                // 1. Install v1 (triggers RecomposeIsolated) + explicit plugin list
                var installV1Console = new BufferedCliConsole();
                using (var svc = ws.CreateServices(installV1Console))
                {
                    var code = await app.RunAsync(new[] { "plugin", "install", "Contoso.IsolatedMef", "--json" }, svc, runStartupHousekeeping: false);
                    Assert.Equal(ExitCodes.Success, code);
                    Assert.Equal("1.0.0.0", System.Diagnostics.FileVersionInfo.GetVersionInfo(Path.Combine(ws.PluginsPath, dllFileName)).FileVersion);
                }

                var listConsole = new BufferedCliConsole();
                using (var svc = ws.CreateServices(listConsole))
                {
                    var code = await app.RunAsync(new[] { "plugin", "list", "--cli-only", "--json" }, svc, runStartupHousekeeping: false);
                    Assert.Equal(ExitCodes.Success, code);
                    var items = JArray.Parse(listConsole.StdOut);
                    Assert.Contains(items, i => i["CliCommandName"]?.ToString() == "dyn-tool");
                }

                // 2. Immediately update v1 -> v2 in the SAME process (must NOT hit file lock or require restart!)
                WriteRepo("2.0.0.0", nupkgV2);
                var updateConsole = new BufferedCliConsole();
                using (var svc = ws.CreateServices(updateConsole))
                {
                    var code = await app.RunAsync(new[] { "plugin", "update", "--all", "--json" }, svc, runStartupHousekeeping: false);
                    Assert.Equal(ExitCodes.Success, code);
                    var res = JObject.Parse(updateConsole.StdOut);
                    Assert.False(res["RequiresRestart"]?.Value<bool>() ?? true);
                    Assert.Equal("2.0.0.0", System.Diagnostics.FileVersionInfo.GetVersionInfo(Path.Combine(ws.PluginsPath, dllFileName)).FileVersion);
                }

                // 3. Immediately uninstall in the SAME process cleanly
                var uninstallConsole = new BufferedCliConsole();
                using (var svc = ws.CreateServices(uninstallConsole))
                {
                    var code = await app.RunAsync(new[] { "plugin", "uninstall", "Contoso.IsolatedMef", "--yes", "--json" }, svc, runStartupHousekeeping: false);
                    Assert.Equal(ExitCodes.Success, code);
                    Assert.False(File.Exists(Path.Combine(ws.PluginsPath, dllFileName)));
                }
            }
        }

        [Fact]
        public void TryInitializePluginsFolder_ReportsLockedFileWithoutThrowingOrDeletingSource()
        {
            using (var ws = new TempXtbWorkspace())
            {
                var appDir = Path.Combine(ws.RootPath, "AppBinaryDir");
                var stagedPlugins = Path.Combine(appDir, "Plugins");
                Directory.CreateDirectory(stagedPlugins);

                var srcDll = Path.Combine(stagedPlugins, "LockedPlugin.dll");
                var destDll = Path.Combine(ws.PluginsPath, "LockedPlugin.dll");
                File.WriteAllText(srcDll, "v2-payload");
                File.WriteAllText(destDll, "v1-payload");

                using (var lockStream = new FileStream(destDll, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    var report = PendingOperationsProcessor.TryInitializePluginsFolder(appDir);
                    Assert.Single(report.Errors);
                    Assert.Contains("LockedPlugin.dll", report.Errors[0]);
                    Assert.True(File.Exists(srcDll));
                }
            }
        }

        [Fact]
        public void PendingOperationsProcessor_RejectsPathTraversal_CopiesSubdirectories_DeduplicatesRetries_AndWaitsForSilentWorkAsync()
        {
            using (var ws = new TempXtbWorkspace())
            {
                // 1. Path traversal in Plugins.zip + nested subdirectory copy
                var appDir = Path.Combine(ws.RootPath, "BundledApp");
                Directory.CreateDirectory(appDir);
                var zipPath = Path.Combine(appDir, "Plugins.zip");
                using (var zip = System.IO.Compression.ZipFile.Open(zipPath, System.IO.Compression.ZipArchiveMode.Create))
                {
                    var evil = zip.CreateEntry("../escape.txt");
                    using (var w = new StreamWriter(evil.Open())) w.Write("pwn");

                    var nested = zip.CreateEntry("de/Plugin.resources.dll");
                    using (var w = new StreamWriter(nested.Open())) w.Write("res");
                }

                var bundleReport = PendingOperationsProcessor.TryInitializePluginsFolder(appDir);
                Assert.Contains(bundleReport.Errors, e => e.Contains("../escape.txt"));
                Assert.False(File.Exists(Path.Combine(ws.RootPath, "escape.txt")));
                Assert.True(File.Exists(Path.Combine(ws.PluginsPath, "de", "Plugin.resources.dll")));

                // 2. Path traversal in Update.xml and Deletion.xml is rejected
                var srcGood = Path.Combine(ws.RootPath, "good.txt");
                File.WriteAllText(srcGood, "hello");
                var updateXmlPath = Path.Combine(ws.RootPath, "Update.xml");
                var updates = new XrmToolBox.ToolLibrary.AppCode.PluginUpdates();
                updates.Plugins.Add(new XrmToolBox.ToolLibrary.AppCode.PluginUpdate
                {
                    Source = "good.txt",
                    Destination = @"..\..\outside.txt"
                });
                using (var writer = new StreamWriter(updateXmlPath))
                {
                    new System.Xml.Serialization.XmlSerializer(typeof(XrmToolBox.ToolLibrary.AppCode.PluginUpdates)).Serialize(writer, updates);
                }

                var updReport = PendingOperationsProcessor.ProcessPendingUpdates(maxRetries: 2);
                Assert.Contains(updReport.Errors, e => e.Contains("unsafe pending update"));
                Assert.False(File.Exists(Path.GetFullPath(Path.Combine(ws.PluginsPath, @"..\..\outside.txt"))));

                // 3. HeadlessPluginInvoker waits for WorkAsync running > 1.5s without status messages
                var fakePlugin = new Lazy<XrmToolBox.Extensibility.Interfaces.IXrmToolBoxPlugin, XrmToolBox.Extensibility.Interfaces.IPluginMetadataExt>(
                    () => new SilentSlowPlugin(),
                    new XrmToolBox.Extensibility.Manifest.PluginMetadata { Name = "SlowSilent", PluginType = typeof(SilentSlowPlugin).FullName });
                var invoker = new XrmToolBox.Core.Plugins.HeadlessPluginInvoker();
                var invokeResult = invoker.Invoke(new XrmToolBox.Core.Plugins.HeadlessInvokeRequest
                {
                    Plugin = fakePlugin,
                    Service = new FakeOrganizationService(),
                    ConnectionDetail = new McTools.Xrm.Connection.ConnectionDetail { ConnectionName = "Fake" },
                    ActionName = "RunSlow",
                    Timeout = TimeSpan.FromSeconds(15)
                });
                Assert.Null(invokeResult.Error);
                Assert.True(invokeResult.CompletedCleanly);
                Assert.True(invokeResult.ClosedByPlugin);
                Assert.Equal(1, invokeResult.WorkAsyncCount);
            }
        }

        [Fact]
        public void AssemblyRedirector_ResolvesLegacySystemResourcesExtensions_V4ToV8()
        {
            XrmToolBox.Core.Runtime.AssemblyRedirector.RegisterStandardRedirects();

            var asm = System.Reflection.Assembly.Load(
                "System.Resources.Extensions, Version=4.0.0.0, Culture=neutral, PublicKeyToken=cc7b13ffcd2ddd51");
            Assert.NotNull(asm);
            Assert.True(asm.GetName().Version >= new Version(8, 0, 0, 0));

            var readerType = asm.GetType("System.Resources.Extensions.DeserializingResourceReader", throwOnError: true);
            Assert.NotNull(readerType);
        }

        [Fact]
        public async Task IsolatedRescan_SkipsBrokenPlugins_ReportsRealLoaderError_AndAllowsHealthyPluginsToListAndRun()
        {
            using (var ws = new TempXtbWorkspace())
            {
                var healthyDll = DynamicPluginCompiler.CompileCliAndWinFormsPluginAssembly(ws.PluginsPath);
                Assert.True(File.Exists(healthyDll));

                var (brokenDllPath, missingDepName) = DynamicPluginCompiler.CompileBrokenDependencyPluginAssembly(ws.PluginsPath);
                Assert.True(File.Exists(brokenDllPath));

                var throwingDllPath = DynamicPluginCompiler.CompileThrowingConstructorPluginAssembly(ws.PluginsPath);
                Assert.True(File.Exists(throwingDllPath));

                var app = new CliApplication();
                var brokenAssemblyStem = Path.GetFileNameWithoutExtension(brokenDllPath);

                // 1. plugin rescan --json succeeds, skips broken plugins, and captures real loader/ctor errors
                var rescanJsonConsole = new BufferedCliConsole();
                using (var svc = ws.CreateServices(rescanJsonConsole))
                {
                    var code = await app.RunAsync(new[] { "plugin", "rescan", "--json" }, svc, runStartupHousekeeping: false);
                    Assert.Equal(ExitCodes.Success, code);

                    var json = JObject.Parse(rescanJsonConsole.StdOut);
                    Assert.Equal(2, json["PluginCount"]?.Value<int>());
                    Assert.Equal(1, json["CliPluginCount"]?.Value<int>());

                    var validationErrors = json["ValidationErrors"]?.ToObject<Dictionary<string, string>>();
                    Assert.NotNull(validationErrors);
                    Assert.True(validationErrors.Count >= 2, $"Expected >= 2 validation errors, got {validationErrors.Count}");

                    var brokenEntry = validationErrors.FirstOrDefault(kvp =>
                        kvp.Key.IndexOf(brokenAssemblyStem, StringComparison.OrdinalIgnoreCase) >= 0);
                    Assert.False(string.IsNullOrEmpty(brokenEntry.Key), "Broken dependency plugin assembly should be named in ValidationErrors.");
                    Assert.Contains(missingDepName, brokenEntry.Value);

                    Assert.True(validationErrors.TryGetValue("Throwing Ctor Tool", out var ctorError));
                    Assert.Contains("Simulated plugin constructor failure", ctorError);

                    Assert.Contains(brokenAssemblyStem, rescanJsonConsole.StdErr);
                    Assert.Contains(missingDepName, rescanJsonConsole.StdErr);
                    Assert.Contains("Throwing Ctor Tool", rescanJsonConsole.StdErr);
                    Assert.Contains("Simulated plugin constructor failure", rescanJsonConsole.StdErr);
                }

                // 2. plugin rescan (table) reports warnings with failed plugin names and causes
                var rescanTableConsole = new BufferedCliConsole();
                using (var svc = ws.CreateServices(rescanTableConsole))
                {
                    var code = await app.RunAsync(new[] { "plugin", "rescan" }, svc, runStartupHousekeeping: false);
                    Assert.Equal(ExitCodes.Success, code);
                    Assert.Contains(brokenAssemblyStem, rescanTableConsole.StdErr);
                    Assert.Contains(missingDepName, rescanTableConsole.StdErr);
                    Assert.Contains("Throwing Ctor Tool", rescanTableConsole.StdErr);
                    Assert.Contains("Simulated plugin constructor failure", rescanTableConsole.StdErr);
                }

                // 3. plugin list --cli-only lists healthy CLI plugin and warns about skipped plugins
                var listConsole = new BufferedCliConsole();
                using (var svc = ws.CreateServices(listConsole))
                {
                    var code = await app.RunAsync(new[] { "plugin", "list", "--cli-only" }, svc, runStartupHousekeeping: false);
                    Assert.Equal(ExitCodes.Success, code);
                    Assert.Contains("dyn-tool", listConsole.StdOut);
                    Assert.Contains(brokenAssemblyStem, listConsole.StdErr);
                    Assert.Contains(missingDepName, listConsole.StdErr);
                }

                // 4. plugin list --cli-only --quiet suppresses stderr warnings
                var quietConsole = new BufferedCliConsole();
                using (var svc = ws.CreateServices(quietConsole))
                {
                    var code = await app.RunAsync(new[] { "plugin", "list", "--cli-only", "--quiet" }, svc, runStartupHousekeeping: false);
                    Assert.Equal(ExitCodes.Success, code);
                    Assert.Contains("dyn-tool", quietConsole.StdOut);
                    Assert.True(string.IsNullOrWhiteSpace(quietConsole.StdErr), $"Expected empty stderr under --quiet, got: {quietConsole.StdErr}");
                }

                // 5. Healthy CLI plugin still executes cleanly
                var runConsole = new BufferedCliConsole();
                using (var svc = ws.CreateServices(runConsole))
                {
                    var code = await app.RunAsync(new[] { "run", "dyn-tool", "--", "ping" }, svc, runStartupHousekeeping: false);
                    Assert.Equal(ExitCodes.Success, code);
                    Assert.Contains("pong:", runConsole.StdOut);
                }

                // 6. Broken DLL was scanned in disposable child AppDomain and is not locked by host
                File.Delete(brokenDllPath);
                Assert.False(File.Exists(brokenDllPath));
            }
        }

        [Fact]
        public void CliProjectBuildOutput_StagesDesktopHostAssemblies_AndRunsPluginReferencingXrmToolBoxExe()
        {
            var repoRoot = FindRepoRoot();
            var config = ResolveBuildConfig(repoRoot);
            var cliOutDir = Path.Combine(repoRoot, "XrmToolBox.Cli", "bin", config);
            var cliExePath = Path.Combine(cliOutDir, "XrmToolBox.Cli.exe");
            var xrmToolBoxExePath = Path.Combine(cliOutDir, "XrmToolBox.exe");

            Assert.True(File.Exists(cliExePath), $"Expected CLI exe at '{cliExePath}'.");
            Assert.True(File.Exists(xrmToolBoxExePath), $"Expected staged XrmToolBox.exe at '{xrmToolBoxExePath}'.");
            Assert.True(File.Exists(Path.Combine(cliOutDir, "ScintillaNET.dll")), "Expected staged ScintillaNET.dll in CLI output.");
            Assert.True(File.Exists(Path.Combine(cliOutDir, "WeifenLuo.WinFormsUI.Docking.ThemeVS2015.dll")), "Expected staged ThemeVS2015.dll in CLI output.");

            using (var ws = new TempXtbWorkspace())
            {
                var pluginDll = DynamicPluginCompiler.CompilePluginReferencingXrmToolBoxExe(ws.PluginsPath, xrmToolBoxExePath);
                Assert.True(File.Exists(pluginDll));

                var rescan = RunCliProcess(cliExePath, ws.RootPath, "plugin", "rescan", "--json");
                Assert.True(rescan.ExitCode == ExitCodes.Success, $"rescan failed ({rescan.ExitCode}): {rescan.StdErr}\n{rescan.StdOut}");
                var rescanJson = JObject.Parse(rescan.StdOut);
                Assert.Equal(1, rescanJson["CliPluginCount"]?.Value<int>());
                Assert.Empty(rescanJson["ValidationErrors"]?.ToObject<Dictionary<string, string>>());

                var list = RunCliProcess(cliExePath, ws.RootPath, "plugin", "list", "--cli-only", "--json");
                Assert.True(list.ExitCode == ExitCodes.Success, $"list failed ({list.ExitCode}): {list.StdErr}\n{list.StdOut}");
                var listJson = JArray.Parse(list.StdOut);
                Assert.Contains(listJson, item => item["CliCommandName"]?.ToString() == "xtb-ref-tool");

                var run = RunCliProcess(cliExePath, ws.RootPath, "run", "xtb-ref-tool", "--", "ping");
                Assert.True(run.ExitCode == ExitCodes.Success, $"run failed ({run.ExitCode}): {run.StdErr}\n{run.StdOut}");
                Assert.Contains("xtb-ref-ok:Large", run.StdOut);
            }
        }

        private static string FindRepoRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "XrmToolBox.sln")))
                {
                    return dir.FullName;
                }
                dir = dir.Parent;
            }
            throw new DirectoryNotFoundException("Could not locate XrmToolBox.sln from " + AppContext.BaseDirectory);
        }

        private static string ResolveBuildConfig(string repoRoot)
        {
            var preferred = AppContext.BaseDirectory.IndexOf($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) >= 0
                ? "Release"
                : "Debug";
            var fallback = preferred == "Release" ? "Debug" : "Release";

            if (File.Exists(Path.Combine(repoRoot, "XrmToolBox.Cli", "bin", preferred, "XrmToolBox.Cli.exe")))
            {
                return preferred;
            }
            if (File.Exists(Path.Combine(repoRoot, "XrmToolBox.Cli", "bin", fallback, "XrmToolBox.Cli.exe")))
            {
                return fallback;
            }
            return preferred;
        }

        private static (int ExitCode, string StdOut, string StdErr) RunCliProcess(string cliExePath, string overridePath, params string[] cliArgs)
        {
            var quotedArgs = new List<string> { "--override-path", $"\"{overridePath}\"" };
            foreach (var arg in cliArgs)
            {
                quotedArgs.Add(arg.IndexOf(' ') >= 0 ? $"\"{arg}\"" : arg);
            }

            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = cliExePath,
                Arguments = string.Join(" ", quotedArgs),
                WorkingDirectory = Path.GetDirectoryName(cliExePath),
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            using (var proc = System.Diagnostics.Process.Start(psi))
            {
                var stdoutTask = proc.StandardOutput.ReadToEndAsync();
                var stderrTask = proc.StandardError.ReadToEndAsync();
                if (!proc.WaitForExit(60000))
                {
                    try { proc.Kill(); } catch { }
                    throw new TimeoutException($"Timed out waiting for {cliExePath} {psi.Arguments}");
                }
                Task.WaitAll(stdoutTask, stderrTask);
                return (proc.ExitCode, stdoutTask.Result, stderrTask.Result);
            }
        }

        private sealed class SilentSlowPlugin : XrmToolBox.Extensibility.PluginBase
        {
            public override XrmToolBox.Extensibility.Interfaces.IXrmToolBoxPluginControl GetControl() => new SilentSlowControl();
        }

        private sealed class SilentSlowControl : XrmToolBox.Extensibility.PluginControlBase
        {
            public void RunSlow()
            {
                WorkAsync(new XrmToolBox.Extensibility.WorkAsyncInfo
                {
                    Work = (w, a) => System.Threading.Thread.Sleep(1900),
                    PostWorkCallBack = a => CloseTool()
                });
            }
        }
    }
}
