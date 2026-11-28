using McTools.Xrm.Connection;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using XrmToolBox.Core.Configuration;
using XrmToolBox.Core.Connections;
using XrmToolBox.Core.Plugins;
using XrmToolBox.Extensibility;
using XrmToolBox.ToolLibrary.AppCode;

namespace XrmToolBox.Cli.Infrastructure
{
    public class CliRuntimeServices : IDisposable
    {
        public CliRuntimeServices(
            ICliConsole console = null,
            XrmToolBoxSettingsService settingsService = null,
            HeadlessConnectionService connectionService = null,
            PluginCatalogService pluginCatalog = null,
            ItSecurityChecker securityChecker = null,
            Func<CoreSettingsSnapshot, Dictionary<string, string>, ToolLibrary.ToolLibrary> toolLibraryFactory = null,
            Func<ConnectionResolveRequest, Action<string>, CancellationToken, Task<ConnectedOrganizationResult>> connector = null)
        {
            Console = console ?? new SystemCliConsole();
            SettingsService = settingsService ?? new XrmToolBoxSettingsService();
            ConnectionService = connectionService ?? new HeadlessConnectionService();
            PluginCatalog = pluginCatalog ?? new PluginCatalogService();
            SecurityChecker = securityChecker ?? new ItSecurityChecker();
            ToolLibraryFactory = toolLibraryFactory ?? CreateDefaultToolLibrary;
            Connector = connector ?? ConnectWithHeadlessServiceAsync;
        }

        public ICliConsole Console { get; }
        public XrmToolBoxSettingsService SettingsService { get; }
        public HeadlessConnectionService ConnectionService { get; }
        public PluginCatalogService PluginCatalog { get; }
        public ItSecurityChecker SecurityChecker { get; }
        public Func<CoreSettingsSnapshot, Dictionary<string, string>, ToolLibrary.ToolLibrary> ToolLibraryFactory { get; }
        public Func<ConnectionResolveRequest, Action<string>, CancellationToken, Task<ConnectedOrganizationResult>> Connector { get; }
        public int AsyncOperationPollIntervalMs { get; set; } = 2000;

        public ToolLibrary.ToolLibrary CreateToolLibrary(bool checkConnectivityOnInit = false)
        {
            var snapshot = SettingsService.Load();
            SecurityChecker.LoadRepositories();
            return ToolLibraryFactory(snapshot, new Dictionary<string, string>(SecurityChecker.Repositories));
        }

        private static ToolLibrary.ToolLibrary CreateDefaultToolLibrary(CoreSettingsSnapshot snapshot, Dictionary<string, string> repositories)
        {
            var interaction = new HeadlessToolLibraryInteraction(typeof(CliRuntimeServices).Assembly.GetName().Version);
            return new ToolLibrary.ToolLibrary(snapshot.ToToolLibrarySettings(), repositories, interaction, checkConnectivityOnInit: false);
        }

        private Task<ConnectedOrganizationResult> ConnectWithHeadlessServiceAsync(
            ConnectionResolveRequest request,
            Action<string> onStepChanged,
            CancellationToken ct)
        {
            var snapshot = SettingsService.Load();
            return ConnectionService.ConnectAsync(request, onStepChanged, snapshot.ReuseConnections, ct);
        }

        public void Dispose()
        {
            PluginCatalog?.Dispose();
        }
    }
}
