using System.Collections.Generic;

namespace XrmToolBox.ToolLibrary.AppCode
{
    public class ToolInstallResult
    {
        public List<string> InstalledPlugins { get; } = new List<string>();

        public List<string> DeferredRestartPlugins { get; } = new List<string>();

        public List<string> Errors { get; } = new List<string>();

        public bool RequiresRestart => DeferredRestartPlugins.Count > 0;

        public bool Succeeded => Errors.Count == 0;
    }

    public class ToolUninstallResult
    {
        public List<string> RemovedFiles { get; } = new List<string>();

        public List<string> DeferredFiles { get; } = new List<string>();

        public List<string> ConflictedSkippedFiles { get; } = new List<string>();

        public List<string> Errors { get; } = new List<string>();

        public bool RequiresRestart => DeferredFiles.Count > 0;

        public bool Succeeded => Errors.Count == 0;
    }
}
