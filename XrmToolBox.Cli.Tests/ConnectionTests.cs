using Newtonsoft.Json.Linq;
using System;
using System.Threading.Tasks;
using XrmToolBox.Cli.Infrastructure;
using XrmToolBox.Core.Connections;
using Xunit;

namespace XrmToolBox.Cli.Tests
{
    [Collection("XtbWorkspace")]
    public class ConnectionTests
    {
        [Fact]
        public void RedactConnectionString_RedactsAllSensitiveKeys()
        {
            var raw = "AuthType=ClientSecret;Url=https://org.crm.dynamics.com;ClientId=11111111-1111-1111-1111-111111111111;ClientSecret=super-secret-value;Password=another-secret;Token=tok123;";
            var redacted = HeadlessConnectionService.RedactConnectionString(raw);

            Assert.DoesNotContain("super-secret-value", redacted);
            Assert.DoesNotContain("another-secret", redacted);
            Assert.DoesNotContain("tok123", redacted);
            Assert.Contains("ClientSecret=***", redacted);
            Assert.Contains("Password=***", redacted);
            Assert.Contains("Token=***", redacted);
            Assert.Contains("Url=https://org.crm.dynamics.com", redacted);
        }

        [Fact]
        public void HeadlessConnectionService_CrudAndDuplicateProtection_Works()
        {
            using (var ws = new TempXtbWorkspace())
            {
                var svc = new HeadlessConnectionService(ws.ConnectionsPath);
                var added = svc.AddConnection(new ConnectionCreateRequest
                {
                    Name = "DEV-CS",
                    ConnectionString = "AuthType=ClientSecret;Url=https://dev.crm.dynamics.com;ClientId=00000000-0000-0000-0000-000000000001;ClientSecret=my-top-secret;"
                });

                Assert.NotNull(added.Detail.ConnectionId);
                Assert.True(added.Detail.UseConnectionString);

                Assert.Throws<InvalidOperationException>(() => svc.AddConnection(new ConnectionCreateRequest
                {
                    Name = "dev-cs",
                    ConnectionString = "AuthType=OAuth;Url=https://dev.crm.dynamics.com;"
                }));

                var byId = svc.FindSavedConnection(added.Detail.ConnectionId.Value.ToString());
                Assert.NotNull(byId);
                Assert.Equal("DEV-CS", byId.Detail.ConnectionName);

                var updated = svc.UpdateConnection(
                    "DEV-CS",
                    newName: "DEV-RENAMED",
                    newUrl: "https://dev2.crm.dynamics.com",
                    newTimeout: "00:05:00");

                Assert.Equal("DEV-RENAMED", updated.Detail.ConnectionName);
                Assert.Equal("https://dev2.crm.dynamics.com", updated.Detail.OriginalUrl);
                Assert.Equal(TimeSpan.FromMinutes(5), updated.Detail.Timeout);

                Assert.True(svc.RemoveConnection("DEV-RENAMED"));
                Assert.Empty(svc.ListConnections());
            }
        }

