using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using XrmToolBox.Extensibility;
using XrmToolBox.ToolLibrary.AppCode;

namespace XrmToolBox.Core.Configuration
{
    public class CoreSettingsSnapshot
    {
        public string RepositoryUrl { get; set; } = "https://www.xrmtoolbox.com/_api/mctools_plugins";
        public string AdditionalRepositories { get; set; }
        public string NugetSourceUrl { get; set; } = "https://api-v2v3search-0.nuget.org";
        public int MostRatedMinNumberOfVotes { get; set; } = 10;
        public decimal MostRatedMinRatingAverage { get; set; } = 4.5m;
        public bool ReuseConnections { get; set; }
        public bool MergeConnectionFiles { get; set; }
        public LogManager.Level LogLevel { get; set; } = LogManager.Level.Warning;
        public int LogRetentionInDays { get; set; }
        public bool UseCustomProxy { get; set; }
        public bool UseInternetExplorerProxy { get; set; }
        public string ProxyAddress { get; set; }
        public bool ByPassProxyOnLocal { get; set; }
        public bool UseDefaultCredentials { get; set; }
        public string UserName { get; set; }
        public string Password { get; set; }
        public List<string> HiddenPlugins { get; set; } = new List<string>();
        public string LastConnection { get; set; }
        public string LastPlugin { get; set; }
        public bool RememberSession { get; set; }
        public bool OptinForApplicationInsights { get; set; } = true;
        public bool ConnectionControlsAllowPreReleaseUpdates { get; set; }
        public int MruItemsToDisplay { get; set; } = 10;
        public bool DoNotRememberPluginsWithoutConnection { get; set; }

        public ToolLibrarySettings ToToolLibrarySettings()
        {
            return new ToolLibrarySettings
            {
                RepositoryUrl = RepositoryUrl,
                AdditionalRepositories = AdditionalRepositories,
                NugetSourceUrl = NugetSourceUrl,
                MostRatedMinNumberOfVotes = MostRatedMinNumberOfVotes,
                MostRatedMinRatingAverage = MostRatedMinRatingAverage,
                UseCustomProxy = UseCustomProxy,
                UseInternetExplorerProxy = UseInternetExplorerProxy,
                ProxyAddress = ProxyAddress,
                ByPassProxyOnLocal = ByPassProxyOnLocal,
                UseDefaultCredentials = UseDefaultCredentials,
                UserName = UserName,
                Password = Password
            };
        }
    }

    /// <summary>
    /// Reads and updates XrmToolBox.Settings.xml without dropping GUI-specific elements such as FormSize or DockState.
    /// </summary>
    public class XrmToolBoxSettingsService
    {
        private readonly string settingsFilePath;

        public XrmToolBoxSettingsService(string settingsFilePath = null)
        {
            this.settingsFilePath = settingsFilePath;
        }

        public string SettingsFilePath =>
            settingsFilePath ?? Path.Combine(Paths.SettingsPath, "XrmToolBox.Settings.xml");

