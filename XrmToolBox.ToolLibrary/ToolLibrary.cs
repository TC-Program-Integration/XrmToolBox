using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Packaging;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Xml;
using XrmToolBox.Extensibility;
using XrmToolBox.Extensibility.Interfaces;
using XrmToolBox.Extensibility.Manifest;
using XrmToolBox.ToolLibrary.AppCode;
using XrmToolBox.ToolLibrary.Forms;

namespace XrmToolBox.ToolLibrary
{
    [Flags]
    public enum PackageInstallAction
    {
        None = 1,
        Install = 2,
        Update = 4,
        Unavailable = 8
    }

    public class ToolLibrary : IToolLibrary
    {
        #region variables

        public static readonly Version MinCompatibleVersion = new Version(1, 2015, 12, 20);
        private readonly IToolLibraryInteraction interaction;
        private readonly PluginDeletions pendingDeletions;
        private readonly PluginUpdates pendingUpdates;
        private readonly IToolLibrarySettings settings;
        private PackageVersion connectionControlsPackage;
        private FileInfo[] plugins;
        public HttpClient HttpClient { get; private set; }

        #endregion variables

        public ToolLibrary(IToolLibrarySettings settings, Dictionary<string, string> repositories)
            : this(settings, repositories, new WinFormsToolLibraryInteraction(), true)
        {
        }

        public ToolLibrary(
            IToolLibrarySettings settings,
            Dictionary<string, string> repositories,
            IToolLibraryInteraction interaction,
            bool checkConnectivityOnInit = true)
        {
            this.settings = settings;
            this.interaction = interaction ?? new WinFormsToolLibraryInteraction();
            HttpClient = new HttpClient();
            Repositories = repositories ?? new Dictionary<string, string>();
            if (Repositories.Count == 0)
            {
                if (!string.IsNullOrEmpty(settings.RepositoryUrl))
                {
                    if (settings.RepositoryUrl == "https://www.xrmtoolbox.com/_odata/plugins")
                    {
                        settings.RepositoryUrl = "https://www.xrmtoolbox.com/_api/mctools_plugins?$expand=mctools_ContactId($select=mctools_ismvp)";
                    }

                    Repositories.Add("Default", settings.RepositoryUrl);
                }

                if (!string.IsNullOrEmpty(settings.AdditionalRepositories))
                {
                    foreach (var repository in settings.AdditionalRepositories.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        var parts = repository.Split('|');
                        if (parts.Length != 2) continue;

                        Repositories[parts[0]] = parts[1];
                    }
                }
            }

            pendingUpdates = LoadPendingFile<PluginUpdates>("Update.xml") ?? new PluginUpdates();
            pendingUpdates.PreviousProcessId = Process.GetCurrentProcess().Id;

            pendingDeletions = LoadPendingFile<PluginDeletions>("Deletion.xml") ?? new PluginDeletions();
            pendingDeletions.PreviousProcessId = Process.GetCurrentProcess().Id;

            if (checkConnectivityOnInit)
            {
                try
                {
                    WebRequestHelper.MakeGet("https://www.xrmtoolbox.com/_api/mctools_categories");
                }
                catch
                {
                    HasConnectivityToXrmToolBoxPortal = false;
                }
            }
        }

        #region Event Handlers

        public event EventHandler OnToolsMetadataRefreshRequested;

        public event EventHandler PluginsUpdated;

        #endregion Event Handlers

        #region Properties

        public bool AllowConnectionControlPreRelease { get; set; }
        public List<string> Categories { get; set; }
        public bool HasConnectivityToXrmToolBoxPortal { get; set; } = true;
        public PluginDeletions PendingDeletions => pendingDeletions;
        public PluginUpdates PendingUpdates => pendingUpdates;
        public int PluginsCount => XrmToolBoxPlugins?.Plugins.Count ?? 0;
        public int PluginsUpdatesCount => XrmToolBoxPlugins?.Plugins.Count(p => p.Action == PackageInstallAction.Update) ?? 0;
        public Dictionary<string, string> Repositories { get; private set; }
        public IToolLibrarySettings ToolLibrarySettings => settings;
        public List<IXrmToolBoxLibraryTool> Tools => XrmToolBoxPlugins.Plugins.Select(p => (IXrmToolBoxLibraryTool)p).ToList();
        public XtbPlugins XrmToolBoxPlugins { get; set; }

        #endregion Properties

        #region Methods

