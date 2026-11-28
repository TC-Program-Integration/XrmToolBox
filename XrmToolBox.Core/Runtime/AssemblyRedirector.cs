using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Threading;

namespace XrmToolBox.Core.Runtime
{
    /// <summary>
    /// Provides assembly binding redirects and runtime connection optimizations shared by GUI and CLI hosts.
    /// </summary>
    public static class AssemblyRedirector
    {
        private static readonly ConcurrentDictionary<string, byte> RegisteredRedirects =
            new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);

        [ThreadStatic]
        private static System.Collections.Generic.HashSet<string> resolvingAssemblies;

        public static void RedirectAssembly(string shortName)
        {
            if (string.IsNullOrWhiteSpace(shortName) || !RegisteredRedirects.TryAdd(shortName, 0))
            {
                return;
            }

            Assembly loaded;
            try
            {
                loaded = Assembly.Load(shortName);
            }
            catch
            {
                RegisteredRedirects.TryRemove(shortName, out _);
                return;
            }

            var targetAssemblyName = loaded.GetName();
            var targetVersion = targetAssemblyName.Version;
            var targetPublicKeyToken = targetAssemblyName.GetPublicKeyToken();

            AppDomain.CurrentDomain.AssemblyResolve += (sender, args) =>
            {
                var requestedAssembly = new AssemblyName(args.Name);
                if (!string.Equals(requestedAssembly.Name, shortName, StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                var alreadyLoaded = AppDomain.CurrentDomain.GetAssemblies()
                    .FirstOrDefault(a => string.Equals(a.GetName().Name, requestedAssembly.Name, StringComparison.OrdinalIgnoreCase));

                if (alreadyLoaded != null)
                {
                    return alreadyLoaded;
                }

                var active = resolvingAssemblies ?? (resolvingAssemblies = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase));
                if (!active.Add(shortName))
                {
                    return null;
                }

                try
                {
                    requestedAssembly.Version = targetVersion;
                    requestedAssembly.SetPublicKeyToken(targetPublicKeyToken);
                    requestedAssembly.CultureInfo = CultureInfo.InvariantCulture;

                    return Assembly.Load(requestedAssembly);
                }
                finally
                {
                    active.Remove(shortName);
                }
            };
        }

        public static void RegisterStandardRedirects(params string[] additionalAssemblyNames)
        {
            var standard = new[]
            {
                "Newtonsoft.Json",
                "McTools.Xrm.Connection",
                "McTools.Xrm.Connection.WinForms",
                "XrmToolBox",
                "XrmToolBox.Extensibility",
                "XrmToolBox.ToolLibrary",
                "Microsoft.Xrm.Sdk",
                "Microsoft.Xrm.Sdk.Workflow",
                "Microsoft.Crm.Sdk.Proxy",
                "Microsoft.Xrm.Tooling.Connector",
                "Microsoft.Xrm.Tooling.Ui.Styles",
                "Microsoft.Xrm.Tooling.CrmConnectControl",
                "Microsoft.IdentityModel.Clients.ActiveDirectory",
                "WeifenLuo.WinFormsUI.Docking",
                "WeifenLuo.WinFormsUI.Docking.ThemeVS2015",
                "ScintillaNET",
                "Microsoft.Web.WebView2.Core",
                "Microsoft.Web.WebView2.WinForms",
                "Microsoft.Toolkit.Uwp.Notifications",
                "System.Resources.Extensions"
            };

            foreach (var name in standard)
            {
                RedirectAssembly(name);
            }

            if (additionalAssemblyNames != null)
            {
                foreach (var name in additionalAssemblyNames)
                {
                    RedirectAssembly(name);
                }
            }
        }

        /// <summary>
        /// Applies Xrm Tooling connection &amp; thread-pool optimizations.
        /// </summary>
        public static void OptimizeConnectionSettings()
        {
            ServicePointManager.DefaultConnectionLimit = 65000;
            ThreadPool.SetMinThreads(100, 100);
            ServicePointManager.Expect100Continue = false;
            ServicePointManager.UseNagleAlgorithm = false;
        }
    }
}