        public CoreSettingsSnapshot Load()
        {
            var snapshot = new CoreSettingsSnapshot();
            var path = SettingsFilePath;
            if (!File.Exists(path))
            {
                return snapshot;
            }

            var doc = XDocument.Load(path);
            var root = doc.Root;
            if (root == null)
            {
                return snapshot;
            }

            snapshot.RepositoryUrl = ReadString(root, nameof(snapshot.RepositoryUrl), snapshot.RepositoryUrl);
            snapshot.AdditionalRepositories = ReadString(root, nameof(snapshot.AdditionalRepositories), snapshot.AdditionalRepositories);
            snapshot.NugetSourceUrl = ReadString(root, nameof(snapshot.NugetSourceUrl), snapshot.NugetSourceUrl);
            snapshot.MostRatedMinNumberOfVotes = ReadInt(root, nameof(snapshot.MostRatedMinNumberOfVotes), snapshot.MostRatedMinNumberOfVotes);
            snapshot.MostRatedMinRatingAverage = ReadDecimal(root, nameof(snapshot.MostRatedMinRatingAverage), snapshot.MostRatedMinRatingAverage);
            snapshot.ReuseConnections = ReadBool(root, nameof(snapshot.ReuseConnections), snapshot.ReuseConnections);
            snapshot.MergeConnectionFiles = ReadBool(root, nameof(snapshot.MergeConnectionFiles), snapshot.MergeConnectionFiles);
            snapshot.LogLevel = ReadEnum(root, nameof(snapshot.LogLevel), snapshot.LogLevel);
            snapshot.LogRetentionInDays = ReadInt(root, nameof(snapshot.LogRetentionInDays), snapshot.LogRetentionInDays);
            snapshot.UseCustomProxy = ReadBool(root, nameof(snapshot.UseCustomProxy), snapshot.UseCustomProxy);
            snapshot.UseInternetExplorerProxy = ReadBool(root, nameof(snapshot.UseInternetExplorerProxy), snapshot.UseInternetExplorerProxy);
            snapshot.ProxyAddress = ReadString(root, nameof(snapshot.ProxyAddress), snapshot.ProxyAddress);
            snapshot.ByPassProxyOnLocal = ReadBool(root, nameof(snapshot.ByPassProxyOnLocal), snapshot.ByPassProxyOnLocal);
            snapshot.UseDefaultCredentials = ReadBool(root, nameof(snapshot.UseDefaultCredentials), snapshot.UseDefaultCredentials);
            snapshot.UserName = ReadString(root, nameof(snapshot.UserName), snapshot.UserName);
            snapshot.Password = ReadString(root, nameof(snapshot.Password), snapshot.Password);
            snapshot.LastConnection = ReadString(root, nameof(snapshot.LastConnection), snapshot.LastConnection);
            snapshot.LastPlugin = ReadString(root, nameof(snapshot.LastPlugin), snapshot.LastPlugin);
            snapshot.RememberSession = ReadBool(root, nameof(snapshot.RememberSession), snapshot.RememberSession);
            snapshot.OptinForApplicationInsights = ReadBool(root, nameof(snapshot.OptinForApplicationInsights), snapshot.OptinForApplicationInsights);
            snapshot.ConnectionControlsAllowPreReleaseUpdates = ReadBool(root, nameof(snapshot.ConnectionControlsAllowPreReleaseUpdates), snapshot.ConnectionControlsAllowPreReleaseUpdates);
            snapshot.MruItemsToDisplay = ReadInt(root, nameof(snapshot.MruItemsToDisplay), snapshot.MruItemsToDisplay);
            snapshot.DoNotRememberPluginsWithoutConnection = ReadBool(root, nameof(snapshot.DoNotRememberPluginsWithoutConnection), snapshot.DoNotRememberPluginsWithoutConnection);

            var hiddenNode = root.Element("HiddenPlugins");
            if (hiddenNode != null)
            {
                snapshot.HiddenPlugins = hiddenNode.Elements("string")
                    .Select(e => e.Value)
                    .Where(v => !string.IsNullOrWhiteSpace(v))
                    .ToList();
            }

            return snapshot;
        }

