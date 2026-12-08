using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.Composition;
using System.ComponentModel.Composition.Hosting;
using System.ComponentModel.Composition.Primitives;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using XrmToolBox.Core.Runtime;
using XrmToolBox.Extensibility;
using XrmToolBox.Extensibility.Interfaces;
using XrmToolBox.Extensibility.Manifest;

namespace XrmToolBox.Core.Plugins
{
    public class CliPluginRegistration
    {
        public CliPluginRegistration(
            IXrmToolBoxCliPlugin cliPlugin,
            Lazy<IXrmToolBoxPlugin, IPluginMetadataExt> pluginMetadata = null,
            string displayName = null,
            string pluginType = null,
            string assemblyFilename = null)
        {
            CliPlugin = cliPlugin ?? throw new ArgumentNullException(nameof(cliPlugin));
            PluginMetadata = pluginMetadata;
            DisplayName = displayName ?? pluginMetadata?.Metadata.Name ?? cliPlugin.CliCommandName;
            PluginType = pluginType ?? pluginMetadata?.Metadata.PluginType ?? cliPlugin.GetType().FullName;
            AssemblyFilename = assemblyFilename ?? pluginMetadata?.Metadata.AssemblyFilename ?? cliPlugin.GetType().Assembly.Location;
        }

        public IXrmToolBoxCliPlugin CliPlugin { get; }
        public Lazy<IXrmToolBoxPlugin, IPluginMetadataExt> PluginMetadata { get; }
        public string DisplayName { get; }
        public string PluginType { get; }
        public string AssemblyFilename { get; }
        public bool SupportsInteractive => CliPlugin is IXrmToolBoxInteractiveCliPlugin;
    }

    /// <summary>
    /// Headless MEF + Manifest plugin discovery and resolution service shared by CLI and GUI.
    /// </summary>
    public class PluginCatalogService : MarshalByRefObject, IDisposable
    {
        [ThreadStatic]
        private static HashSet<string> resolvingPluginAssemblies;

        private readonly object syncLock = new object();
        private Dictionary<string, string> assemblyTypesByPath;
        private CompositionContainer container;
        private DirectoryCatalog directoryCatalog;
        private FileSystemWatcher watcher;
        private bool resolveRegistered;
        private bool initialized;

        public event EventHandler PluginsListUpdated;

        public string PluginsDirectory { get; private set; }

        public bool IsWatchingForNewPlugins { get; set; }

        public Manifest Manifest { get; set; }

        [Obsolete("Use PluginsExt instead.")]
        [ImportMany(AllowRecomposition = true)]
        public IEnumerable<Lazy<IXrmToolBoxPlugin, IPluginMetadata>> Plugins { get; set; }

        [ImportMany(AllowRecomposition = true)]
        public IEnumerable<Lazy<IXrmToolBoxCliPlugin>> StandaloneCliPlugins { get; set; }

        public IReadOnlyCollection<Lazy<IXrmToolBoxPlugin, IPluginMetadataExt>> PluginsExt { get; set; }
            = Array.Empty<Lazy<IXrmToolBoxPlugin, IPluginMetadataExt>>();

#pragma warning disable CS0618
        public IEnumerable<Lazy<IXrmToolBoxPlugin, IPluginMetadata>> ValidatedPlugins =>
            Plugins?.Where(p => !ValidationErrors.ContainsKey(p.Metadata.Name))
            ?? Enumerable.Empty<Lazy<IXrmToolBoxPlugin, IPluginMetadata>>();
#pragma warning restore CS0618

        public IEnumerable<Lazy<IXrmToolBoxPlugin, IPluginMetadataExt>> ValidatedPluginsExt =>
            PluginsExt?.Where(p => !ValidationErrors.ContainsKey(p.Metadata.Name))
            ?? Enumerable.Empty<Lazy<IXrmToolBoxPlugin, IPluginMetadataExt>>();

        public Dictionary<string, string> ValidationErrors { get; set; } = new Dictionary<string, string>();