        public void AnalyzePackage(XtbPlugin plugin, Version targetVersion = null)
        {
            if (targetVersion != null)
                targetVersion = targetVersion.Simplify();

            if (!Directory.Exists(Paths.PluginsPath))
            {
                Directory.CreateDirectory(Paths.PluginsPath);
            }

            plugins = new DirectoryInfo(Paths.PluginsPath).GetFiles();
            var files = plugin.Files;

            bool install = false, update = false, otherFilesFound = false;

            Version version;

            if (string.IsNullOrEmpty(plugin.MinimalXrmToolBoxVersion) || !Version.TryParse(plugin.MinimalXrmToolBoxVersion, out version))
            {
                plugin.Compatibilty = CompatibleState.Other;
            }
            else
            {
                plugin.Compatibilty = IsPluginDependencyCompatible(version);
            }

            var currentVersion = new Version(int.MaxValue, int.MaxValue, int.MaxValue, int.MaxValue);
            var currentVersionFound = false;

            var manifest = ManifestLoader.LoadDefaultManifest();

            foreach (var file in files)
            {
                if (Path.GetFileName(file).Length == 0)
                    continue;

                var directoryName = Path.GetDirectoryName(file);
                if (directoryName == null)
                {
                    continue;
                }

                if (directoryName.ToLower().EndsWith("plugins"))
                {
                    // Only check version of files in the Plugins folder
                    var existingPluginFile = plugins.FirstOrDefault(p => file.ToLower().EndsWith(p.Name.ToLower()));
                    if (existingPluginFile == null)
                    {
                        install = true;
                    }
                    else
                    {
                        var pluginInfo = manifest.PluginMetadata
                            .FirstOrDefault(p => string.Equals(p.AssemblyFilename, existingPluginFile.FullName, StringComparison.OrdinalIgnoreCase));

                        // If a file is found, we check version only if the file
                        // contains classes that implement IXrmToolBoxPlugin
                        if (pluginInfo == null)
                        {
                            otherFilesFound = true;
                            continue;
                        }

                        var existingFileVersion = new Version(pluginInfo.Version);

                        if (existingFileVersion < currentVersion)
                        {
                            currentVersion = existingFileVersion;
                            currentVersionFound = true;
                        }

                        existingFileVersion = existingFileVersion.Simplify();

                        if (targetVersion == null && existingFileVersion < new Version(plugin.Version).Simplify()
                            || targetVersion != null && existingFileVersion < targetVersion.Simplify())
                        {
                            update = true;
                        }
                    }
                }
            }

            if (currentVersionFound)
            {
                plugin.CurrentVersion = currentVersion;
            }

            if (otherFilesFound || update)
            {
                plugin.RequiresXtbRestart = true;
            }

            if (plugin.Compatibilty != CompatibleState.Compatible)
            {
                plugin.Action = PackageInstallAction.Unavailable;
            }
            else if (update)
            {
                plugin.Action = PackageInstallAction.Update;
            }
            else if (install)
            {
                plugin.Action = PackageInstallAction.Install;
            }
            else
            {
                plugin.Action = PackageInstallAction.None;
            }
        }

        public void DownloadPackage(ToolOperationEventArgs e, PluginUpdates pus)
        {
            DownloadPackage(e, pus, false);
        }

        public void DownloadPackage(ToolOperationEventArgs e, PluginUpdates pus, bool alwaysStageFiles)
        {
            var cachePackagePath = Path.Combine(Paths.XrmToolBoxPath, "NugetPlugins", $"{e.Plugin.NugetId}.{e.Version}");

            string fullPath, destinationFile;
            if (!Directory.Exists(cachePackagePath))
            {
                Directory.CreateDirectory(cachePackagePath);

                try
                {
                    var downloadUrl = string.IsNullOrEmpty(e.DownloadUrl) ? e.Plugin.DownloadUrl : e.DownloadUrl;
                    Uri pathUri = new Uri(downloadUrl);
                    byte[] packageBytes;
                    if (pathUri.Scheme == "http" || pathUri.Scheme == "https")
                    {
                        packageBytes = System.Threading.Tasks.Task.Run(() => HttpClient.GetByteArrayAsync(downloadUrl)).GetAwaiter().GetResult();
                    }
                    else if (pathUri.Scheme == "file")
                    {
                        packageBytes = File.ReadAllBytes(pathUri.LocalPath);
                    }
                    else
                    {
                        throw new Exception($"Unsupported file path scheme {pathUri.Scheme}");
                    }

                    using (var ms = new MemoryStream())
                    {
                        ms.Write(packageBytes, 0, packageBytes.Length);
                        using (var package = Package.Open(ms))
                        {
                            bool found = false;

                            foreach (var part in package.GetParts())
                            {
                                if (part.Uri.ToString().ToLower().IndexOf("/plugins/") < 0) continue;

                                found = true;

                                var fileName = part.Uri.ToString().Split(new string[] { "/Plugins/", "/plugins/" }, StringSplitOptions.RemoveEmptyEntries).Last();
                                fullPath = ResolveSafeChildPath(cachePackagePath, fileName);
                                destinationFile = ResolveSafeChildPath(Paths.PluginsPath, fileName);
                                if (fullPath == null || destinationFile == null)
                                {
                                    throw new InvalidOperationException($"Unsafe package file path '{fileName}' in '{e.Plugin.NugetId}'.");
                                }

                                var directory = Path.GetDirectoryName(fullPath);
                                if (!Directory.Exists(directory)) Directory.CreateDirectory(directory);

                                using (var partStream = part.GetStream())
                                {
                                    using (var fileStream = File.Create(fullPath))
                                    {
                                        if (partStream.CanSeek)
                                        {
                                            partStream.Seek(0, SeekOrigin.Begin);
                                        }
                                        partStream.CopyTo(fileStream);
                                    }
                                }

                                // XrmToolBox restart is required when a plugin has to be
                                // updated or when a new plugin shares files with other
                                // plugin(s) already installed
                                if (alwaysStageFiles || e.Plugin.RequiresXtbRestart || e.Plugin.Action == PackageInstallAction.Install)
                                {
                                    pus.Plugins.Add(new PluginUpdate
                                    {
                                        Name = e.Plugin.Name,
                                        Source = fullPath,
                                        Destination = destinationFile,
                                        RequireRestart = e.Plugin.RequiresXtbRestart
                                    });
                                }
                            }

                            if (!found)
                            {
                                throw new Exception("No plugin files found in package");
                            }
                        }
                    }
                }
                catch
                {
                    // Clean up partially extracted package folder on failure
                    if (Directory.Exists(cachePackagePath))
                    {
                        try
                        {
                            Directory.Delete(cachePackagePath, true);
                        }
                        catch
                        {
                            // Best effort cleanup - ignore errors during cleanup
                        }
                    }
                    throw;
                }
            }
            else
            {
                AddFilesToUpdate(cachePackagePath, string.Empty, pus, e.Plugin, alwaysStageFiles);
            }
        }

