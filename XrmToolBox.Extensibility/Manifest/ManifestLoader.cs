#region File header

// Project / File: XrmToolBox / XrmToolBox.Extensibility / ManifestLoader.cs
//         Author: Ahmed Elsawalhy (yagasoft.com)
//   Contributors:
//        Version: 1.2021.12.53
//        Created: 2021 / 09 / 19

#endregion

#region Imports

using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.ComponentModel.Composition.Hosting;
using System.IO;
using System.Linq;
using System.Reflection;
using XrmToolBox.Extensibility.Interfaces;

#endregion

namespace XrmToolBox.Extensibility.Manifest
{
    public static class ManifestLoader
    {
        public const string ManifestFilename = "manifest.json";

        private static readonly object CacheLock = new object();
        private static string cachedManifestPath;
        private static Manifest cachedManifest;
        private static DateTime latestModifiedDateUtc;

        public static Manifest CreateEmptyManifest()
        {
            return new Manifest();
        }

        public static Manifest CreateManifest(IReadOnlyCollection<Lazy<IXrmToolBoxPlugin, IPluginMetadata>> composition,
            DirectoryCatalog catalogue)
        {
            return CreateManifest(composition, catalogue?.LoadedFiles);
        }

        public static Manifest CreateManifest(
            IReadOnlyCollection<Lazy<IXrmToolBoxPlugin, IPluginMetadata>> composition,
            IEnumerable<string> loadedFiles,
            Action<string, Exception> onPluginError = null)
        {
            // TODO - use a lightweight auto-mapper to quickly map similarly named properties without the need for maintaining this part of the code
            var errorLock = new object();
            var pluginMetadata = (composition ?? Array.Empty<Lazy<IXrmToolBoxPlugin, IPluginMetadata>>())
                .AsParallel()
                .Select(p =>
                {
                    try
                    {
                        var supportsCli = CliPluginResolver.TryResolve(p.Value, out var cliPlugin);
                        return new PluginMetadata
                        {
                            BackgroundColor = p.Metadata.BackgroundColor,
                            BigImageBase64 = p.Metadata.BigImageBase64,
                            Description = p.Metadata.Description,
                            Name = p.Metadata.Name,
                            PrimaryFontColor = p.Metadata.PrimaryFontColor,
                            SecondaryFontColor = p.Metadata.SecondaryFontColor,
                            SmallImageBase64 = p.Metadata.SmallImageBase64,
                            Company = p.Value.GetCompany(),
                            Version = p.Value.GetVersion(),
                            Id = p.Value is PluginBase pb ? pb.GetId() : Guid.Empty,
                            PluginType = p.Value.GetType().FullName,
                            AssemblyQualifiedName = p.Value.GetType().Assembly.FullName,
                            AssemblyFilename = p.Value.GetType().Assembly.Location,
                            Interfaces = p.Value.GetType().GetInterfaces().Select(i => i.Name).ToArray(),
                            SupportsCli = supportsCli,
                            SupportsInteractiveCli = cliPlugin is IXrmToolBoxInteractiveCliPlugin,
                            CliCommandName = cliPlugin?.CliCommandName
                        };
                    }
                    catch (Exception ex) when (onPluginError != null)
                    {
                        string pluginKey = null;
                        try
                        {
                            pluginKey = p?.Metadata?.Name;
                        }
                        catch
                        {
                        }

                        if (string.IsNullOrWhiteSpace(pluginKey))
                        {
                            pluginKey = "unknown";
                        }

                        lock (errorLock)
                        {
                            onPluginError(pluginKey, ex);
                        }

                        return null;
                    }
                })
                .Where(m => m != null)
                .ToArray();

            return
                new Manifest
                {
                    CliMetadataVersion = Manifest.CurrentCliMetadataVersion,
                    ScannedAssemblies = (loadedFiles ?? Enumerable.Empty<string>())
                        .Select(f =>
                        new AssemblyInfo
                        {
                            Name = f,
                            Version = AssemblyName.GetAssemblyName(f).Version.ToString()
                        }).ToArray(),
                    PluginMetadata = pluginMetadata
                };
        }

        public static Manifest LoadDefaultManifest()
        {
            var manifestPath = Path.GetFullPath(Path.Combine(Paths.PluginsPath, ManifestFilename));
            if (!File.Exists(manifestPath))
            {
                return CreateEmptyManifest();
            }

            lock (CacheLock)
            {
                var modifiedUtc = File.GetLastWriteTimeUtc(manifestPath);
                if (cachedManifest != null &&
                    string.Equals(cachedManifestPath, manifestPath, StringComparison.OrdinalIgnoreCase) &&
                    modifiedUtc == latestModifiedDateUtc)
                {
                    return cachedManifest;
                }

                var manifestRaw = File.ReadAllText(manifestPath);
                cachedManifest = JsonConvert.DeserializeObject<Manifest>(manifestRaw) ?? CreateEmptyManifest();
                cachedManifestPath = manifestPath;
                latestModifiedDateUtc = modifiedUtc;

                return cachedManifest;
            }
        }

        public static IReadOnlyCollection<Lazy<IXrmToolBoxPlugin, IPluginMetadataExt>> LoadPlugins(Manifest manifest)
		{
            return LoadPlugins<IPluginMetadataExt>(manifest);
        }

        public static IReadOnlyCollection<Lazy<IXrmToolBoxPlugin, TPluginsMetadata>> LoadPlugins<TPluginsMetadata>(Manifest manifest)
			where TPluginsMetadata : IPluginMetadata
		{
            return (manifest?.PluginMetadata ?? Array.Empty<PluginMetadata>())
                .Select(p =>
                    new Lazy<IXrmToolBoxPlugin, TPluginsMetadata>(
                        () =>
                        {
                            var assembly = AppDomain.CurrentDomain.GetAssemblies()
                                .FirstOrDefault(a => a.FullName == p.AssemblyQualifiedName);

                            if (assembly == null)
                            {
                                if (string.IsNullOrEmpty(p.AssemblyFilename) || !File.Exists(p.AssemblyFilename))
                                {
                                    throw new FileNotFoundException($"Plugin assembly not found: {p.AssemblyFilename}", p.AssemblyFilename);
                                }

                                assembly = Assembly.LoadFrom(p.AssemblyFilename);
                            }

                            return Activator.CreateInstance(assembly.GetType(p.PluginType)) as IXrmToolBoxPlugin;
                        },
                        (TPluginsMetadata)(object)p)).ToArray();
        }

        public static IReadOnlyCollection<Lazy<IXrmToolBoxPlugin, IPluginMetadataExt>> LoadPluginsDefault()
        {
            return LoadPlugins(LoadDefaultManifest());
        }

        public static Manifest ReadManifest()
        {
            var manifestPath = Path.Combine(Paths.PluginsPath, ManifestFilename);
            var manifestRaw = File.ReadAllText(manifestPath);
            return JsonConvert.DeserializeObject<Manifest>(manifestRaw);
        }

        public static void SaveManifest(Manifest manifest)
        {
            var manifestPath = Path.GetFullPath(Path.Combine(Paths.PluginsPath, ManifestFilename));
            var s = JsonConvert.SerializeObject(manifest);
            File.WriteAllText(manifestPath, s);

            lock (CacheLock)
            {
                cachedManifest = manifest;
                cachedManifestPath = manifestPath;
                latestModifiedDateUtc = File.GetLastWriteTimeUtc(manifestPath);
            }
        }
    }

    public class AssemblyInfo
    {
        public string Name { get; set; }
        public string Version { get; set; }
    }
}