using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Reflection;
using System.Windows.Forms;
using XrmToolBox.Core.Plugins;
using XrmToolBox.Extensibility.Interfaces;
using XrmToolBox.Extensibility.Manifest;
using XrmToolBox.New;

namespace XrmToolBox
{
    public class PluginManagerExtended : MarshalByRefObject
    {
        private static PluginManagerExtended instance;
        private readonly PluginCatalogService catalogService = new PluginCatalogService();

        private PluginManagerExtended()
        {
            catalogService.PluginsListUpdated += (s, e) => PluginsListUpdated?.Invoke(this, e);
        }

        public event EventHandler PluginsListUpdated;

        public static PluginManagerExtended Instance => instance ?? (instance = new PluginManagerExtended());

        public bool IsWatchingForNewPlugins
        {
            get => catalogService.IsWatchingForNewPlugins;
            set => catalogService.IsWatchingForNewPlugins = value;
        }

        /// <summary>
        /// Contains all the info of plugins installed and the list of assemblies in the Plugins folder.
        /// </summary>
        public Manifest Manifest
        {
            get => catalogService.Manifest;
            set => catalogService.Manifest = value;
        }

        /// <summary>
        /// [DEPRECATED] This property should not be used anymore; it was replace by <see cref="PluginsExt"/>.
        /// </summary>
        /// <remarks>Actually, it looks like this is required since this is populated when calling ComposeParts. - Daryl LaBar</remarks>
        [Obsolete]
        [ImportMany(AllowRecomposition = true)]
        public IEnumerable<Lazy<IXrmToolBoxPlugin, IPluginMetadata>> Plugins
        {
            get => catalogService.Plugins;
            set => catalogService.Plugins = value;
        }

        /// <summary>
        /// Contains all the info of plugins installed and a factory method to create each plugin when needed.
        /// </summary>
        public IReadOnlyCollection<Lazy<IXrmToolBoxPlugin, IPluginMetadataExt>> PluginsExt
        {
            get => catalogService.PluginsExt;
            set => catalogService.PluginsExt = value;
        }

        /// <summary>
        /// [DEPRECATED] This property should not be used anymore; it was replace by <see cref="ValidatedPluginsExt"/>.
        /// </summary>
        public IEnumerable<Lazy<IXrmToolBoxPlugin, IPluginMetadata>> ValidatedPlugins => catalogService.ValidatedPlugins;

        public IEnumerable<Lazy<IXrmToolBoxPlugin, IPluginMetadataExt>> ValidatedPluginsExt => catalogService.ValidatedPluginsExt;

        public Dictionary<string, string> ValidationErrors
        {
            get => catalogService.ValidationErrors;
            set => catalogService.ValidationErrors = value;
        }

        public void Initialize(Form parentForm)
        {
            try
            {
                catalogService.Initialize(watchForChanges: true, synchronizingObject: parentForm);
            }
            catch (ReflectionTypeLoadException)
            {
                using (var ipForm = new InvalidPluginsForm(ValidationErrors))
                {
                    ipForm.TopMost = true;
                    ipForm.ShowDialog();
                }
                throw;
            }
        }

        public void Recompose()
        {
            try
            {
                catalogService.Recompose();
            }
            catch (ReflectionTypeLoadException)
            {
                var ipForm = new InvalidPluginsForm(ValidationErrors) { TopMost = true };
                ipForm.ShowDialog();
            }
        }

        public void ValidatePlugins()
        {
            catalogService.ValidatePlugins();
        }
    }
}