        [Fact]
        public async Task ConnectionCliCommands_AddShowRedactsSecretUpdateRemoveAndTest()
        {
            using (var ws = new TempXtbWorkspace())
            {
                var app = new CliApplication();
                var fakeOrg = new FakeOrganizationService();

                // 1. Add connection with secret
                var addConsole = new BufferedCliConsole();
                using (var svc = ws.CreateServices(addConsole))
                {
                    var code = await app.RunAsync(new[]
                    {
                        "conn", "add",
                        "--name", "UAT",
                        "--url", "https://uat.crm.dynamics.com",
                        "--auth-type", "ClientSecret",
                        "--client-id", "44444444-4444-4444-4444-444444444444",
                        "--client-secret", "DO-NOT-PRINT-ME",
                        "--json"
                    }, svc, runStartupHousekeeping: false);

                    Assert.Equal(ExitCodes.Success, code);
                    Assert.DoesNotContain("DO-NOT-PRINT-ME", addConsole.StdOut);
                }

                // 2. Show must redact secret and mark HasStoredClientSecret=true
                var showConsole = new BufferedCliConsole();
                using (var svc = ws.CreateServices(showConsole))
                {
                    var code = await app.RunAsync(new[] { "connection", "show", "UAT", "--json" }, svc, runStartupHousekeeping: false);
                    Assert.Equal(ExitCodes.Success, code);
                    Assert.DoesNotContain("DO-NOT-PRINT-ME", showConsole.StdOut);
                    var json = JObject.Parse(showConsole.StdOut);
                    Assert.Equal("UAT", json["Name"]?.ToString());
                    Assert.True(json["HasStoredClientSecret"]?.Value<bool>() ?? false);
                }

                // 2b. Update name & timeout offline
                var updateConsole = new BufferedCliConsole();
                using (var svc = ws.CreateServices(updateConsole))
                {
                    var code = await app.RunAsync(new[]
                    {
                        "connection", "update", "UAT", "--new-name", "UAT-RENAMED", "--timeout", "00:04:00", "--json"
                    }, svc, runStartupHousekeeping: false);
                    Assert.Equal(ExitCodes.Success, code);
                }

                // 3. Files command
                var filesConsole = new BufferedCliConsole();
                using (var svc = ws.CreateServices(filesConsole))
                {
                    var code = await app.RunAsync(new[] { "connection", "files", "--json" }, svc, runStartupHousekeeping: false);
                    Assert.Equal(ExitCodes.Success, code);
                    var files = JArray.Parse(filesConsole.StdOut);
                    Assert.Single(files);
                }

                // 4. Test command using injected fake connector
                var testConsole = new BufferedCliConsole();
                using (var svc = ws.CreateServices(
                    testConsole,
                    connector: (req, step, ct) => Task.FromResult(fakeOrg.CreateConnectionResult(req.ConnectionNameOrId))))
                {
                    var code = await app.RunAsync(new[] { "connection", "test", "UAT-RENAMED", "--json" }, svc, runStartupHousekeeping: false);
                    Assert.Equal(ExitCodes.Success, code);
                    var testJson = JObject.Parse(testConsole.StdOut);
                    Assert.True(testJson["Connected"]?.Value<bool>() ?? false);
                    Assert.Equal(fakeOrg.UserId.ToString(), testJson["UserId"]?.ToString());
                }

                // 5. Remove in non-interactive mode without --yes is rejected
                var rmDeniedConsole = new BufferedCliConsole();
                using (var svc = ws.CreateServices(rmDeniedConsole))
                {
                    var code = await app.RunAsync(new[] { "connection", "remove", "UAT-RENAMED", "--non-interactive" }, svc, runStartupHousekeeping: false);
                    Assert.Equal(ExitCodes.InvalidArguments, code);
                }

                // 6. Remove with --yes succeeds
                var rmConsole = new BufferedCliConsole();
                using (var svc = ws.CreateServices(rmConsole))
                {
                    var code = await app.RunAsync(new[] { "connection", "remove", "UAT-RENAMED", "--yes", "--json" }, svc, runStartupHousekeeping: false);
                    Assert.Equal(ExitCodes.Success, code);
                }
            }
        }

        [Fact]
        public async Task OAuthWithoutSecret_DefaultsToInteractiveMfaWithDevAppId_AndUpgradesLegacyEntries()
        {
            using (var ws = new TempXtbWorkspace())
            {
                var app = new CliApplication();

                // 1. Add OAuth connection without password/secret -> sets UseMfa + Dev AppId + RedirectUri
                var addConsole = new BufferedCliConsole();
                using (var svc = ws.CreateServices(addConsole))
                {
                    var code = await app.RunAsync(new[]
                    {
                        "connection", "add",
                        "--name", "OAuthInteractive",
                        "--url", "https://org.crm.dynamics.com",
                        "--auth-type", "OAuth",
                        "--json"
                    }, svc, runStartupHousekeeping: false);
                    Assert.Equal(ExitCodes.Success, code);
                }

                var showConsole = new BufferedCliConsole();
                using (var svc = ws.CreateServices(showConsole))
                {
                    var code = await app.RunAsync(new[] { "connection", "show", "OAuthInteractive", "--json" }, svc, runStartupHousekeeping: false);
                    Assert.Equal(ExitCodes.Success, code);
                    var json = JObject.Parse(showConsole.StdOut);
                    Assert.True(json["UseMfa"]?.Value<bool>() ?? false);
                    Assert.Equal(HeadlessConnectionService.DefaultOAuthDevAppId.ToString(), json["AzureAdAppId"]?.ToString());
                    Assert.Equal(HeadlessConnectionService.DefaultOAuthRedirectUri, json["ReplyUrl"]?.ToString());
                }

                // 2. Simulate pre-fix saved OAuth detail with UseMfa=false and empty AppId -> PrepareConnectionDetailForAuth normalizes it
                var connService = new HeadlessConnectionService(ws.ConnectionsPath);
                var legacyDetail = new McTools.Xrm.Connection.ConnectionDetail(true)
                {
                    ConnectionName = "LegacyOAuth",
                    OriginalUrl = "https://org.crm.dynamics.com",
                    WebApplicationUrl = "https://org.crm.dynamics.com",
                    NewAuthType = Microsoft.Xrm.Tooling.Connector.AuthenticationType.OAuth,
                    UseMfa = false
                };
                HeadlessConnectionService.PrepareConnectionDetailForAuth(legacyDetail);
                Assert.True(legacyDetail.UseMfa);
                Assert.Equal(HeadlessConnectionService.DefaultOAuthDevAppId, legacyDetail.AzureAdAppId);
                Assert.Equal(HeadlessConnectionService.DefaultOAuthRedirectUri, legacyDetail.ReplyUrl);
                Assert.NotNull(legacyDetail.ConnectionId);

                // 3. Ephemeral OAuth URL without secret also configures interactive MFA defaults
                var ephemeral = connService.BuildEphemeralDetail(new ConnectionResolveRequest
                {
                    Url = "https://org.crm.dynamics.com",
                    AuthType = Microsoft.Xrm.Tooling.Connector.AuthenticationType.OAuth
                });
                Assert.True(ephemeral.UseMfa);
                Assert.Equal(HeadlessConnectionService.DefaultOAuthDevAppId, ephemeral.AzureAdAppId);
                Assert.Equal(HeadlessConnectionService.DefaultOAuthRedirectUri, ephemeral.ReplyUrl);
            }
        }

