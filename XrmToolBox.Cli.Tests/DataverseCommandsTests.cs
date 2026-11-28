using Microsoft.Crm.Sdk.Messages;
using Newtonsoft.Json.Linq;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using XrmToolBox.Cli.Infrastructure;
using Xunit;

namespace XrmToolBox.Cli.Tests
{
    [Collection("XtbWorkspace")]
    public class DataverseCommandsTests
    {
        [Fact]
        public async Task DataverseWhoAmI_And_QueryAllPages_WorkInJsonAndCsv()
        {
            using (var ws = new TempXtbWorkspace())
            {
                var app = new CliApplication();
                var fakeOrg = new FakeOrganizationService();

                // whoami
                var whoConsole = new BufferedCliConsole();
                using (var svc = ws.CreateServices(
                    whoConsole,
                    connector: (req, step, ct) => System.Threading.Tasks.Task.FromResult(fakeOrg.CreateConnectionResult())))
                {
                    var code = await app.RunAsync(new[] { "dv", "whoami", "--url", "https://fake.crm.dynamics.com", "--json" }, svc, runStartupHousekeeping: false);
                    Assert.Equal(ExitCodes.Success, code);
                    var json = JObject.Parse(whoConsole.StdOut);
                    Assert.Equal(fakeOrg.UserId.ToString(), json["UserId"]?.ToString());
                    Assert.Equal(fakeOrg.OrganizationId.ToString(), json["OrganizationId"]?.ToString());
                }

                // query with FetchXML paging (--all-pages) -> 2 records on page 1 + 1 record on page 2 = 3
                var queryConsole = new BufferedCliConsole();
                using (var svc = ws.CreateServices(
                    queryConsole,
                    connector: (req, step, ct) => System.Threading.Tasks.Task.FromResult(fakeOrg.CreateConnectionResult())))
                {
                    var code = await app.RunAsync(new[]
                    {
                        "dataverse", "query",
                        "--url", "https://fake.crm.dynamics.com",
                        "--fetchxml", "<fetch count='2'><entity name='account'><attribute name='name'/></entity></fetch>",
                        "--all-pages",
                        "--json"
                    }, svc, runStartupHousekeeping: false);

                    Assert.Equal(ExitCodes.Success, code);
                    var rows = JArray.Parse(queryConsole.StdOut);
                    Assert.Equal(3, rows.Count);
                    Assert.Equal("Contoso Ltd", rows[0]["name"]?.ToString());
                    Assert.Equal(1, rows[0]["industrycode"]?.Value<int>());
                    Assert.Equal("Accounting", rows[0]["industrycode@FormattedValue"]?.ToString());
                    Assert.Equal(1250000.50m, rows[0]["revenue"]?.Value<decimal>());
                    Assert.Equal("Grace Hopper", rows[0]["owner.fullname"]?.ToString());
                    Assert.Equal("Tailspin Toys", rows[2]["name"]?.ToString());
                }

                // query from --file with CSV format
                var fetchFile = Path.Combine(ws.RootPath, "accounts.xml");
                File.WriteAllText(fetchFile, "<fetch><entity name='account'><attribute name='name'/></entity></fetch>");
                var csvConsole = new BufferedCliConsole();
                using (var svc = ws.CreateServices(
                    csvConsole,
                    connector: (req, step, ct) => System.Threading.Tasks.Task.FromResult(fakeOrg.CreateConnectionResult())))
                {
                    var code = await app.RunAsync(new[]
                    {
                        "dv", "query",
                        "--url", "https://fake.crm.dynamics.com",
                        "--file", fetchFile,
                        "--format", "csv"
                    }, svc, runStartupHousekeeping: false);

                    Assert.Equal(ExitCodes.Success, code);
                    Assert.Contains("Id,industrycode,name,", csvConsole.StdOut);
                    Assert.Contains("Contoso Ltd", csvConsole.StdOut);
                }
            }
        }

