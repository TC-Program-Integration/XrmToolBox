using System;
using System.Threading.Tasks;
using XrmToolBox.Cli.Infrastructure;
using Xunit;

namespace XrmToolBox.Cli.Tests
{
    public class CliParserTests
    {
        [Fact]
        public void Parse_SupportsOverridePathBothForms()
        {
            var parsedUnix = CliParser.Parse(new[] { "config", "paths", "--override-path", @"C:\Custom\Xtb" });
            Assert.Equal(@"C:\Custom\Xtb", parsedUnix.Global.OverridePath);
            Assert.Equal(new[] { "config", "paths" }, parsedUnix.Positionals);

            var parsedWin = CliParser.Parse(new[] { @"/overridepath:""C:\Custom\WinXtb""", "plugin", "list" });
            Assert.Equal(@"C:\Custom\WinXtb", parsedWin.Global.OverridePath);
            Assert.Equal(new[] { "plugin", "list" }, parsedWin.Positionals);
        }

        [Fact]
        public void Parse_SupportsJsonCsvFlagsAndNonInteractive()
        {
            var parsed = CliParser.Parse(new[] { "--format", "csv", "-q", "-v", "--non-interactive", "dv", "whoami" });
            Assert.Equal(OutputFormat.Csv, parsed.Global.Format);
            Assert.True(parsed.Global.Quiet);
            Assert.True(parsed.Global.Verbose);
            Assert.True(parsed.Global.NonInteractive);

            var jsonParsed = CliParser.Parse(new[] { "connection", "list", "--json" });
            Assert.Equal(OutputFormat.Json, jsonParsed.Global.Format);
        }

        [Fact]
        public void Parse_InvalidFormat_ThrowsArgumentException()
        {
            Assert.Throws<ArgumentException>(() => CliParser.Parse(new[] { "--format", "yaml", "dv", "whoami" }));
        }

        [Fact]
        public void Parse_SplitsPassthroughArgsAfterDoubleDash()
        {
            var parsed = CliParser.Parse(new[]
            {
                "run", "dyn-tool", "-c", "DEV", "--", "export", "extra", "--out", @"C:\temp\out.csv", "--dry-run"
            });

            Assert.Equal(new[] { "run", "dyn-tool" }, parsed.Positionals);
            Assert.Equal("DEV", parsed.GetOption("c"));
            Assert.Equal(new[] { "export", "extra" }, parsed.PassthroughPositionals);
            Assert.Equal(@"C:\temp\out.csv", parsed.PassthroughOptions["out"]);
            Assert.Equal("true", parsed.PassthroughOptions["dry-run"]);
        }

        [Fact]
        public void Parse_DecodesProtocolUri()
        {
            var uri = "xrmtoolbox:/plugin:%22Sample%20Tool%22%20/connection:%22PROD%22%20/data:%22payload-123%22";
            var parsed = CliParser.Parse(new[] { uri });

            Assert.Equal("Sample Tool", parsed.Global.ProtocolPlugin);
            Assert.Equal("PROD", parsed.Global.ProtocolConnection);
            Assert.Equal("payload-123", parsed.Global.ProtocolData);
        }

        [Fact]
        public async Task RunAsync_VersionAndHelpAndUnknownCommand_ReturnDeterministicCodes()
        {
            var app = new CliApplication();

            var console1 = new BufferedCliConsole();
            using (var services = new CliRuntimeServices(console: console1))
            {
                var code = await app.RunAsync(new[] { "--version" }, services, runStartupHousekeeping: false);
                Assert.Equal(ExitCodes.Success, code);
                Assert.Contains("XrmToolBox.Cli", console1.StdOut);
            }

            var console2 = new BufferedCliConsole();
            using (var services = new CliRuntimeServices(console: console2))
            {
                var code = await app.RunAsync(new[] { "--help" }, services, runStartupHousekeeping: false);
                Assert.Equal(ExitCodes.Success, code);
                Assert.Contains("Commands:", console2.StdOut);
            }

            var console3 = new BufferedCliConsole();
            using (var services = new CliRuntimeServices(console: console3))
            {
                var code = await app.RunAsync(new[] { "does-not-exist" }, services, runStartupHousekeeping: false);
                Assert.Equal(ExitCodes.InvalidArguments, code);
            }
        }

        [Fact]
        public void Parse_SupportsNoConnectionFlag_PluginShortF_ExtraFlags_AndNegativePassthroughTokens()
        {
            var noConn = CliParser.Parse(new[] { "run", "my-tool", "--no-connection", "subcmd" });
            Assert.True(noConn.HasFlag("no-connection"));
            Assert.Equal(new[] { "run", "my-tool", "subcmd" }, noConn.Positionals);

            var shortFile = CliParser.Parse(new[] { "run", "org-chart", "preview", "-f", @"C:\temp\chart.csv", "--json" });
            Assert.Equal(OutputFormat.Json, shortFile.Global.Format);
            Assert.Equal(@"C:\temp\chart.csv", shortFile.GetOption("f"));

            var dataverseFmt = CliParser.Parse(new[] { "dataverse", "query", "-f", "csv" });
            Assert.Equal(OutputFormat.Csv, dataverseFmt.Global.Format);
            Assert.Throws<ArgumentException>(() => CliParser.Parse(new[] { "dataverse", "query", "-f", "xml" }));

            var passthrough = CliParser.Parse(new[] { "run", "my-tool", "--", "-5", "-n=3", "--key=first", "--key=second" });
            Assert.Equal(new[] { "-5" }, passthrough.PassthroughPositionals);
            Assert.Equal("3", passthrough.PassthroughOptions["n"]);
            Assert.Equal("second", passthrough.PassthroughOptions["key"]);

            var pluginFlags = CliParser.Parse(
                new[] { "run", "org-chart", "--only-empty", "preview" },
                new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase) { "only-empty" });
            Assert.True(pluginFlags.HasFlag("only-empty"));
            Assert.Equal(new[] { "run", "org-chart", "preview" }, pluginFlags.Positionals);
        }
    }
}
