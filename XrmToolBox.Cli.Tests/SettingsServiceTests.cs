using Newtonsoft.Json.Linq;
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Xml.Linq;
using XrmToolBox.Cli.Infrastructure;
using XrmToolBox.Core.Configuration;
using XrmToolBox.Extensibility;
using Xunit;

namespace XrmToolBox.Cli.Tests
{
    [Collection("XtbWorkspace")]
    public class SettingsServiceTests
    {
        [Fact]
        public void SetValue_UpdatesSettingWhilePreservingGuiElements()
        {
            using (var ws = new TempXtbWorkspace())
            {
                var service = new XrmToolBoxSettingsService();
                Directory.CreateDirectory(Path.GetDirectoryName(service.SettingsFilePath));

                File.WriteAllText(service.SettingsFilePath, @"<?xml version=""1.0"" encoding=""utf-8""?>
<Options xmlns:xsd=""http://www.w3.org/2001/XMLSchema"" xmlns:xsi=""http://www.w3.org/2001/XMLSchema-instance"">
  <ReuseConnections>false</ReuseConnections>
  <LogLevel>Warning</LogLevel>
  <FormSize>
    <Size>
      <Width>1280</Width>
      <Height>800</Height>
    </Size>
    <IsMaximized>true</IsMaximized>
  </FormSize>
  <Theme>Blue theme</Theme>
  <PluginsListDocking>DockLeft</PluginsListDocking>
</Options>");

                service.SetValue("ReuseConnections", "true");
                service.SetValue("loglevel", "Verbose");

                var reloaded = service.Load();
                Assert.True(reloaded.ReuseConnections);
                Assert.Equal(LogManager.Level.Verbose, reloaded.LogLevel);

                var doc = XDocument.Load(service.SettingsFilePath);
                Assert.Equal("1280", doc.Root.Element("FormSize")?.Element("Size")?.Element("Width")?.Value);
                Assert.Equal("Blue theme", doc.Root.Element("Theme")?.Value);
                Assert.Equal("DockLeft", doc.Root.Element("PluginsListDocking")?.Value);
            }
        }

        [Fact]
        public void SetValue_InvalidValue_ThrowsArgumentException()
        {
            using (var ws = new TempXtbWorkspace())
            {
                var service = new XrmToolBoxSettingsService();
                Assert.Throws<ArgumentException>(() => service.SetValue("MostRatedMinNumberOfVotes", "not-an-int"));
                Assert.Throws<ArgumentException>(() => service.SetValue("ReuseConnections", "maybe"));
                Assert.Throws<ArgumentException>(() => service.SetValue("UnknownSettingKey", "123"));
            }
        }

        [Fact]
        public async Task ConfigAndLogsCliCommands_WorkEndToEnd()
        {
            using (var ws = new TempXtbWorkspace())
            {
                var app = new CliApplication();

                // config paths --json
                var pathsConsole = new BufferedCliConsole();
                using (var svc = ws.CreateServices(pathsConsole))
                {
                    var code = await app.RunAsync(new[] { "config", "paths", "--override-path", ws.RootPath, "--json" }, svc, runStartupHousekeeping: false);
                    Assert.Equal(ExitCodes.Success, code);
                    var json = JObject.Parse(pathsConsole.StdOut);
                    Assert.Equal(ws.RootPath, json["XrmToolBoxPath"]?.ToString());
                    Assert.Equal(ws.PluginsPath, json["PluginsPath"]?.ToString());
                }

                // config set & get
                var setConsole = new BufferedCliConsole();
                using (var svc = ws.CreateServices(setConsole))
                {
                    var code = await app.RunAsync(new[] { "config", "set", "LogRetentionInDays", "14", "--json" }, svc, runStartupHousekeeping: false);
                    Assert.Equal(ExitCodes.Success, code);
                }

                var getConsole = new BufferedCliConsole();
                using (var svc = ws.CreateServices(getConsole))
                {
                    var code = await app.RunAsync(new[] { "config", "get", "LogRetentionInDays", "--json" }, svc, runStartupHousekeeping: false);
                    Assert.Equal(ExitCodes.Success, code);
                    var json = JObject.Parse(getConsole.StdOut);
                    Assert.Equal("14", json["LogRetentionInDays"]?.ToString());
                }

                // logs list, tail, clean
                var logRecent = Path.Combine(ws.LogsPath, "Recent.log");
                var logOld = Path.Combine(ws.LogsPath, "Old.log");
                File.WriteAllLines(logRecent, new[] { "line 1", "line 2", "line 3" });
                File.WriteAllLines(logOld, new[] { "stale line" });
                File.SetLastWriteTimeUtc(logOld, DateTime.UtcNow.AddDays(-30));

                var listConsole = new BufferedCliConsole();
                using (var svc = ws.CreateServices(listConsole))
                {
                    var code = await app.RunAsync(new[] { "logs", "list", "--json" }, svc, runStartupHousekeeping: false);
                    Assert.Equal(ExitCodes.Success, code);
                    var arr = JArray.Parse(listConsole.StdOut);
                    Assert.Equal(2, arr.Count);
                }

                var tailConsole = new BufferedCliConsole();
                using (var svc = ws.CreateServices(tailConsole))
                {
                    var code = await app.RunAsync(new[] { "logs", "tail", "Recent", "--lines", "2", "--json" }, svc, runStartupHousekeeping: false);
                    Assert.Equal(ExitCodes.Success, code);
                    var obj = JObject.Parse(tailConsole.StdOut);
                    Assert.Equal(new[] { "line 2", "line 3" }, obj["Lines"].ToObject<string[]>());
                }

                var cleanConsole = new BufferedCliConsole();
                using (var svc = ws.CreateServices(cleanConsole))
                {
                    var code = await app.RunAsync(new[] { "logs", "clean", "--days", "7", "--json" }, svc, runStartupHousekeeping: false);
                    Assert.Equal(ExitCodes.Success, code);
                    Assert.False(File.Exists(logOld));
                    Assert.True(File.Exists(logRecent));
                }
            }
        }

        [Fact]
        public void MostRecentlyUsedService_WritesDesktopSchemaAndHonorsLimits()
        {
            using (var ws = new TempXtbWorkspace())
            {
                var settings = new XrmToolBoxSettingsService();
                settings.SetValue("MruItemsToDisplay", "2");
                settings.SetValue("DoNotRememberPluginsWithoutConnection", "true");

                var mru = new XrmToolBox.Core.Configuration.MostRecentlyUsedService(settings);

                // Connectionless execution skipped when DoNotRememberPluginsWithoutConnection=true
                mru.RecordUsage("Connectionless Tool", null);
                Assert.False(File.Exists(mru.MruFilePath));

                var conn1 = new McTools.Xrm.Connection.ConnectionDetail { ConnectionId = Guid.NewGuid(), ConnectionName = "DEV" };
                var conn2 = new McTools.Xrm.Connection.ConnectionDetail { ConnectionId = Guid.NewGuid(), ConnectionName = "UAT" };
                var conn3 = new McTools.Xrm.Connection.ConnectionDetail { ConnectionId = Guid.NewGuid(), ConnectionName = "PROD" };

                mru.RecordUsage("Tool One", conn1, "Default");
                System.Threading.Thread.Sleep(15);
                mru.RecordUsage("Tool Two", conn2, "Default");
                System.Threading.Thread.Sleep(15);
                mru.RecordUsage("Tool Three", conn3, "Default");

                var loaded = mru.Load();
                Assert.Equal(2, loaded.Count);
                Assert.Contains(loaded, i => i.PluginName == "Tool Two");
                Assert.Contains(loaded, i => i.PluginName == "Tool Three");

                var doc = XDocument.Load(mru.MruFilePath);
                Assert.Equal("ArrayOfMostRecentlyUsedItem", doc.Root.Name.LocalName);
                Assert.Equal(2, doc.Root.Elements("MostRecentlyUsedItem").Count());
            }
        }
    }
}