        [Fact]
        public async Task DataverseMetadata_SolutionExportImport_And_Publish_Work()
        {
            using (var ws = new TempXtbWorkspace())
            {
                var app = new CliApplication();
                var fakeOrg = new FakeOrganizationService();

                // entities --custom-only
                var entitiesConsole = new BufferedCliConsole();
                using (var svc = ws.CreateServices(
                    entitiesConsole,
                    connector: (req, step, ct) => System.Threading.Tasks.Task.FromResult(fakeOrg.CreateConnectionResult())))
                {
                    var code = await app.RunAsync(new[] { "dv", "entities", "--url", "https://fake.crm.dynamics.com", "--custom-only", "--json" }, svc, runStartupHousekeeping: false);
                    Assert.Equal(ExitCodes.Success, code);
                    var arr = JArray.Parse(entitiesConsole.StdOut);
                    Assert.Single(arr);
                    Assert.Equal("new_invoice", arr[0]["LogicalName"]?.ToString());
                }

                // entity account --json
                var entityConsole = new BufferedCliConsole();
                using (var svc = ws.CreateServices(
                    entityConsole,
                    connector: (req, step, ct) => System.Threading.Tasks.Task.FromResult(fakeOrg.CreateConnectionResult())))
                {
                    var code = await app.RunAsync(new[] { "dv", "entity", "account", "--url", "https://fake.crm.dynamics.com", "--json" }, svc, runStartupHousekeeping: false);
                    Assert.Equal(ExitCodes.Success, code);
                    var obj = JObject.Parse(entityConsole.StdOut);
                    Assert.Equal("account", obj["LogicalName"]?.ToString());
                    Assert.Equal(2, ((JArray)obj["Attributes"]).Count);
                }

                // solution list --unmanaged
                var solListConsole = new BufferedCliConsole();
                using (var svc = ws.CreateServices(
                    solListConsole,
                    connector: (req, step, ct) => System.Threading.Tasks.Task.FromResult(fakeOrg.CreateConnectionResult())))
                {
                    var code = await app.RunAsync(new[] { "dv", "solution", "list", "--unmanaged", "--url", "https://fake.crm.dynamics.com", "--json" }, svc, runStartupHousekeeping: false);
                    Assert.Equal(ExitCodes.Success, code);
                    var sols = JArray.Parse(solListConsole.StdOut);
                    Assert.Single(sols);
                    Assert.Equal("Active", sols[0]["UniqueName"]?.ToString());
                }

                // solution export + import
                var exportedZip = Path.Combine(ws.RootPath, "ContosoCore_managed.zip");
                var exportConsole = new BufferedCliConsole();
                using (var svc = ws.CreateServices(
                    exportConsole,
                    connector: (req, step, ct) => System.Threading.Tasks.Task.FromResult(fakeOrg.CreateConnectionResult())))
                {
                    var code = await app.RunAsync(new[]
                    {
                        "dv", "solution", "export",
                        "--name", "ContosoCore",
                        "--output", exportedZip,
                        "--managed",
                        "--url", "https://fake.crm.dynamics.com",
                        "--json"
                    }, svc, runStartupHousekeeping: false);
                    Assert.Equal(ExitCodes.Success, code);
                    Assert.True(File.Exists(exportedZip));
                    Assert.Equal(fakeOrg.ExportedSolutionBytes, File.ReadAllBytes(exportedZip));
                }

                fakeOrg.ExecutedRequests.Clear();
                var importConsole = new BufferedCliConsole();
                using (var svc = ws.CreateServices(
                    importConsole,
                    connector: (req, step, ct) => System.Threading.Tasks.Task.FromResult(fakeOrg.CreateConnectionResult())))
                {
                    var code = await app.RunAsync(new[]
                    {
                        "dv", "solution", "import",
                        "--file", exportedZip,
                        "--overwrite",
                        "--publish",
                        "--url", "https://fake.crm.dynamics.com",
                        "--json"
                    }, svc, runStartupHousekeeping: false);
                    Assert.Equal(ExitCodes.Success, code);
                    Assert.Contains(fakeOrg.ExecutedRequests, r => r is ImportSolutionRequest);
                    Assert.Contains(fakeOrg.ExecutedRequests, r => r is PublishAllXmlRequest);
                }

                // publish --entity account
                fakeOrg.ExecutedRequests.Clear();
                var pubConsole = new BufferedCliConsole();
                using (var svc = ws.CreateServices(
                    pubConsole,
                    connector: (req, step, ct) => System.Threading.Tasks.Task.FromResult(fakeOrg.CreateConnectionResult())))
                {
                    var code = await app.RunAsync(new[]
                    {
                        "dv", "publish",
                        "--entity", "account",
                        "--url", "https://fake.crm.dynamics.com",
                        "--json"
                    }, svc, runStartupHousekeeping: false);
                    Assert.Equal(ExitCodes.Success, code);
                    var pubReq = fakeOrg.ExecutedRequests.OfType<PublishXmlRequest>().Single();
                    Assert.Contains("<entity>account</entity>", pubReq.ParameterXml);
                }
            }
        }

