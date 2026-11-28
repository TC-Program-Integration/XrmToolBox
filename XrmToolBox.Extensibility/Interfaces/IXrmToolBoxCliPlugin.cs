using McTools.Xrm.Connection;
using Microsoft.Xrm.Sdk;
using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace XrmToolBox.Extensibility.Interfaces
{
    /// <summary>
    /// Describes an option accepted by a CLI plugin command.
    /// </summary>
    public class CliOptionDescriptor
    {
        public string Name { get; set; }

        public string ShortName { get; set; }

        public string Description { get; set; }

        public string ValueName { get; set; }

        public bool Required { get; set; }

        public bool IsFlag { get; set; }

        public string DefaultValue { get; set; }
    }

    /// <summary>
    /// Describes a subcommand exposed by an <see cref="IXrmToolBoxCliPlugin"/>.
    /// </summary>
    public class CliCommandDescriptor
    {
        public string Name { get; set; }

        public string Description { get; set; }

        public bool RequiresConnection { get; set; } = true;

        public IReadOnlyList<CliOptionDescriptor> Options { get; set; } = Array.Empty<CliOptionDescriptor>();

        public IReadOnlyList<string> Examples { get; set; } = Array.Empty<string>();
    }

    /// <summary>
    /// Execution context provided to a plugin running under the XrmToolBox CLI host.
    /// </summary>
    public class CliExecutionContext
    {
        public IOrganizationService Service { get; set; }

        public ConnectionDetail ConnectionDetail { get; set; }

        public IReadOnlyList<ConnectionDetail> AdditionalConnections { get; set; } = Array.Empty<ConnectionDetail>();

        public string Command { get; set; }

        public IReadOnlyDictionary<string, string> Options { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public IReadOnlyList<string> Arguments { get; set; } = Array.Empty<string>();

        public string RawPayload { get; set; }

        public bool JsonOutput { get; set; }

        public bool Quiet { get; set; }

        public bool Verbose { get; set; }

        public TextWriter Output { get; set; }

        public TextWriter Error { get; set; }

        public TextReader Input { get; set; }

        public CliOutputFormat OutputFormat { get; set; } = CliOutputFormat.Table;

        public bool NonInteractive { get; set; }

        public bool AutoConfirm { get; set; }

        public string ConfirmText { get; set; }

        public bool InteractiveRequested { get; set; }

        public ICliInteraction Interaction { get; set; }

        public LogManager Logger { get; set; }

        public Action<string, int?> ReportProgress { get; set; }

        public Func<string, CancellationToken, Task<bool>> ConnectHandler { get; set; }

        public Func<string, CancellationToken, Task<bool>> SwitchConnectionHandler { get; set; }

        /// <summary>
        /// True when structured JSON output was requested via --json or --format json.
        /// </summary>
        public bool IsJsonOutput =>
            JsonOutput ||
            OutputFormat == CliOutputFormat.Json ||
            Interaction?.OutputFormat == CliOutputFormat.Json;

        /// <summary>
        /// Returns the first non-whitespace value matching any long or short option name.
        /// </summary>
        public string GetOption(params string[] names)
        {
            if (Options == null || names == null)
            {
                return null;
            }

            foreach (var name in names)
            {
                if (!string.IsNullOrWhiteSpace(name) &&
                    Options.TryGetValue(name, out var value) &&
                    !string.IsNullOrWhiteSpace(value))
                {
                    return value;
                }
            }

            return null;
        }

        /// <summary>
        /// Evaluates a boolean flag option, honoring explicit false values (e.g., --flag=false).
        /// </summary>
        public bool GetFlag(params string[] names)
        {
            if (Options == null || names == null)
            {
                return false;
            }

            foreach (var name in names)
            {
                if (string.IsNullOrWhiteSpace(name) || !Options.TryGetValue(name, out var raw))
                {
                    continue;
                }

                if (string.IsNullOrWhiteSpace(raw) ||
                    string.Equals(raw.Trim(), "true", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(raw.Trim(), "1", StringComparison.Ordinal) ||
                    string.Equals(raw.Trim(), "yes", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                if (string.Equals(raw.Trim(), "false", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(raw.Trim(), "0", StringComparison.Ordinal) ||
                    string.Equals(raw.Trim(), "no", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                throw new ArgumentException($"Invalid boolean value '{raw}' for option '--{name}'.");
            }

            return false;
        }

        /// <summary>
        /// Returns a non-blank environment display name safe for confirmation prompts.
        /// </summary>
        public string GetSafeEnvironmentName(string fallback = "this environment")
        {
            var candidates = new[]
            {
                ConnectionDetail?.ConnectionName,
                ConnectionDetail?.OrganizationFriendlyName,
                ConnectionDetail?.Organization,
                ConnectionDetail?.WebApplicationUrl,
                ConnectionDetail?.OriginalUrl
            };

            foreach (var candidate in candidates)
            {
                if (!string.IsNullOrWhiteSpace(candidate))
                {
                    return candidate.Trim();
                }
            }

            return fallback;
        }

        /// <summary>
        /// Ensures an organization connection is active, prompting or connecting via the XrmToolBox CLI host if needed.
        /// </summary>
        public Task<bool> EnsureConnectedAsync(string reason = null, CancellationToken cancellationToken = default)
        {
            if (Service != null)
            {
                return Task.FromResult(true);
            }

            if (ConnectHandler == null)
            {
                return Task.FromResult(false);
            }

            return ConnectHandler(reason, cancellationToken);
        }

        /// <summary>
        /// Connects or switches the active organization connection via the XrmToolBox CLI host.
        /// </summary>
        public Task<bool> SwitchConnectionAsync(string targetConnection = null, CancellationToken cancellationToken = default)
        {
            if (SwitchConnectionHandler == null)
            {
                return Task.FromResult(false);
            }

            return SwitchConnectionHandler(targetConnection, cancellationToken);
        }
    }

    /// <summary>
    /// Optional interface implemented by XrmToolBox plugins to expose first-class headless CLI commands.
    /// </summary>
    public interface IXrmToolBoxCliPlugin
    {
        /// <summary>
        /// Canonical CLI command name used to invoke this plugin (for example, "sample-tool").
        /// </summary>
        string CliCommandName { get; }

        /// <summary>
        /// Returns descriptors for the subcommands supported by this plugin.
        /// </summary>
        IReadOnlyList<CliCommandDescriptor> GetCliCommands();

        /// <summary>
        /// Executes the requested plugin CLI command headlessly.
        /// </summary>
        Task<int> ExecuteCliAsync(CliExecutionContext context, CancellationToken cancellationToken);
    }

    /// <summary>
    /// Optional extension of <see cref="IXrmToolBoxCliPlugin"/> for plugins providing a full interactive terminal workflow
    /// alongside their Windows Forms UI.
    /// </summary>
    public interface IXrmToolBoxInteractiveCliPlugin : IXrmToolBoxCliPlugin
    {
        /// <summary>
        /// Runs an interactive guided CLI session using <see cref="CliExecutionContext.Interaction"/>.
        /// </summary>
        Task<int> RunInteractiveAsync(CliExecutionContext context, CancellationToken cancellationToken);
    }

    /// <summary>
    /// Resolves CLI support from a loaded plugin instance, supporting both direct
    /// <see cref="IXrmToolBoxCliPlugin"/> implementations and metadata-declared static workflow types
    /// marked with <see cref="PartNotDiscoverableAttribute"/> for compatibility with upstream XrmToolBox hosts.
    /// </summary>
    public static class CliPluginResolver
    {
        public const string CliCommandNameMetadataKey = "CliCommandName";
        public const string CliWorkflowTypeMetadataKey = "CliWorkflowType";

        public static bool TryResolve(object pluginInstance, out IXrmToolBoxCliPlugin cliPlugin)
        {
            if (pluginInstance == null)
            {
                cliPlugin = null;
                return false;
            }

            if (pluginInstance is IXrmToolBoxCliPlugin directCli)
            {
                cliPlugin = directCli;
                return true;
            }

            var pluginType = pluginInstance.GetType();
            string cliCommandName = null;
            string workflowTypeName = null;

            foreach (var attr in pluginType.GetCustomAttributes(typeof(ExportMetadataAttribute), inherit: true))
            {
                if (!(attr is ExportMetadataAttribute meta))
                {
                    continue;
                }

                if (string.Equals(meta.Name, CliCommandNameMetadataKey, StringComparison.Ordinal))
                {
                    cliCommandName = meta.Value as string;
                }
                else if (string.Equals(meta.Name, CliWorkflowTypeMetadataKey, StringComparison.Ordinal))
                {
                    workflowTypeName = meta.Value as string;
                }
            }

            if (string.IsNullOrWhiteSpace(workflowTypeName))
            {
                cliPlugin = null;
                return false;
            }

            var workflowType = pluginType.Assembly.GetType(workflowTypeName, throwOnError: false, ignoreCase: false)
                ?? Type.GetType(workflowTypeName, throwOnError: false);
            if (workflowType == null)
            {
                cliPlugin = null;
                return false;
            }

            if (string.IsNullOrWhiteSpace(cliCommandName))
            {
                cliCommandName = ReadStaticCliCommandName(workflowType);
            }

            if (string.IsNullOrWhiteSpace(cliCommandName))
            {
                cliPlugin = null;
                return false;
            }

            var getCommandsMethod = FindStaticMethod(
                workflowType,
                "GetCommands",
                "GetCliCommands",
                Type.EmptyTypes,
                returnType => typeof(IReadOnlyList<CliCommandDescriptor>).IsAssignableFrom(returnType));
            var executeMethod = FindStaticMethod(
                workflowType,
                "ExecuteAsync",
                "ExecuteCliAsync",
                new[] { typeof(CliExecutionContext), typeof(CancellationToken) },
                returnType => returnType == typeof(Task<int>));
            var runInteractiveMethod = FindStaticMethod(
                workflowType,
                "RunInteractiveAsync",
                null,
                new[] { typeof(CliExecutionContext), typeof(CancellationToken) },
                returnType => returnType == typeof(Task<int>));

            if (getCommandsMethod == null || executeMethod == null)
            {
                cliPlugin = null;
                return false;
            }

            Func<IReadOnlyList<CliCommandDescriptor>> getCommands;
            Func<CliExecutionContext, CancellationToken, Task<int>> executeAsync;
            Func<CliExecutionContext, CancellationToken, Task<int>> runInteractiveAsync = null;

            try
            {
                getCommands = (Func<IReadOnlyList<CliCommandDescriptor>>)Delegate.CreateDelegate(
                    typeof(Func<IReadOnlyList<CliCommandDescriptor>>),
                    getCommandsMethod);
                executeAsync = (Func<CliExecutionContext, CancellationToken, Task<int>>)Delegate.CreateDelegate(
                    typeof(Func<CliExecutionContext, CancellationToken, Task<int>>),
                    executeMethod);
                if (runInteractiveMethod != null)
                {
                    runInteractiveAsync = (Func<CliExecutionContext, CancellationToken, Task<int>>)Delegate.CreateDelegate(
                        typeof(Func<CliExecutionContext, CancellationToken, Task<int>>),
                        runInteractiveMethod);
                }
            }
            catch (ArgumentException)
            {
                cliPlugin = null;
                return false;
            }

            var normalizedCommandName = cliCommandName.Trim();
            cliPlugin = runInteractiveAsync != null
                ? new MetadataInteractiveCliPluginAdapter(normalizedCommandName, getCommands, executeAsync, runInteractiveAsync)
                : new MetadataCliPluginAdapter(normalizedCommandName, getCommands, executeAsync);
            return true;
        }

        private static string ReadStaticCliCommandName(Type workflowType)
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            var prop = workflowType.GetProperty("CliCommandName", flags);
            if (prop != null && prop.PropertyType == typeof(string) && prop.GetIndexParameters().Length == 0)
            {
                return prop.GetValue(null, null) as string;
            }

            var field = workflowType.GetField("CliCommandName", flags);
            if (field != null && field.FieldType == typeof(string))
            {
                return field.GetValue(null) as string;
            }

            return null;
        }

        private static MethodInfo FindStaticMethod(
            Type workflowType,
            string primaryName,
            string fallbackName,
            Type[] parameterTypes,
            Func<Type, bool> returnTypePredicate)
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

            foreach (var name in new[] { primaryName, fallbackName })
            {
                if (string.IsNullOrEmpty(name))
                {
                    continue;
                }

                var method = workflowType.GetMethod(name, flags, null, parameterTypes, null);
                if (method != null && returnTypePredicate(method.ReturnType))
                {
                    return method;
                }
            }

            return null;
        }

        private class MetadataCliPluginAdapter : IXrmToolBoxCliPlugin
        {
            private readonly Func<IReadOnlyList<CliCommandDescriptor>> getCommands;
            private readonly Func<CliExecutionContext, CancellationToken, Task<int>> executeAsync;

            public MetadataCliPluginAdapter(
                string cliCommandName,
                Func<IReadOnlyList<CliCommandDescriptor>> getCommands,
                Func<CliExecutionContext, CancellationToken, Task<int>> executeAsync)
            {
                CliCommandName = cliCommandName;
                this.getCommands = getCommands;
                this.executeAsync = executeAsync;
            }

            public string CliCommandName { get; }

            public IReadOnlyList<CliCommandDescriptor> GetCliCommands() => getCommands();

            public Task<int> ExecuteCliAsync(CliExecutionContext context, CancellationToken cancellationToken) =>
                executeAsync(context, cancellationToken);
        }

        private sealed class MetadataInteractiveCliPluginAdapter : MetadataCliPluginAdapter, IXrmToolBoxInteractiveCliPlugin
        {
            private readonly Func<CliExecutionContext, CancellationToken, Task<int>> runInteractiveAsync;

            public MetadataInteractiveCliPluginAdapter(
                string cliCommandName,
                Func<IReadOnlyList<CliCommandDescriptor>> getCommands,
                Func<CliExecutionContext, CancellationToken, Task<int>> executeAsync,
                Func<CliExecutionContext, CancellationToken, Task<int>> runInteractiveAsync)
                : base(cliCommandName, getCommands, executeAsync)
            {
                this.runInteractiveAsync = runInteractiveAsync;
            }

            public Task<int> RunInteractiveAsync(CliExecutionContext context, CancellationToken cancellationToken) =>
                runInteractiveAsync(context, cancellationToken);
        }
    }
}