        public async Task<PackageVersion> GetPackageVersion(string packageName)
        {
            var response = await HttpClient.GetAsync($"{settings.NugetSourceUrl}/query?q={packageName}").ConfigureAwait(false);
            var data = await response.Content.ReadAsStringAsync();

            var jo = JObject.Parse(data);

            var cc = ((JArray)jo["data"]).FirstOrDefault(d => d["id"].ToString() == packageName);

            var rResponse = await HttpClient.GetAsync(cc["registration"].ToString()).ConfigureAwait(false);
            var rData = await rResponse.Content.ReadAsStringAsync();

            var jor = JObject.Parse(rData);

            var versions = new List<JToken>();
            foreach (var item in (JArray)jor["items"])
            {
                foreach (var subItem in (JArray)item["items"])
                    versions.Add(subItem);
            }

            var latestVersion = versions
                .Where(t => t["catalogEntry"]["listed"] != null && (bool)t["catalogEntry"]["listed"] == true)
                .OrderBy(t => DateTime.Parse(t["commitTimeStamp"].ToString())).Last();

            var pv = await GetSpecificPackageVersion(packageName, latestVersion);
            while (pv.IsPrerelease && (!AllowConnectionControlPreRelease || packageName != "MscrmTools.Xrm.Connection"))
            {
                latestVersion = latestVersion.Previous;

                pv = await GetSpecificPackageVersion(packageName, latestVersion);
            }

            return pv;
        }

        public XtbPlugin GetPluginByFileName(string filename)
        {
            if (XrmToolBoxPlugins == null && HasConnectivityToXrmToolBoxPortal)
            {
                LoadTools().Wait();
            }

            return XrmToolBoxPlugins?.Plugins.FirstOrDefault(p => p.Files.Any(f => f.ToLower().IndexOf(filename.ToLower(), StringComparison.Ordinal) >= 0));
        }

        public string GetPluginProjectUrlByFileName(string fileName)
        {
            XtbPlugin plugin = GetPluginByFileName(fileName);
            return plugin?.ProjectUrl;
        }

        public IXrmToolBoxLibraryTool GetPluginUpdateByFile(string location)
        {
            var fi = new FileInfo(location);
            var plugin = XrmToolBoxPlugins.Plugins.FirstOrDefault(p => p.Files.Any(f => f.ToLower().Contains(fi.Name.ToLower())));
            if (plugin != null && plugin.Action == PackageInstallAction.Update)
            {
                return plugin;
            }

            return null;
        }