        [Fact]
        public async Task DataverseSolutionImportAsync_PollsUntilSuccessAndHandlesFailure()
        {
            using (var ws = new TempXtbWorkspace())
            {
                var app = new CliApplication();
                var fakeOrg = new FakeOrganizationService();
                var zipPath = Path.Combine(ws.RootPath, "TestSol.zip");
                File.WriteAllBytes(zipPath, Encoding.UTF8.GetBytes("FAKE-ZIP"));

                fakeOrg.AsyncOperationResponses.Enqueue((0, 0, "Waiting"));
                fakeOrg.AsyncOperationResponses.Enqueue((2, 20, "In Progress"));
                fakeOrg.AsyncOperationResponses.Enqueue((3, 30, "Completed"));

                var okConsole = new BufferedCliConsole();
                using (var svc = ws.CreateServices(
                    okConsole,
                    connector: (req, step, ct) => System.Threading.Tasks.Task.FromResult(fakeOrg.CreateConnectionResult())))
                {
                    svc.AsyncOperationPollIntervalMs = 1;
                    var code = await app.RunAsync(new[]
                    {
                        "dv", "solution", "import",
                        "--file", zipPath,
                        "--overwrite",
                        "--publish",
                        "--async",
                        "--url", "https://fake.crm.dynamics.com",
                        "--json"
                    }, svc, runStartupHousekeeping: false);

                    Assert.Equal(ExitCodes.Success, code);
                    var json = JObject.Parse(okConsole.StdOut);
                    Assert.True(json["Async"]?.Value<bool>() ?? false);
                    Assert.NotNull(json["AsyncJobId"]?.ToString());
                    Assert.Contains(fakeOrg.ExecutedRequests, r => r is Microsoft.Xrm.Sdk.Messages.ExecuteAsyncRequest);
                    Assert.Contains(fakeOrg.ExecutedRequests, r => r is PublishAllXmlRequest);
                }

                // Async job failure returns GeneralError and surfaces friendlymessage
                fakeOrg.ExecutedRequests.Clear();
                fakeOrg.AsyncOperationResponses.Enqueue((3, 31, "Missing dependency"));
                var failConsole = new BufferedCliConsole();
                using (var svc = ws.CreateServices(
                    failConsole,
                    connector: (req, step, ct) => System.Threading.Tasks.Task.FromResult(fakeOrg.CreateConnectionResult())))
                {
                    svc.AsyncOperationPollIntervalMs = 1;
                    var code = await app.RunAsync(new[]
                    {
                        "dv", "solution", "import",
                        "--file", zipPath,
                        "--async",
                        "--url", "https://fake.crm.dynamics.com"
                    }, svc, runStartupHousekeeping: false);

                    Assert.Equal(ExitCodes.GeneralError, code);
                    Assert.Contains("Missing dependency", failConsole.StdErr);
                }
            }
        }
    }
}
