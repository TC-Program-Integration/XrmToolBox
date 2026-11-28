using McTools.Xrm.Connection;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;
using System.Xml.Serialization;
using XrmToolBox.Extensibility;

namespace XrmToolBox.Core.Configuration
{
    [XmlType("MostRecentlyUsedItem")]
    public class MostRecentlyUsedEntry
    {
        public string ConnectionFileName { get; set; }
        public Guid ConnectionId { get; set; }
        public string ConnectionName { get; set; }
        public DateTime Date { get; set; }
        public string PluginName { get; set; }
    }

    /// <summary>
    /// Reads and updates XrmToolBox.Mru.xml using the exact XML schema expected by desktop XrmToolBox.
    /// </summary>
    public class MostRecentlyUsedService
    {
        private readonly XrmToolBoxSettingsService settingsService;
        private readonly string mruFilePath;

        public MostRecentlyUsedService(XrmToolBoxSettingsService settingsService = null, string mruFilePath = null)
        {
            this.settingsService = settingsService ?? new XrmToolBoxSettingsService();
            this.mruFilePath = mruFilePath;
        }

        public string MruFilePath =>
            mruFilePath ?? Path.Combine(Paths.SettingsPath, "XrmToolBox.Mru.xml");

        public List<MostRecentlyUsedEntry> Load()
        {
            var path = MruFilePath;
            if (!File.Exists(path))
            {
                return new List<MostRecentlyUsedEntry>();
            }

            var serializer = CreateSerializer();
            using (var stream = File.OpenRead(path))
            {
                return (List<MostRecentlyUsedEntry>)serializer.Deserialize(stream) ?? new List<MostRecentlyUsedEntry>();
            }
        }

        public void Save(List<MostRecentlyUsedEntry> items)
        {
            var list = items != null
                ? new List<MostRecentlyUsedEntry>(items)
                : new List<MostRecentlyUsedEntry>();

            var maxCount = Math.Max(0, settingsService.Load().MruItemsToDisplay);
            list = list.OrderBy(i => i.Date).ToList();
            if (list.Count > maxCount)
            {
                list.RemoveRange(0, list.Count - maxCount);
            }

            var path = MruFilePath;
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var serializer = CreateSerializer();
            using (var writer = new XmlTextWriter(path, Encoding.UTF8) { Formatting = Formatting.Indented })
            {
                serializer.Serialize(writer, list);
            }
        }

        public void RecordUsage(string pluginName, ConnectionDetail connection = null, string connectionFileName = null)
        {
            if (string.IsNullOrWhiteSpace(pluginName))
            {
                return;
            }

            var settings = settingsService.Load();
            var connId = connection?.ConnectionId ?? Guid.Empty;
            if (settings.DoNotRememberPluginsWithoutConnection && connId == Guid.Empty)
            {
                return;
            }

            List<MostRecentlyUsedEntry> items;
            try
            {
                items = Load();
            }
            catch
            {
                items = new List<MostRecentlyUsedEntry>();
            }

            var existing = items.FirstOrDefault(i =>
                string.Equals(i.PluginName, pluginName, StringComparison.OrdinalIgnoreCase) &&
                i.ConnectionId == connId);

            if (existing != null)
            {
                existing.Date = DateTime.Now;
                if (!string.IsNullOrWhiteSpace(connection?.ConnectionName))
                {
                    existing.ConnectionName = connection.ConnectionName;
                }
                if (!string.IsNullOrWhiteSpace(connectionFileName ?? connection?.ParentConnectionFile?.Name))
                {
                    existing.ConnectionFileName = connectionFileName ?? connection.ParentConnectionFile.Name;
                }
            }
            else
            {
                items.Add(new MostRecentlyUsedEntry
                {
                    PluginName = pluginName,
                    ConnectionId = connId,
                    ConnectionName = connection?.ConnectionName,
                    ConnectionFileName = connectionFileName ?? connection?.ParentConnectionFile?.Name,
                    Date = DateTime.Now
                });
            }

            Save(items);
        }

        private static XmlSerializer CreateSerializer()
        {
            return new XmlSerializer(
                typeof(List<MostRecentlyUsedEntry>),
                new XmlRootAttribute("ArrayOfMostRecentlyUsedItem") { Namespace = string.Empty });
        }
    }
}