        public void InstallOneToolUpdate(IXrmToolBoxLibraryTool tool, bool onNextRestart, Form form)
        {
            DownloadPackage(new ToolOperationEventArgs(true, (XtbPlugin)tool, new Version(tool.Version), ((XtbPlugin)tool).DownloadUrl), pendingUpdates);

            XmlSerializerHelper.SerializeToFile(pendingUpdates, Path.Combine(Paths.XrmToolBoxPath, "Update.xml"));

            if (!onNextRestart)
            {
                var confirm = form != null
                    ? DialogResult.Yes == MessageBox.Show(form,
                        @"This application needs to restart to install updated tools (or new tools that share some files with already installed tools). Click Yes to restart this application now",
                        @"Information", MessageBoxButtons.YesNo, MessageBoxIcon.Information)
                    : interaction.ConfirmRestart(
                        @"This application needs to restart to install updated tools (or new tools that share some files with already installed tools). Click Yes to restart this application now");

                if (confirm)
                {
                    interaction.RequestRestart();
                }
            }
        }

        public async Task<IConnectionControlUpdateSettings> IsConnectionControlsUpdateAvailable(string currentStoredVersion)
        {
            var ca = typeof(McTools.Xrm.Connection.ConnectionDetail).Assembly;
            connectionControlsPackage = await GetPackageVersion("MscrmTools.Xrm.Connection");

            // initial run, curr stored version may be null
            var currStoredVer = currentStoredVersion != null ? new Version(currentStoredVersion.Split('-')[0]) : null;

            bool isNewVersion = ca.GetName().Version < connectionControlsPackage.Version
                   || ca.GetName().Version == connectionControlsPackage.Version &&
                   connectionControlsPackage.Version == currStoredVer &&
                   connectionControlsPackage.ToString() != currentStoredVersion
                   || connectionControlsPackage.ToString().IndexOf("-") > 0 && !AllowConnectionControlPreRelease
                   ;

            return new ConnectionControlsUpdateSettings
            {
                NewVersion = isNewVersion,
                Version = connectionControlsPackage.ToString(),
                ReleaseNotes = connectionControlsPackage.ReleaseNotes
            };
        }

        public T LoadPendingFile<T>(string fileName)
        {
            if (File.Exists(Path.Combine(Paths.XrmToolBoxPath, fileName)))
            {
                var doc = new XmlDocument();
                doc.Load(Path.Combine(Paths.XrmToolBoxPath, fileName));

                return (T)XmlSerializerHelper.Deserialize(doc.OuterXml, typeof(T));
            }

            var constructorInfo = typeof(T).GetConstructor(Type.EmptyTypes);
            if (constructorInfo != null)
            {
                return (T)constructorInfo.Invoke(null);
            }

            return default(T);
        }

        public async Task LoadTools(bool fromStorePortal = true)
        {
            XrmToolBoxPlugins = new XtbPlugins();

            foreach (var repository in Repositories.Keys)
            {
                string url = Repositories[repository];
                bool isCustomRepo = !url.StartsWith("https://www.xrmtoolbox.com/") && !url.StartsWith("https://xrmtoolboxdev.microsoftcrmportals.com/");

                if (url == "https://www.xrmtoolbox.com/_odata/plugins")
                {
                    url = "https://www.xrmtoolbox.com/_api/mctools_plugins";
                }

                Uri pathUri = new Uri(url);

                if (pathUri.Scheme == "http" || pathUri.Scheme == "https")
                {
                    if (!url.EndsWith("?$expand=mctools_ContactId($select=mctools_ismvp)"))
                    {
                        url += "?$expand=mctools_ContactId($select=mctools_ismvp)";
                    }

                    if (url.IndexOf("statuscode") < 0)
                    {
                        url += $"{(url.IndexOf("?") > 0 ? "&" : "?")}$filter=statuscode eq 180000000";
                    }

                    await Task.Run(() =>
                    {
                        do
                        {
                            try
                            {
                                var tmpPlugins = GetContent<XtbPlugins>(url, true);
                                foreach (var plugin in tmpPlugins.Plugins)
                                {
                                    plugin.SourceRepositoryName = repository;
                                }
                                XrmToolBoxPlugins.Plugins.AddRange(tmpPlugins.Plugins);
                                url = tmpPlugins.NextLink;
                            }
                            catch (Exception error)
                            {
                                interaction.ShowError($"An error occured when loading tools:\n\n{error.Message}");
                                throw;
                            }
                        }
                        while (url != null);
                    });
                }
                else if (pathUri.Scheme == "file")
                {
                    var serializer = new DataContractJsonSerializer(typeof(XtbPlugins),
                                new DataContractJsonSerializerSettings
                                {
                                    UseSimpleDictionaryFormat = true,
                                    DateTimeFormat = new DateTimeFormat("yyyy-MM-dd'T'HH:mm:ss", new DateTimeFormatInfo { FullDateTimePattern = "yyyy-MM-dd'T'HH:mm:ss" })
                                });

                    using (StreamReader reader = new StreamReader(pathUri.LocalPath))
                    {
                        var tmpPlugins = (XtbPlugins)serializer.ReadObject(reader.BaseStream);
                        foreach (var plugin in tmpPlugins.Plugins)
                        {
                            plugin.SourceRepositoryName = repository;
                        }
                        XrmToolBoxPlugins.Plugins.AddRange(tmpPlugins.Plugins);
                    }
                }
                else
                {
                    throw new Exception($"Unsupported file path scheme {pathUri.Scheme} for repository");
                }

                if (isCustomRepo)
                {
                    foreach (var plugin in XrmToolBoxPlugins.Plugins)
                    {
                        plugin.IsFromCustomRepo = true;
                    }
                }
            }

            var regex = new Regex("(^[^a-zA-Z]*)");
            foreach (var plugin in XrmToolBoxPlugins.Plugins)
            {
                plugin.CleanedName = regex.Replace(plugin.Name, "");
            }

            if (!Directory.Exists(Paths.PluginsPath))
            {
                Directory.CreateDirectory(Paths.PluginsPath);
            }

            plugins = new DirectoryInfo(Paths.PluginsPath).GetFiles();

            Categories = XrmToolBoxPlugins.Plugins
               .Where(p => p.CategoriesList != null)
               .SelectMany(p => p.CategoriesList?.Split(','))
               .Distinct()
               .OrderByDescending(s => s)
               .ToList();

            OnToolsMetadataRefreshRequested?.Invoke(this, new EventArgs());

            Parallel.ForEach(XrmToolBoxPlugins.Plugins,
               plugin =>
               {
                   AnalyzePackage(plugin);
               });
        }