        public void Initialize(bool watchForChanges = false, ISynchronizeInvoke synchronizingObject = null, string pluginsPathOverride = null)
        {
            PluginsDirectory = pluginsPathOverride ?? Paths.PluginsPath;
            ValidationErrors = new Dictionary<string, string>();

            if (!Directory.Exists(PluginsDirectory))
            {
                Directory.CreateDirectory(PluginsDirectory);
            }

            if (!resolveRegistered)
            {
                AppDomain.CurrentDomain.AssemblyResolve += LookupAssembly;
                resolveRegistered = true;
            }

            if (watchForChanges && watcher == null)
            {
                watcher = new FileSystemWatcher(PluginsDirectory)
                {
                    EnableRaisingEvents = true,
                    Filter = "*.dll",
                    NotifyFilter = NotifyFilters.FileName,
                    SynchronizingObject = synchronizingObject
                };
                watcher.Created += Watcher_EventRaised;
            }

            Parallel.ForEach(Directory.EnumerateFiles(PluginsDirectory, "*.dll"), f =>
            {
                try { File.ReadAllBytes(f); } catch { }
            });

            directoryCatalog = new DirectoryCatalog(PluginsDirectory);
            var catalog = new AggregateCatalog();
            catalog.Catalogs.Add(directoryCatalog);
            container = new CompositionContainer(catalog, isThreadSafe: true);

            initialized = true;
            RescanIfRequired(forceFullScan: false);
        }

        public void Recompose(bool forceFullScan = false)
        {
            if (!initialized)
            {
                Initialize();
                return;
            }

            RescanIfRequired(forceFullScan);
        }

        /// <summary>
        /// Scans PluginsDirectory inside a disposable child AppDomain and writes manifest.json
        /// without mapping or locking scanned plugin DLLs in the host AppDomain.
        /// </summary>
        public void RecomposeIsolated(bool forceFullScan = true)
        {
            if (string.IsNullOrEmpty(PluginsDirectory))
            {
                PluginsDirectory = Paths.PluginsPath;
            }

            if (!Directory.Exists(PluginsDirectory))
            {
                Directory.CreateDirectory(PluginsDirectory);
            }

            if (!resolveRegistered)
            {
                AppDomain.CurrentDomain.AssemblyResolve += LookupAssembly;
                resolveRegistered = true;
            }

            if (!forceFullScan && Manifest == null)
            {
                Manifest = ManifestLoader.LoadDefaultManifest();
            }

            if (!forceFullScan && !NeedsDiskRescan(Manifest, PluginsDirectory))
            {
                ValidationErrors = new Dictionary<string, string>();
                PluginsExt = ManifestLoader.LoadPlugins(Manifest);
#pragma warning disable CS0618
                Plugins = ManifestLoader.LoadPlugins<IPluginMetadata>(Manifest);
#pragma warning restore CS0618
                initialized = true;
                return;
            }

            ValidationErrors = new Dictionary<string, string>();
            var setup = new AppDomainSetup
            {
                ApplicationBase = AppDomain.CurrentDomain.BaseDirectory,
                PrivateBinPath = AppDomain.CurrentDomain.SetupInformation.PrivateBinPath,
                ConfigurationFile = AppDomain.CurrentDomain.SetupInformation.ConfigurationFile
            };

            var childDomain = AppDomain.CreateDomain($"XtbMefScan_{Guid.NewGuid():N}", null, setup);
            try
            {
                var scannerType = typeof(IsolatedMefScanner);
                var scanner = (IsolatedMefScanner)childDomain.CreateInstanceAndUnwrap(
                    scannerType.Assembly.FullName,
                    scannerType.FullName);

                var pairs = (string[][])scanner.ScanAndSaveRaw(Paths.XrmToolBoxPath, PluginsDirectory);
                if (pairs != null)
                {
                    foreach (var pair in pairs)
                    {
                        if (pair != null && pair.Length == 2)
                        {
                            ValidationErrors[pair[0]] = pair[1];
                        }
                    }
                }
            }
            finally
            {
                AppDomain.Unload(childDomain);
            }

            var manifestPath = Path.Combine(PluginsDirectory, ManifestLoader.ManifestFilename);
            Manifest = File.Exists(manifestPath)
                ? Newtonsoft.Json.JsonConvert.DeserializeObject<Manifest>(File.ReadAllText(manifestPath))
                : ManifestLoader.CreateEmptyManifest();

            PluginsExt = ManifestLoader.LoadPlugins(Manifest);
#pragma warning disable CS0618
            Plugins = ManifestLoader.LoadPlugins<IPluginMetadata>(Manifest);
#pragma warning restore CS0618
            initialized = true;
            ValidatePluginsCore(clearExisting: false);
        }