        public IReadOnlyDictionary<string, string> GetAllValues()
        {
            var s = Load();
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [nameof(s.RepositoryUrl)] = s.RepositoryUrl ?? string.Empty,
                [nameof(s.AdditionalRepositories)] = s.AdditionalRepositories ?? string.Empty,
                [nameof(s.NugetSourceUrl)] = s.NugetSourceUrl ?? string.Empty,
                [nameof(s.MostRatedMinNumberOfVotes)] = s.MostRatedMinNumberOfVotes.ToString(CultureInfo.InvariantCulture),
                [nameof(s.MostRatedMinRatingAverage)] = s.MostRatedMinRatingAverage.ToString(CultureInfo.InvariantCulture),
                [nameof(s.ReuseConnections)] = s.ReuseConnections.ToString(),
                [nameof(s.MergeConnectionFiles)] = s.MergeConnectionFiles.ToString(),
                [nameof(s.LogLevel)] = s.LogLevel.ToString(),
                [nameof(s.LogRetentionInDays)] = s.LogRetentionInDays.ToString(CultureInfo.InvariantCulture),
                [nameof(s.UseCustomProxy)] = s.UseCustomProxy.ToString(),
                [nameof(s.UseInternetExplorerProxy)] = s.UseInternetExplorerProxy.ToString(),
                [nameof(s.ProxyAddress)] = s.ProxyAddress ?? string.Empty,
                [nameof(s.ByPassProxyOnLocal)] = s.ByPassProxyOnLocal.ToString(),
                [nameof(s.UseDefaultCredentials)] = s.UseDefaultCredentials.ToString(),
                [nameof(s.UserName)] = s.UserName ?? string.Empty,
                [nameof(s.Password)] = string.IsNullOrEmpty(s.Password) ? string.Empty : "***",
                [nameof(s.LastConnection)] = s.LastConnection ?? string.Empty,
                [nameof(s.LastPlugin)] = s.LastPlugin ?? string.Empty,
                [nameof(s.RememberSession)] = s.RememberSession.ToString(),
                [nameof(s.OptinForApplicationInsights)] = s.OptinForApplicationInsights.ToString(),
                [nameof(s.ConnectionControlsAllowPreReleaseUpdates)] = s.ConnectionControlsAllowPreReleaseUpdates.ToString(),
                [nameof(s.MruItemsToDisplay)] = s.MruItemsToDisplay.ToString(CultureInfo.InvariantCulture),
                [nameof(s.DoNotRememberPluginsWithoutConnection)] = s.DoNotRememberPluginsWithoutConnection.ToString(),
                [nameof(s.HiddenPlugins)] = string.Join(", ", s.HiddenPlugins)
            };
        }

        public bool TryGetValue(string key, out string value)
        {
            return GetAllValues().TryGetValue(key, out value);
        }