        public bool PerformInstallation(PluginUpdates updates, Form form)
        {
            for (int i = updates.Plugins.Count - 1; i >= 0; i--)
            {
                try
                {
                    var pu = updates.Plugins[i];

                    if (pu.RequireRestart) continue;

                    // Can install plugin directly
                    var destinationDirectory = Path.GetDirectoryName(pu.Destination);
                    if (destinationDirectory == null)
                    {
                        continue;
                    }

                    if (!Directory.Exists(destinationDirectory))
                    {
                        Directory.CreateDirectory(destinationDirectory);
                    }
                    File.Copy(pu.Source, pu.Destination, true);

                    updates.Plugins.RemoveAt(i);
                }
                catch (Exception error)
                {
                    throw new Exception("An error occured while copying files: " + error.Message);
                }
            }

            if (updates.Plugins.Any(p => p.RequireRestart))
            {
                XmlSerializerHelper.SerializeToFile(updates, Path.Combine(Paths.XrmToolBoxPath, "Update.xml"));

                if (form is ToolLibraryForm storeForm)
                {
                    form.Invoke(new Action(() =>
                    {
                        if (DialogResult.Yes == MessageBox.Show(form,
                                @"This application needs to restart to install updated tools (or new tools that share some files with already installed tools). Click Yes to restart this application now",
                                @"Information", MessageBoxButtons.YesNo, MessageBoxIcon.Information))
                        {
                            storeForm.AskForPluginsClosing();

                            Application.Restart();
                        }
                    }));
                }

                return false;
            }

            return true;
        }

        public void PerformUninstallation(PluginDeletions deletions)
        {
            string filePath = Path.Combine(Paths.XrmToolBoxPath, "Deletion.xml");

            XmlSerializerHelper.SerializeToFile(deletions, filePath);

            if (interaction.ConfirmRestart("This application needs to restart to remove tools. Click Yes to restart this application now"))
            {
                interaction.RequestRestart();
            }
        }