        [Fact]
        public void HeadlessConnectionService_RedactsQuotedSemicolons_StripsSecretsOnNoSave_PreventsOrphanXml_AndRejectsDuplicateRename()
        {
            var raw = @"Url=https://org.crm.dynamics.com;Pwd=""a;b"";Client Secret='c;d';SharedAccessKey=sak123;AccountKey=ak123;Pass=p123;";
            var redacted = HeadlessConnectionService.RedactConnectionString(raw);
            Assert.DoesNotContain("a;b", redacted);
            Assert.DoesNotContain("c;d", redacted);
            Assert.DoesNotContain("sak123", redacted);
            Assert.DoesNotContain("ak123", redacted);
            Assert.DoesNotContain("p123", redacted);
            Assert.Contains("Url=https://org.crm.dynamics.com", redacted);

            using (var ws = new TempXtbWorkspace())
            {
                var svc = new HeadlessConnectionService(ws.ConnectionsPath);

                // Invalid request should fail without leaving an empty ConnectionsList.*.xml on disk.
                Assert.Throws<ArgumentException>(() => svc.AddConnection(new ConnectionCreateRequest
                {
                    Name = "Broken",
                    FileName = "OrphanCheck"
                }));
                Assert.Empty(System.IO.Directory.GetFiles(ws.ConnectionsPath, "*OrphanCheck*"));

                // --no-save-secret with ConnectionString strips sensitive keys from stored XML.
                var noSecret = svc.AddConnection(new ConnectionCreateRequest
                {
                    Name = "NoSecretConn",
                    ConnectionString = "AuthType=ClientSecret;Url=https://dev.crm.dynamics.com;ClientId=00000000-0000-0000-0000-000000000001;ClientSecret=leak-me-not;",
                    SaveSecret = false
                });
                var xml = System.IO.File.ReadAllText(noSecret.FilePath);
                Assert.DoesNotContain("leak-me-not", xml);

                // Duplicate rename is rejected.
                svc.AddConnection(new ConnectionCreateRequest
                {
                    Name = "SecondConn",
                    Url = "https://uat.crm.dynamics.com"
                });
                Assert.Throws<InvalidOperationException>(() => svc.UpdateConnection("NoSecretConn", newName: "secondconn"));

                // Ephemeral request forwards HomeRealmUrl, ReplyUrl, Timeout.
                var eph = svc.BuildEphemeralDetail(new ConnectionResolveRequest
                {
                    Url = "https://org.crm.dynamics.com",
                    HomeRealmUrl = "https://adfs.contoso.com",
                    ReplyUrl = "http://localhost:8080",
                    Timeout = TimeSpan.FromMinutes(7)
                });
                Assert.Equal("https://adfs.contoso.com", eph.HomeRealmUrl);
                Assert.Equal("http://localhost:8080", eph.ReplyUrl);
                Assert.Equal(TimeSpan.FromMinutes(7), eph.Timeout);
            }
        }
    }
}