        public void SetValue(string key, string value)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                throw new ArgumentException("Setting key cannot be empty.", nameof(key));
            }

            var canonical = ResolveCanonicalKey(key);
            if (canonical == null)
            {
                throw new ArgumentException($"Unknown or unsupported setting key '{key}'.", nameof(key));
            }

            ValidateValue(canonical, value);

            var path = SettingsFilePath;
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            XDocument doc = File.Exists(path)
                ? XDocument.Load(path)
                : new XDocument(new XElement("Options"));

            if (doc.Root == null)
            {
                doc.Add(new XElement("Options"));
            }

            var root = doc.Root;
            if (canonical == nameof(CoreSettingsSnapshot.HiddenPlugins))
            {
                var items = (value ?? string.Empty)
                    .Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(v => v.Trim())
                    .Where(v => v.Length > 0);
                var existing = root.Element("HiddenPlugins");
                if (existing == null)
                {
                    existing = new XElement("HiddenPlugins");
                    root.Add(existing);
                }
                existing.RemoveNodes();
                foreach (var item in items)
                {
                    existing.Add(new XElement("string", item));
                }
            }
            else
            {
                var element = root.Element(canonical);
                if (element == null)
                {
                    root.Add(new XElement(canonical, value ?? string.Empty));
                }
                else
                {
                    element.Value = value ?? string.Empty;
                }
            }

            doc.Save(path);
        }

        private static string ResolveCanonicalKey(string key)
        {
            var known = new[]
            {
                nameof(CoreSettingsSnapshot.RepositoryUrl),
                nameof(CoreSettingsSnapshot.AdditionalRepositories),
                nameof(CoreSettingsSnapshot.NugetSourceUrl),
                nameof(CoreSettingsSnapshot.MostRatedMinNumberOfVotes),
                nameof(CoreSettingsSnapshot.MostRatedMinRatingAverage),
                nameof(CoreSettingsSnapshot.ReuseConnections),
                nameof(CoreSettingsSnapshot.MergeConnectionFiles),
                nameof(CoreSettingsSnapshot.LogLevel),
                nameof(CoreSettingsSnapshot.LogRetentionInDays),
                nameof(CoreSettingsSnapshot.UseCustomProxy),
                nameof(CoreSettingsSnapshot.UseInternetExplorerProxy),
                nameof(CoreSettingsSnapshot.ProxyAddress),
                nameof(CoreSettingsSnapshot.ByPassProxyOnLocal),
                nameof(CoreSettingsSnapshot.UseDefaultCredentials),
                nameof(CoreSettingsSnapshot.UserName),
                nameof(CoreSettingsSnapshot.Password),
                nameof(CoreSettingsSnapshot.LastConnection),
                nameof(CoreSettingsSnapshot.LastPlugin),
                nameof(CoreSettingsSnapshot.RememberSession),
                nameof(CoreSettingsSnapshot.OptinForApplicationInsights),
                nameof(CoreSettingsSnapshot.ConnectionControlsAllowPreReleaseUpdates),
                nameof(CoreSettingsSnapshot.MruItemsToDisplay),
                nameof(CoreSettingsSnapshot.DoNotRememberPluginsWithoutConnection),
                nameof(CoreSettingsSnapshot.HiddenPlugins)
            };

            return known.FirstOrDefault(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
        }

        private static void ValidateValue(string canonicalKey, string value)
        {
            switch (canonicalKey)
            {
                case nameof(CoreSettingsSnapshot.MostRatedMinNumberOfVotes):
                case nameof(CoreSettingsSnapshot.LogRetentionInDays):
                case nameof(CoreSettingsSnapshot.MruItemsToDisplay):
                    if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                    {
                        throw new ArgumentException($"Setting '{canonicalKey}' expects an integer value.");
                    }
                    break;
                case nameof(CoreSettingsSnapshot.MostRatedMinRatingAverage):
                    if (!decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out _))
                    {
                        throw new ArgumentException($"Setting '{canonicalKey}' expects a decimal value.");
                    }
                    break;
                case nameof(CoreSettingsSnapshot.ReuseConnections):
                case nameof(CoreSettingsSnapshot.MergeConnectionFiles):
                case nameof(CoreSettingsSnapshot.UseCustomProxy):
                case nameof(CoreSettingsSnapshot.UseInternetExplorerProxy):
                case nameof(CoreSettingsSnapshot.ByPassProxyOnLocal):
                case nameof(CoreSettingsSnapshot.UseDefaultCredentials):
                case nameof(CoreSettingsSnapshot.RememberSession):
                case nameof(CoreSettingsSnapshot.OptinForApplicationInsights):
                case nameof(CoreSettingsSnapshot.ConnectionControlsAllowPreReleaseUpdates):
                case nameof(CoreSettingsSnapshot.DoNotRememberPluginsWithoutConnection):
                    if (!bool.TryParse(value, out _))
                    {
                        throw new ArgumentException($"Setting '{canonicalKey}' expects 'true' or 'false'.");
                    }
                    break;
                case nameof(CoreSettingsSnapshot.LogLevel):
                    if (!Enum.TryParse<LogManager.Level>(value, true, out _))
                    {
                        throw new ArgumentException($"Setting '{canonicalKey}' expects one of: Verbose, Info, Warning, Error.");
                    }
                    break;
            }
        }

        private static string ReadString(XElement root, string name, string defaultValue)
        {
            var el = root.Element(name);
            return el != null ? el.Value : defaultValue;
        }

        private static int ReadInt(XElement root, string name, int defaultValue)
        {
            var el = root.Element(name);
            return el != null && int.TryParse(el.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : defaultValue;
        }

        private static decimal ReadDecimal(XElement root, string name, decimal defaultValue)
        {
            var el = root.Element(name);
            return el != null && decimal.TryParse(el.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : defaultValue;
        }

        private static bool ReadBool(XElement root, string name, bool defaultValue)
        {
            var el = root.Element(name);
            return el != null && bool.TryParse(el.Value, out var parsed)
                ? parsed
                : defaultValue;
        }

        private static TEnum ReadEnum<TEnum>(XElement root, string name, TEnum defaultValue) where TEnum : struct
        {
            var el = root.Element(name);
            return el != null && Enum.TryParse<TEnum>(el.Value, true, out var parsed)
                ? parsed
                : defaultValue;
        }
    }
}