        public ToolInstallResult InstallPackagesHeadless(IEnumerable<XtbPlugin> targetPlugins, bool applyImmediately = true, string targetVersion = null, string downloadUrlOverride = null)
        {
            var result = new ToolInstallResult();
            if (!Directory.Exists(Paths.PluginsPath))
            {
                Directory.CreateDirectory(Paths.PluginsPath);
            }

            foreach (var plugin in targetPlugins)
            {
                var versionText = string.IsNullOrEmpty(targetVersion) ? plugin.Version : targetVersion;
                if (!Version.TryParse(versionText, out var parsedVersion))
                {
                    parsedVersion = new Version(1, 0, 0, 0);
                }

                var downloadUrl = string.IsNullOrEmpty(downloadUrlOverride) ? plugin.DownloadUrl : downloadUrlOverride;
                var staged = new PluginUpdates { PreviousProcessId = Process.GetCurrentProcess().Id };

                try
                {
                    DownloadPackage(new ToolOperationEventArgs(true, plugin, parsedVersion, downloadUrl), staged, alwaysStageFiles: true);
                }
                catch (Exception ex)
                {
                    result.Errors.Add($"{plugin.Name}: {ex.Message}");
                    continue;
                }

                bool pluginDeferred = false;
                bool pluginFailed = false;
                if (!applyImmediately)
                {
                    foreach (var pu in staged.Plugins)
                    {
                        pu.RequireRestart = true;
                        pendingUpdates.Plugins.Add(pu);
                    }
                    pluginDeferred = staged.Plugins.Count > 0;
                }
                else
                {
                    foreach (var pu in staged.Plugins)
                    {
                        try
                        {
                            var safeDest = ResolveSafeChildPath(Paths.PluginsPath, pu.Destination) ?? ResolveSafeChildPath(Paths.XrmToolBoxPath, pu.Destination);
                            if (safeDest == null)
                            {
                                pluginFailed = true;
                                result.Errors.Add($"{plugin.Name} ({Path.GetFileName(pu.Destination)}): Unsafe destination path.");
                                continue;
                            }

                            var destDir = Path.GetDirectoryName(safeDest);
                            if (!string.IsNullOrEmpty(destDir) && !Directory.Exists(destDir))
                            {
                                Directory.CreateDirectory(destDir);
                            }

                            File.Copy(pu.Source, safeDest, true);
                        }
                        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                        {
                            pu.RequireRestart = true;
                            pendingUpdates.Plugins.Add(pu);
                            pluginDeferred = true;
                        }
                        catch (Exception ex)
                        {
                            pluginFailed = true;
                            result.Errors.Add($"{plugin.Name} ({Path.GetFileName(pu.Destination)}): {ex.Message}");
                        }
                    }
                }

                if (pluginDeferred)
                {
                    result.DeferredRestartPlugins.Add(plugin.Name);
                }
                else if (!pluginFailed)
                {
                    plugin.CurrentVersion = parsedVersion;
                    result.InstalledPlugins.Add(plugin.Name);
                }
            }

            if (pendingUpdates.Plugins.Any())
            {
                XmlSerializerHelper.SerializeToFile(pendingUpdates, Path.Combine(Paths.XrmToolBoxPath, "Update.xml"));
            }

            return result;
        }

        private static string ResolveSafeChildPath(string rootDir, string candidate)
        {
            if (string.IsNullOrWhiteSpace(rootDir) || string.IsNullOrWhiteSpace(candidate))
            {
                return null;
            }

            try
            {
                var fullRoot = Path.GetFullPath(rootDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                               + Path.DirectorySeparatorChar;
                var normalized = candidate.Replace('/', Path.DirectorySeparatorChar);
                var combined = Path.IsPathRooted(normalized) ? normalized : Path.Combine(fullRoot, normalized);
                var fullTarget = Path.GetFullPath(combined);
                return fullTarget.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase) ? fullTarget : null;
            }
            catch
            {
                return null;
            }
        }