        private static bool NeedsDiskRescan(Manifest manifest, string pluginsDir)
        {
            if (manifest == null || manifest.CliMetadataVersion < Manifest.CurrentCliMetadataVersion)
            {
                return true;
            }

            var scannedFiles = manifest.ScannedAssemblies ?? Array.Empty<AssemblyInfo>();
            var scannedByPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in scannedFiles)
            {
                if (!string.IsNullOrEmpty(s?.Name))
                {
                    scannedByPath[s.Name] = s.Version ?? string.Empty;
                }
            }

            if (!Directory.Exists(pluginsDir))
            {
                return scannedByPath.Count > 0;
            }

            var managedCount = 0;
            foreach (var file in Directory.EnumerateFiles(pluginsDir, "*.dll"))
            {
                string loadedVersion;
                try
                {
                    loadedVersion = AssemblyName.GetAssemblyName(file).Version.ToString();
                }
                catch
                {
                    // Native or unreadable DLL (skipped cleanly just as DirectoryCatalog skips it)
                    continue;
                }

                managedCount++;
                if (!scannedByPath.TryGetValue(file, out var scannedVersion) ||
                    !string.Equals(loadedVersion, scannedVersion, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return managedCount != scannedByPath.Count;
        }

        [Serializable]
        private sealed class IsolatedScanResult
        {
            public Dictionary<string, string> ValidationErrors { get; set; } = new Dictionary<string, string>();
        }

        [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
        public sealed class IsolatedMefScanner : MarshalByRefObject
        {
            [ThreadStatic]
            private static HashSet<string> resolvingAssemblies;

            [Obsolete]
            [ImportMany(AllowRecomposition = true)]
            public IEnumerable<Lazy<IXrmToolBoxPlugin, IPluginMetadata>> Plugins { get; set; }

            private sealed class SingleCatalogCollector
            {
                [Obsolete]
                [ImportMany(AllowRecomposition = true)]
                public IEnumerable<Lazy<IXrmToolBoxPlugin, IPluginMetadata>> Plugins { get; set; }
            }

            public object ScanAndSaveRaw(string rootPath, string pluginsDir)
            {
                var result = new IsolatedScanResult();
                try
                {
                    ScanAndSave(rootPath, pluginsDir, result);
                }
                catch (Exception ex)
                {
                    AddValidationError(result, "PluginCatalogScan", FormatExceptionMessage(ex));
                }

                return result.ValidationErrors.Select(kvp => new[] { kvp.Key, kvp.Value }).ToArray();
            }

            private void ScanAndSave(string rootPath, string pluginsDir, IsolatedScanResult result)
            {
                if (!string.IsNullOrEmpty(rootPath))
                {
                    Paths.OverrideRootPath(rootPath);
                }

                AssemblyRedirector.RegisterStandardRedirects();

                var resolveCache = BuildSubfolderAssemblyMap(pluginsDir);
                ResolveEventHandler resolver = (sender, args) =>
                {
                    var requested = new AssemblyName(args.Name);
                    if (requested.Name != null && requested.Name.EndsWith(".resources", StringComparison.OrdinalIgnoreCase))
                    {
                        return null;
                    }

                    if (!resolveCache.TryGetValue(args.Name, out var path))
                    {
                        return null;
                    }

                    var active = resolvingAssemblies ?? (resolvingAssemblies = new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                    if (!active.Add(args.Name))
                    {
                        return null;
                    }

                    try
                    {
                        return Assembly.LoadFrom(path);
                    }
                    finally
                    {
                        active.Remove(args.Name);
                    }
                };

                var validCatalogs = new List<(string FilePath, string AssemblyKey, AssemblyCatalog Catalog)>();
                var scannedFiles = new List<string>();
                var disposables = new List<IDisposable>();

                AppDomain.CurrentDomain.AssemblyResolve += resolver;
                try
                {
                    foreach (var file in Directory.GetFiles(pluginsDir, "*.dll"))
                    {
                        AssemblyName asmName;
                        try
                        {
                            asmName = AssemblyName.GetAssemblyName(file);
                        }
                        catch (BadImageFormatException)
                        {
                            // Native or unreadable DLL (skipped cleanly just as DirectoryCatalog skips it)
                            continue;
                        }
                        catch (Exception ex)
                        {
                            AddValidationError(result, Path.GetFileName(file), FormatExceptionMessage(ex));
                            continue;
                        }

                        var assemblyKey = !string.IsNullOrWhiteSpace(asmName.FullName)
                            ? asmName.FullName
                            : Path.GetFileName(file);

                        AssemblyCatalog asmCatalog = null;
                        try
                        {
                            asmCatalog = new AssemblyCatalog(file);
                            _ = asmCatalog.Parts.Count();
                            validCatalogs.Add((file, assemblyKey, asmCatalog));
                            scannedFiles.Add(file);
                        }
                        catch (ReflectionTypeLoadException ex)
                        {
                            try { asmCatalog?.Dispose(); } catch { }

                            var messages = (ex.LoaderExceptions ?? Array.Empty<Exception>())
                                .Where(le => le != null && !string.IsNullOrWhiteSpace(le.Message))
                                .Select(le => le.Message)
                                .Distinct()
                                .ToArray();

                            var combined = messages.Length > 0
                                ? string.Join(" | ", messages)
                                : FormatExceptionMessage(ex);

                            AddValidationError(result, assemblyKey, combined);
                        }
                        catch (Exception ex)
                        {
                            try { asmCatalog?.Dispose(); } catch { }
                            AddValidationError(result, assemblyKey, FormatExceptionMessage(ex));
                        }
                    }

                    var pluginsList = new List<Lazy<IXrmToolBoxPlugin, IPluginMetadata>>();
                    if (validCatalogs.Count > 0)
                    {
                        var composedAll = false;
                        AggregateCatalog agg = null;
                        CompositionContainer container = null;
                        try
                        {
                            agg = new AggregateCatalog(validCatalogs.Select(v => v.Catalog));
                            container = new CompositionContainer(agg, isThreadSafe: true);
                            container.ComposeParts(this);
#pragma warning disable CS0612, CS0618
                            if (Plugins != null)
                            {
                                pluginsList.AddRange(Plugins);
                            }
#pragma warning restore CS0612, CS0618
                            disposables.Add(container);
                            disposables.Add(agg);
                            composedAll = true;
                        }
                        catch
                        {
                            try { container?.Dispose(); } catch { }
                            try { agg?.Dispose(); } catch { }
                        }

                        if (!composedAll)
                        {
                            foreach (var item in validCatalogs)
                            {
                                AssemblyCatalog singleCatalog = null;
                                CompositionContainer singleContainer = null;
                                try
                                {
                                    var collector = new SingleCatalogCollector();
                                    singleCatalog = new AssemblyCatalog(item.FilePath);
                                    singleContainer = new CompositionContainer(singleCatalog, isThreadSafe: true);
                                    singleContainer.ComposeParts(collector);
#pragma warning disable CS0612, CS0618
                                    if (collector.Plugins != null)
                                    {
                                        pluginsList.AddRange(collector.Plugins);
                                    }
#pragma warning restore CS0612, CS0618
                                    disposables.Add(singleContainer);
                                    disposables.Add(singleCatalog);
                                }
                                catch (Exception ex)
                                {
                                    try { singleContainer?.Dispose(); } catch { }
                                    try { singleCatalog?.Dispose(); } catch { }
                                    AddValidationError(result, item.AssemblyKey, FormatExceptionMessage(ex));
                                    scannedFiles.Remove(item.FilePath);
                                }
                            }
                        }
                    }

                    var manifest = ManifestLoader.CreateManifest(
                        pluginsList,
                        scannedFiles,
                        onPluginError: (pluginKey, ex) => AddValidationError(result, pluginKey, FormatExceptionMessage(ex)));
                    var manifestPath = Path.Combine(pluginsDir, ManifestLoader.ManifestFilename);
                    File.WriteAllText(manifestPath, Newtonsoft.Json.JsonConvert.SerializeObject(manifest));
                }
                finally
                {
                    foreach (var d in disposables)
                    {
                        try { d?.Dispose(); } catch { }
                    }
                    foreach (var item in validCatalogs)
                    {
                        try { item.Catalog?.Dispose(); } catch { }
                    }
                    AppDomain.CurrentDomain.AssemblyResolve -= resolver;
                }
            }

            private static void AddValidationError(IsolatedScanResult result, string key, string message)
            {
                if (result == null || string.IsNullOrWhiteSpace(message))
                {
                    return;
                }

                var safeKey = string.IsNullOrWhiteSpace(key) ? "unknown" : key;
                if (result.ValidationErrors.TryGetValue(safeKey, out var existing))
                {
                    if (existing.IndexOf(message, StringComparison.Ordinal) < 0)
                    {
                        result.ValidationErrors[safeKey] = existing + " | " + message;
                    }
                }
                else
                {
                    result.ValidationErrors[safeKey] = message;
                }
            }

            private static string FormatExceptionMessage(Exception ex)
            {
                if (ex == null)
                {
                    return string.Empty;
                }

                if (ex is TargetInvocationException tie && tie.InnerException != null)
                {
                    return FormatExceptionMessage(tie.InnerException);
                }

                if (ex is TypeInitializationException typeInit && typeInit.InnerException != null)
                {
                    return FormatExceptionMessage(typeInit.InnerException);
                }

                if (ex is ComposablePartException partEx && partEx.InnerException != null)
                {
                    return FormatExceptionMessage(partEx.InnerException);
                }

                if (ex is AggregateException ae)
                {
                    var parts = ae.Flatten().InnerExceptions
                        .Select(FormatExceptionMessage)
                        .Where(m => !string.IsNullOrWhiteSpace(m))
                        .Distinct()
                        .ToArray();
                    return parts.Length > 0 ? string.Join(" | ", parts) : ae.Message;
                }

                if (ex is CompositionException ce)
                {
                    var parts = (ce.Errors ?? Enumerable.Empty<CompositionError>())
                        .Select(err => err.Exception != null ? FormatExceptionMessage(err.Exception) : err.Description)
                        .Where(m => !string.IsNullOrWhiteSpace(m))
                        .Distinct()
                        .ToArray();
                    return parts.Length > 0 ? string.Join(" | ", parts) : ce.Message;
                }

                if (ex is ReflectionTypeLoadException rtle)
                {
                    var parts = (rtle.LoaderExceptions ?? Array.Empty<Exception>())
                        .Where(le => le != null && !string.IsNullOrWhiteSpace(le.Message))
                        .Select(le => le.Message)
                        .Distinct()
                        .ToArray();
                    return parts.Length > 0 ? string.Join(" | ", parts) : rtle.Message;
                }

                return ex.Message;
            }

            private static Dictionary<string, string> BuildSubfolderAssemblyMap(string root)
            {
                var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (!Directory.Exists(root))
                {
                    return map;
                }

                var rootDir = new DirectoryInfo(root);
                foreach (var sub in rootDir.EnumerateDirectories())
                {
                    foreach (var file in sub.GetFiles("*.dll"))
                    {
                        try
                        {
                            map[AssemblyName.GetAssemblyName(file.FullName).FullName] = file.FullName;
                        }
                        catch { }
                    }
                }

                foreach (var file in rootDir.GetFiles("*.dll"))
                {
                    try
                    {
                        var fullName = AssemblyName.GetAssemblyName(file.FullName).FullName;
                        if (!map.ContainsKey(fullName))
                        {
                            map[fullName] = file.FullName;
                        }
                    }
                    catch { }
                }

                return map;
            }
        }

        public void ValidatePlugins()
        {
            ValidatePluginsCore(clearExisting: true);
        }

        private void ValidatePluginsCore(bool clearExisting)
        {
            if (clearExisting || ValidationErrors == null)
            {
                ValidationErrors = new Dictionary<string, string>();
            }

            if (PluginsExt == null)
            {
                return;
            }

            foreach (var plugin in PluginsExt)
            {
                try
                {
                    _ = plugin.Metadata.Name;
                }
                catch (Exception ex)
                {
                    ValidationErrors[plugin.Metadata?.Name ?? "unknown"] = ex.Message;
                }
            }
        }

        public Lazy<IXrmToolBoxPlugin, IPluginMetadataExt> FindPlugin(string identifier)
        {
            if (string.IsNullOrWhiteSpace(identifier))
            {
                return null;
            }

            if (!initialized)
            {
                Initialize();
            }

            var candidates = ValidatedPluginsExt.ToList();
            if (Guid.TryParse(identifier, out var pluginId) && pluginId != Guid.Empty)
            {
                return candidates.FirstOrDefault(p => p.Metadata.Id == pluginId);
            }

            var exactCli = candidates.FirstOrDefault(p =>
                string.Equals((p.Metadata as PluginMetadata)?.CliCommandName, identifier, StringComparison.OrdinalIgnoreCase));
            if (exactCli != null)
            {
                return exactCli;
            }

            var exactName = candidates.FirstOrDefault(p =>
                string.Equals(p.Metadata.Name, identifier, StringComparison.OrdinalIgnoreCase));
            if (exactName != null)
            {
                return exactName;
            }

            var exactType = candidates.FirstOrDefault(p =>
                string.Equals(p.Metadata.PluginType, identifier, StringComparison.OrdinalIgnoreCase));
            if (exactType != null)
            {
                return exactType;
            }

            var partialMatches = candidates.Where(p =>
                (!string.IsNullOrEmpty((p.Metadata as PluginMetadata)?.CliCommandName) && ((PluginMetadata)p.Metadata).CliCommandName.IndexOf(identifier, StringComparison.OrdinalIgnoreCase) >= 0) ||
                (!string.IsNullOrEmpty(p.Metadata.Name) && p.Metadata.Name.IndexOf(identifier, StringComparison.OrdinalIgnoreCase) >= 0))
                .ToList();

            if (partialMatches.Count == 1)
            {
                return partialMatches[0];
            }

            if (partialMatches.Count > 1)
            {
                var names = string.Join(", ", partialMatches.Select(m => m.Metadata.Name));
                throw new InvalidOperationException($"Plugin identifier '{identifier}' is ambiguous. Matches: {names}");
            }

            return null;
        }

        public IReadOnlyList<CliPluginRegistration> DiscoverCliPlugins(ItSecurityChecker securityChecker = null)
        {
            if (!initialized)
            {
                Initialize();
            }

            if (securityChecker == null)
            {
                securityChecker = new ItSecurityChecker();
                securityChecker.LoadAllowedPlugins();
            }

            var results = new List<CliPluginRegistration>();
            var seenCliTypes = new HashSet<Type>();

            foreach (var plugin in ValidatedPluginsExt)
            {
                if (!securityChecker.IsPluginAllowed(plugin.Metadata.PluginType))
                {
                    continue;
                }

                IXrmToolBoxPlugin instance;
                try
                {
                    instance = plugin.Value;
                }
                catch
                {
                    continue;
                }

                if (CliPluginResolver.TryResolve(instance, out var cliPlugin))
                {
                    seenCliTypes.Add(instance.GetType());
                    results.Add(new CliPluginRegistration(cliPlugin, plugin));
                }
            }

            // Also include standalone [Export(typeof(IXrmToolBoxCliPlugin))] exports if composed
            if (StandaloneCliPlugins == null && container != null)
            {
                try
                {
                    container.ComposeParts(this);
                }
                catch
                {
                    // Best effort standalone export discovery
                }
            }

            if (StandaloneCliPlugins != null)
            {
                foreach (var lazyCli in StandaloneCliPlugins)
                {
                    IXrmToolBoxCliPlugin cliPlugin;
                    try
                    {
                        cliPlugin = lazyCli.Value;
                    }
                    catch
                    {
                        continue;
                    }

                    if (cliPlugin == null || seenCliTypes.Contains(cliPlugin.GetType()))
                    {
                        continue;
                    }

                    if (!securityChecker.IsPluginAllowed(cliPlugin.GetType().FullName))
                    {
                        continue;
                    }

                    seenCliTypes.Add(cliPlugin.GetType());
                    results.Add(new CliPluginRegistration(cliPlugin));
                }
            }

            return results;
        }

        public CliPluginRegistration FindCliPlugin(string identifier, ItSecurityChecker securityChecker = null)
        {
            if (string.IsNullOrWhiteSpace(identifier))
            {
                return null;
            }

            if (!initialized)
            {
                RecomposeIsolated(forceFullScan: false);
            }

            if (securityChecker == null)
            {
                securityChecker = new ItSecurityChecker();
                securityChecker.LoadAllowedPlugins();
            }

            // First resolve via manifest metadata so unrelated plugin DLLs are not loaded into this AppDomain.
            var candidates = ValidatedPluginsExt
                .Where(p => securityChecker.IsPluginAllowed(p.Metadata.PluginType))
                .Where(p => (p.Metadata as PluginMetadata)?.SupportsCli ?? false)
                .ToList();

            if (candidates.Count > 0)
            {
                Lazy<IXrmToolBoxPlugin, IPluginMetadataExt> matched = null;
                if (Guid.TryParse(identifier, out var targetId) && targetId != Guid.Empty)
                {
                    matched = candidates.FirstOrDefault(p => p.Metadata.Id == targetId);
                }

                matched = matched
                    ?? candidates.FirstOrDefault(p => string.Equals(((PluginMetadata)p.Metadata).CliCommandName, identifier, StringComparison.OrdinalIgnoreCase))
                    ?? candidates.FirstOrDefault(p => string.Equals(p.Metadata.Name, identifier, StringComparison.OrdinalIgnoreCase))
                    ?? candidates.FirstOrDefault(p => string.Equals(p.Metadata.PluginType, identifier, StringComparison.OrdinalIgnoreCase));

                if (matched == null)
                {
                    var partialMeta = candidates.Where(p =>
                        (!string.IsNullOrEmpty(((PluginMetadata)p.Metadata).CliCommandName) &&
                         ((PluginMetadata)p.Metadata).CliCommandName.IndexOf(identifier, StringComparison.OrdinalIgnoreCase) >= 0) ||
                        (!string.IsNullOrEmpty(p.Metadata.Name) &&
                         p.Metadata.Name.IndexOf(identifier, StringComparison.OrdinalIgnoreCase) >= 0)).ToList();

                    if (partialMeta.Count == 1)
                    {
                        matched = partialMeta[0];
                    }
                    else if (partialMeta.Count > 1)
                    {
                        var names = string.Join(", ", partialMeta.Select(m => $"{((PluginMetadata)m.Metadata).CliCommandName} ({m.Metadata.Name})"));
                        throw new InvalidOperationException($"CLI plugin identifier '{identifier}' is ambiguous. Matches: {names}");
                    }
                }

                if (matched != null && CliPluginResolver.TryResolve(matched.Value, out var matchedCli))
                {
                    return new CliPluginRegistration(matchedCli, matched);
                }
            }

            var all = DiscoverCliPlugins(securityChecker);
            if (Guid.TryParse(identifier, out var pluginId) && pluginId != Guid.Empty)
            {
                var byId = all.FirstOrDefault(r => r.PluginMetadata?.Metadata.Id == pluginId);
                if (byId != null) return byId;
            }

            var exactCmd = all.FirstOrDefault(r =>
                string.Equals(r.CliPlugin.CliCommandName, identifier, StringComparison.OrdinalIgnoreCase));
            if (exactCmd != null) return exactCmd;

            var exactName = all.FirstOrDefault(r =>
                string.Equals(r.DisplayName, identifier, StringComparison.OrdinalIgnoreCase));
            if (exactName != null) return exactName;

            var exactType = all.FirstOrDefault(r =>
                string.Equals(r.PluginType, identifier, StringComparison.OrdinalIgnoreCase));
            if (exactType != null) return exactType;

            var partial = all.Where(r =>
                (!string.IsNullOrEmpty(r.CliPlugin.CliCommandName) && r.CliPlugin.CliCommandName.IndexOf(identifier, StringComparison.OrdinalIgnoreCase) >= 0) ||
                (!string.IsNullOrEmpty(r.DisplayName) && r.DisplayName.IndexOf(identifier, StringComparison.OrdinalIgnoreCase) >= 0))
                .ToList();

            if (partial.Count == 1)
            {
                return partial[0];
            }

            if (partial.Count > 1)
            {
                var names = string.Join(", ", partial.Select(m => $"{m.CliPlugin.CliCommandName} ({m.DisplayName})"));
                throw new InvalidOperationException($"CLI plugin identifier '{identifier}' is ambiguous. Matches: {names}");
            }

            return null;
        }

        private void RescanIfRequired(bool forceFullScan)
        {
            try
            {
                if (Manifest == null || forceFullScan)
                {
                    Manifest = ManifestLoader.LoadDefaultManifest();
                    PluginsExt = ManifestLoader.LoadPlugins(Manifest);
                }

                directoryCatalog.Refresh();

                var loadedFiles = directoryCatalog.LoadedFiles;
                var scannedFiles = Manifest?.ScannedAssemblies ?? Array.Empty<AssemblyInfo>();
                var isRequireScan = forceFullScan ||
                    Manifest == null ||
                    Manifest.CliMetadataVersion < Manifest.CurrentCliMetadataVersion ||
                    loadedFiles.Count != scannedFiles.Length;

                if (!isRequireScan)
                {
                    for (var i = 0; i < loadedFiles.Count; i++)
                    {
                        var loadedFileName = loadedFiles[i].ToLower(CultureInfo.InvariantCulture);
                        var scannedFile = scannedFiles[i];

                        var loadedVersion = AssemblyName.GetAssemblyName(loadedFileName).Version.ToString();
                        var scannedVersion = scannedFile.Version;

                        if (!string.Equals(loadedFileName, scannedFile.Name, StringComparison.OrdinalIgnoreCase) || loadedVersion != scannedVersion)
                        {
                            isRequireScan = true;
                            break;
                        }
                    }
                }

                if (isRequireScan)
                {
                    LoadParts();
                }

#pragma warning disable CS0618
                if (Plugins == null)
                {
                    Plugins = ManifestLoader.LoadPlugins<IPluginMetadata>(Manifest);
                }
#pragma warning restore CS0618
            }
            catch (ReflectionTypeLoadException ex)
            {
                RecordReflectionLoaderErrors(ex);
                throw;
            }
        }

        private void RecordReflectionLoaderErrors(ReflectionTypeLoadException ex)
        {
            ValidationErrors = new Dictionary<string, string>();
            foreach (var exception in ex.LoaderExceptions)
            {
                var assemblies = ex.Types.Select(t => t?.Assembly.FullName ?? "").Distinct();
                foreach (var assembly in assemblies.Select(a => string.IsNullOrWhiteSpace(a) ? "unknown" : a))
                {
                    if (ValidationErrors.ContainsKey(assembly) && ValidationErrors[assembly] == exception.Message)
                    {
                        continue;
                    }

                    var i = 0;
                    var assemblyKey = assembly;
                    while (ValidationErrors.ContainsKey(assemblyKey))
                    {
                        assemblyKey = $"{assembly} ({++i})";
                    }

                    ValidationErrors.Add(assemblyKey, exception.Message);
                }
            }
        }

        private void LoadParts(bool isRetry = false)
        {
            try
            {
                container.ComposeParts(this);

#pragma warning disable CS0618
                var pluginsArray = Plugins?.ToArray() ?? Array.Empty<Lazy<IXrmToolBoxPlugin, IPluginMetadata>>();
#pragma warning restore CS0618
                Manifest = ManifestLoader.CreateManifest(pluginsArray, directoryCatalog);
                ManifestLoader.SaveManifest(Manifest);
                PluginsExt = ManifestLoader.LoadPlugins(Manifest);

                ValidatePlugins();
            }
            catch (ReflectionTypeLoadException)
            {
                throw;
            }
            catch
            {
                if (isRetry)
                {
                    throw;
                }

                LoadParts(true);
            }
        }

        private Assembly LookupAssembly(object sender, ResolveEventArgs args)
        {
            var requestedName = new AssemblyName(args.Name);
            if (requestedName.Name != null && requestedName.Name.EndsWith(".resources", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            string path;
            lock (syncLock)
            {
                if (assemblyTypesByPath == null)
                {
                    assemblyTypesByPath = LoadAssemblyTypesByPath();
                }

                if (!assemblyTypesByPath.TryGetValue(args.Name, out path))
                {
                    return null;
                }
            }

            var active = resolvingPluginAssemblies ?? (resolvingPluginAssemblies = new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            if (!active.Add(args.Name))
            {
                return null;
            }

            try
            {
                return Assembly.LoadFrom(path);
            }
            finally
            {
                active.Remove(args.Name);
            }
        }

        private Dictionary<string, string> LoadAssemblyTypesByPath()
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var root = PluginsDirectory ?? Paths.PluginsPath;
            if (!Directory.Exists(root))
            {
                return map;
            }

            var pluginDirectory = new DirectoryInfo(root);
            foreach (var subDirectory in pluginDirectory.EnumerateDirectories())
            {
                foreach (var file in subDirectory.GetFiles("*.dll"))
                {
                    try
                    {
                        var assemblyName = AssemblyName.GetAssemblyName(file.FullName);
                        map[assemblyName.FullName] = file.FullName;
                    }
                    catch
                    {
                        // Ignore non-.NET or unreadable assemblies
                    }
                }
            }

            foreach (var file in pluginDirectory.GetFiles("*.dll"))
            {
                try
                {
                    var assemblyName = AssemblyName.GetAssemblyName(file.FullName);
                    if (!map.ContainsKey(assemblyName.FullName))
                    {
                        map[assemblyName.FullName] = file.FullName;
                    }
                }
                catch
                {
                    // Ignore non-.NET or unreadable assemblies
                }
            }

            return map;
        }

        private void Watcher_EventRaised(object sender, FileSystemEventArgs e)
        {
            try
            {
                ((FileSystemWatcher)sender).EnableRaisingEvents = false;
                if (IsWatchingForNewPlugins)
                {
                    lock (syncLock)
                    {
                        assemblyTypesByPath = null;
                    }

                    PluginsListUpdated?.Invoke(this, EventArgs.Empty);
                }
            }
            finally
            {
                ((FileSystemWatcher)sender).EnableRaisingEvents = true;
            }
        }

        public void Dispose()
        {
            AppDomain.CurrentDomain.AssemblyResolve -= LookupAssembly;
            watcher?.Dispose();
            container?.Dispose();
            directoryCatalog?.Dispose();
        }
    }
}