        public ToolUninstallResult UninstallPluginsHeadless(IEnumerable<XtbPlugin> targetPlugins, bool applyImmediately = true)
        {
            var result = new ToolUninstallResult();
            var list = targetPlugins.ToList();
            var batch = new PluginDeletions { PreviousProcessId = Process.GetCurrentProcess().Id };

            // Track conflicted files prior to deletion preparation
            if (XrmToolBoxPlugins?.Plugins != null)
            {
                foreach (var plugin in list)
                {
                    var conflicts = XrmToolBoxPlugins.Plugins.Where(p =>
                        p.Id != plugin.Id
                        && !string.Equals(p.NugetId, plugin.NugetId, StringComparison.OrdinalIgnoreCase)
                        && (p.Action == PackageInstallAction.None || p.Action == PackageInstallAction.Update)
                        && plugin.Files.Any(ff => p.Files.Contains(ff))).ToList();

                    if (conflicts.Any())
                    {
                        var conflictedFiles = new HashSet<string>(conflicts.SelectMany(c => c.Files), StringComparer.OrdinalIgnoreCase);
                        foreach (var f in plugin.Files.Where(f => conflictedFiles.Contains(f)))
                        {
                            result.ConflictedSkippedFiles.Add(Path.GetFileName(f));
                        }
                    }
                }
            }

            PrepareUninstallPlugins(list, batch);

            foreach (var pd in batch.Plugins)
            {
                var deferredForPlugin = new List<string>();
                foreach (var file in pd.Files)
                {
                    if (!applyImmediately)
                    {
                        deferredForPlugin.Add(file);
                        continue;
                    }

                    var candidatePluginPath = Path.Combine(Paths.PluginsPath, file);
                    var candidateRootPath = Path.Combine(Paths.XrmToolBoxPath, file);
                    var targetPath = File.Exists(candidatePluginPath)
                        ? candidatePluginPath
                        : File.Exists(candidateRootPath) ? candidateRootPath : null;

                    if (targetPath == null)
                    {
                        continue;
                    }

                    try
                    {
                        File.Delete(targetPath);
                        result.RemovedFiles.Add(file);
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                    {
                        deferredForPlugin.Add(file);
                    }
                    catch (Exception ex)
                    {
                        result.Errors.Add($"{pd.Name} ({file}): {ex.Message}");
                    }
                }

                if (deferredForPlugin.Count > 0)
                {
                    pendingDeletions.Plugins.Add(new PluginDeletion
                    {
                        Name = pd.Name,
                        Conflict = pd.Conflict,
                        Files = deferredForPlugin
                    });
                    result.DeferredFiles.AddRange(deferredForPlugin);
                }
            }

            if (pendingDeletions.Plugins.Any())
            {
                XmlSerializerHelper.SerializeToFile(pendingDeletions, Path.Combine(Paths.XrmToolBoxPath, "Deletion.xml"));
            }

            return result;
        }

        public async Task<IConnectionControlUpdateSettings> PrepareConnectionControlsUpdate(Form form, bool restart)
        {
            var updates = new PluginUpdates { PreviousProcessId = Process.GetCurrentProcess().Id };
            await AddPackageToInstall(connectionControlsPackage, updates);
            await AddPackageToInstall(await GetPackageVersion("Microsoft.CrmSdk.XrmTooling.CoreAssembly"), updates);
            await AddPackageToInstall(await GetPackageVersion("Microsoft.CrmSdk.XrmTooling.WpfControls"), updates);

            XmlSerializerHelper.SerializeToFile(updates, Path.Combine(Paths.XrmToolBoxPath, "Update.xml"));

            bool returnedValue = false;
            if (form != null)
            {
                form.Invoke(new Action(() =>
                {
                    if (!restart && DialogResult.Yes == MessageBox.Show(form,
                            @"This application needs to restart to install new connection controls. Click Yes to restart this application now",
                            @"Information", MessageBoxButtons.YesNo, MessageBoxIcon.Information))
                    {
                        returnedValue = true;
                    }
                }));
            }
            else if (!restart)
            {
                returnedValue = interaction.ConfirmRestart(
                    @"This application needs to restart to install new connection controls. Click Yes to restart this application now");
            }

            return new ConnectionControlsUpdateSettings
            {
                RestartNow = returnedValue,
                Version = connectionControlsPackage.ToString()
            };
        }

        public void PrepareUninstallPlugins(List<XtbPlugin> pluginsTodelete, PluginDeletions pds)
        {
            // Get list of files to delete
            foreach (var plugin in pluginsTodelete)
            {
                var conflicts = XrmToolBoxPlugins.Plugins.Where(p =>
                    p.Id != plugin.Id
                    && p.NugetId.ToLower() != plugin.NugetId.ToLower()
                    && (p.Action == PackageInstallAction.None || p.Action == PackageInstallAction.Update)
                    && plugin.Files.Any(ff => p.Files.Contains(ff))).ToList();

                if (conflicts.Any())
                {
                    var conflictedFiles = conflicts.SelectMany(c => c.Files).Select(f => f);

                    pds.Plugins.Add(new PluginDeletion
                    {
                        Name = plugin.Name,
                        Conflict = true,
                        Files = plugin.Files.Where(f => !conflictedFiles.Contains(f)).Select(f => Path.GetFileName(f)).ToList()
                    });
                }
                else
                {
                    pds.Plugins.Add(new PluginDeletion
                    {
                        Name = plugin.Name,
                        Files = plugin.Files.Select(f => Path.GetFileName(f)).ToList()
                    });
                }
            }
        }

        public void ScanInstalledTools()
        {
            OnToolsMetadataRefreshRequested?.Invoke(this, new EventArgs());
        }

        public void SendPluginsUpdatedEvent()
        {
            PluginsUpdated?.Invoke(this, new EventArgs());
        }

        public void UninstallByFileName(string fileName)
        {
            var plugin = GetPluginByFileName(fileName.ToLower());

            if (plugin != null)
            {
                PrepareUninstallPlugins(new List<XtbPlugin> { plugin }, pendingDeletions);
                PerformUninstallation(pendingDeletions);
            }
            else if (!HasConnectivityToXrmToolBoxPortal)
            {
                interaction.ShowWarning("Unable to connect to XrmToolBox portal to determine files to delete. Please delete this tool manually");
            }
        }

        private void AddFilesToUpdate(string cacheRootPath, string relativePath, PluginUpdates pus, XtbPlugin tool, bool alwaysStageFiles = false)
        {
            var folderPath = Path.Combine(cacheRootPath, relativePath);
            foreach (var file in Directory.GetFiles(folderPath))
            {
                var fileName = new FileInfo(file).Name;
                var fullPath = Path.Combine(folderPath, fileName);
                var destinationFile = Path.Combine(Paths.PluginsPath, relativePath, fileName);

                // XrmToolBox restart is required when a plugin has to be
                // updated or when a new plugin shares files with other
                // plugin(s) already installed
                if (alwaysStageFiles || tool.RequiresXtbRestart || tool.Action == PackageInstallAction.Install)
                {
                    pus.Plugins.Add(new PluginUpdate
                    {
                        Name = tool.Name,
                        Source = fullPath,
                        Destination = destinationFile,
                        RequireRestart = tool.RequiresXtbRestart
                    });
                }
            }

            foreach (var directory in Directory.GetDirectories(folderPath))
            {
                AddFilesToUpdate(cacheRootPath, directory.Substring(cacheRootPath.Length + 1), pus, tool, alwaysStageFiles);
            }
        }

        private async Task AddPackageToInstall(PackageVersion pv, PluginUpdates updates)
        {
            var packageFolder = Path.Combine(Paths.XrmToolBoxPath, "NugetPlugins", $"{pv.PackageName}.{pv}");
            var currentLocation = Assembly.GetExecutingAssembly().Location;
            var folder = Path.GetDirectoryName(currentLocation);

            if (!Directory.Exists(packageFolder))
            {
                Directory.CreateDirectory(packageFolder);
            }

            using (var ms = new MemoryStream(pv.Content))
            using (var package = Package.Open(ms))
            {
                foreach (var part in package.GetParts())
                {
                    if (!part.Uri.ToString().EndsWith(".dll")) continue;

                    var fileName = Path.GetFileName(part.Uri.ToString());

                    using (var fileStream = File.OpenWrite(Path.Combine(packageFolder, fileName)))
                    using (var stream = part.GetStream())
                    {
                        await stream.CopyToAsync(fileStream);
                    }

                    updates.Plugins.Add(new PluginUpdate
                    {
                        Source = Path.Combine(packageFolder, fileName),
                        Destination = Path.Combine(folder, fileName),
                        RequireRestart = true
                    });
                }
            }
        }

        private T GetContent<T>(string url, bool fromStoreFromPortalForm) where T : new()
        {
            try
            {
                var request = WebRequest.CreateHttp(url);
                var response = request.GetResponse();
                using (Stream dataStream = response.GetResponseStream())
                {
                    if (dataStream != null)
                    {
                        var serializer = new DataContractJsonSerializer(typeof(T),
                            new DataContractJsonSerializerSettings
                            {
                                UseSimpleDictionaryFormat = true,
                                DateTimeFormat = new DateTimeFormat("yyyy-MM-dd'T'HH:mm:ssZ", new DateTimeFormatInfo { FullDateTimePattern = "yyyy-MM-dd'T'HH:mm:ss" })
                            });

                        return (T)serializer.ReadObject(dataStream);
                    }
                }
            }
            catch (WebException error)
            {
                if (fromStoreFromPortalForm &&
                    (error.Status == WebExceptionStatus.ConnectFailure
                    || error.Status == WebExceptionStatus.NameResolutionFailure
                    || error.Status == WebExceptionStatus.ProxyNameResolutionFailure))
                {
                    throw new Exception($"Unable to connect to {url}. Please check your network settings", error);
                }
            }
            return new T();
        }

        private async Task<PackageVersion> GetSpecificPackageVersion(string packageName, JToken jo)
        {
            var content = await HttpClient.GetByteArrayAsync(jo["packageContent"].ToString()).ConfigureAwait(false);

            var versionInfoResponse = await HttpClient.GetAsync(jo["@id"].ToString()).ConfigureAwait(false);
            var versionInfoData = await versionInfoResponse.Content.ReadAsStringAsync();
            var jov = JObject.Parse(versionInfoData);

            var ceUrl = jov["catalogEntry"].ToString();
            var ceResponse = await HttpClient.GetAsync(ceUrl).ConfigureAwait(false);
            var ceData = await ceResponse.Content.ReadAsStringAsync();
            var ceo = JObject.Parse(ceData);

            var fullVersion = ceo["version"].ToString();

            var nugetVersion = new Version(fullVersion.Split('-')[0]);
            var release = fullVersion.IndexOf("-") > 0 ? fullVersion.Split('-')[1] : "";
            var isPreRelease = (bool)ceo["isPrerelease"];
            var releasenotes = ceo["releaseNotes"].ToString();

            string version = fullVersion;

            return new PackageVersion(packageName, version, releasenotes, content);
        }

        private CompatibleState IsPluginDependencyCompatible(Version xtbDependencyVersion)
        {
            var hostVersion = interaction.HostVersion;
            if (xtbDependencyVersion >= MinCompatibleVersion
                && xtbDependencyVersion <= hostVersion)
            {
                return CompatibleState.Compatible;
            }

            if (xtbDependencyVersion < MinCompatibleVersion)
            {
                return CompatibleState.DoesntFitMinimumVersion;
            }

            if (xtbDependencyVersion > hostVersion)
            {
                return CompatibleState.RequireNewVersionOfXtb;
            }

            return CompatibleState.Other;
        }

        #endregion Methods
    }
}