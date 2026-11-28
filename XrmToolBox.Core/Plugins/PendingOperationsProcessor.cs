using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Threading;
using XrmToolBox.Extensibility;
using XrmToolBox.ToolLibrary.AppCode;

namespace XrmToolBox.Core.Plugins
{
    public class PendingOperationReport
    {
        public List<string> CopiedUpdates { get; } = new List<string>();
        public List<string> DeletedFiles { get; } = new List<string>();
        public List<string> Errors { get; } = new List<string>();
    }

    /// <summary>
    /// Headless processor for startup Plugins.zip extraction, Update.xml copies, and Deletion.xml removals.
    /// </summary>
    public static class PendingOperationsProcessor
    {
        public static void InitializePluginsFolder(string applicationDirectory = null)
        {
            var report = TryInitializePluginsFolder(applicationDirectory);
            if (report.Errors.Count > 0)
            {
                throw new IOException(string.Join(Environment.NewLine, report.Errors));
            }
        }

        public static PendingOperationReport TryInitializePluginsFolder(string applicationDirectory = null)
        {
            var report = new PendingOperationReport();

            if (!Directory.Exists(Paths.PluginsPath))
            {
                Directory.CreateDirectory(Paths.PluginsPath);
            }

            var currentDirectory = applicationDirectory;
            if (string.IsNullOrEmpty(currentDirectory))
            {
                var assembly = Assembly.GetEntryAssembly() ?? Assembly.GetExecutingAssembly();
                if (!string.IsNullOrEmpty(assembly?.Location))
                {
                    currentDirectory = Path.GetDirectoryName(assembly.Location);
                }
            }

            if (string.IsNullOrEmpty(currentDirectory))
            {
                return report;
            }

            var currentPluginsPath = Path.Combine(currentDirectory, "Plugins");
            if (Directory.Exists(currentPluginsPath))
            {
                if (!string.Equals(
                    Path.GetFullPath(currentPluginsPath).TrimEnd('\\'),
                    Path.GetFullPath(Paths.PluginsPath).TrimEnd('\\'),
                    StringComparison.OrdinalIgnoreCase))
                {
                    var allCopied = CopyDirectoryContents(
                        new DirectoryInfo(currentPluginsPath),
                        Paths.PluginsPath,
                        report,
                        overwriteWithoutVersionCheck: false,
                        errorPrefix: "Failed to copy plugin file");

                    if (allCopied)
                    {
                        try
                        {
                            Directory.Delete(currentPluginsPath, true);
                        }
                        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                        {
                            report.Errors.Add($"Failed to remove staging Plugins folder '{currentPluginsPath}': {ex.Message}");
                        }
                    }
                }
            }

            var pluginsZipFilePath = Path.Combine(currentDirectory, "Plugins.zip");
            if (!File.Exists(pluginsZipFilePath))
            {
                return report;
            }

            var tempPath = $"{Paths.PluginsPath}_Temp";
            if (Directory.Exists(tempPath))
            {
                Directory.Delete(tempPath, true);
            }

            Directory.CreateDirectory(tempPath);
            using (var archive = ZipFile.OpenRead(pluginsZipFilePath))
            {
                foreach (var entry in archive.Entries)
                {
                    if (string.IsNullOrEmpty(entry.Name))
                    {
                        continue;
                    }

                    var safeEntryPath = ResolveSafePath(tempPath, entry.FullName);
                    if (safeEntryPath == null)
                    {
                        report.Errors.Add($"Skipped unsafe archive entry '{entry.FullName}' in Plugins.zip.");
                        continue;
                    }

                    var entryDir = Path.GetDirectoryName(safeEntryPath);
                    if (!string.IsNullOrEmpty(entryDir) && !Directory.Exists(entryDir))
                    {
                        Directory.CreateDirectory(entryDir);
                    }

                    entry.ExtractToFile(safeEntryPath, overwrite: true);
                }
            }

            var allExtracted = CopyDirectoryContents(
                new DirectoryInfo(tempPath),
                Paths.PluginsPath,
                report,
                overwriteWithoutVersionCheck: false,
                errorPrefix: "Failed to install bundled plugin file");

            if (allExtracted)
            {
                try
                {
                    Directory.Delete(tempPath, true);
                    File.Delete(pluginsZipFilePath);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    report.Errors.Add($"Failed to clean up Plugins.zip staging files: {ex.Message}");
                }
            }

            return report;
        }

        private static bool CopyDirectoryContents(
            DirectoryInfo sourceDir,
            string destinationRoot,
            PendingOperationReport report,
            bool overwriteWithoutVersionCheck,
            string errorPrefix)
        {
            var allSucceeded = true;
            if (!Directory.Exists(destinationRoot))
            {
                Directory.CreateDirectory(destinationRoot);
            }

            foreach (var fi in sourceDir.GetFiles())
            {
                var targetFile = ResolveSafePath(destinationRoot, fi.Name);
                if (targetFile == null)
                {
                    allSucceeded = false;
                    report.Errors.Add($"{errorPrefix} '{fi.Name}': unsafe destination path.");
                    continue;
                }

                try
                {
                    if (!ShouldOverwriteFile(fi.FullName, targetFile, overwriteWithoutVersionCheck))
                    {
                        continue;
                    }

                    using (var sourceStream = new FileStream(fi.FullName, FileMode.Open, FileAccess.Read, FileShare.Read))
                    using (var destStream = new FileStream(targetFile, FileMode.Create, FileAccess.Write))
                    {
                        sourceStream.CopyTo(destStream);
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    allSucceeded = false;
                    report.Errors.Add($"{errorPrefix} '{fi.Name}' to '{destinationRoot}': {ex.Message}");
                }
            }

            foreach (var subDir in sourceDir.GetDirectories())
            {
                var destSubDir = ResolveSafePath(destinationRoot, subDir.Name);
                if (destSubDir == null)
                {
                    allSucceeded = false;
                    report.Errors.Add($"{errorPrefix} directory '{subDir.Name}': unsafe destination path.");
                    continue;
                }

                if (!CopyDirectoryContents(subDir, destSubDir, report, overwriteWithoutVersionCheck, errorPrefix))
                {
                    allSucceeded = false;
                }
            }

            return allSucceeded;
        }

        private static bool ShouldOverwriteFile(string sourcePath, string targetPath, bool overwriteWithoutVersionCheck)
        {
            if (!File.Exists(targetPath) || overwriteWithoutVersionCheck)
            {
                return true;
            }

            if (!string.Equals(Path.GetExtension(sourcePath), ".dll", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // Only suppress overwrite when both files carry parseable versions and the existing file is already same/newer.
            if (Version.TryParse(FileVersionInfo.GetVersionInfo(sourcePath).FileVersion, out var sourceVer) &&
                Version.TryParse(FileVersionInfo.GetVersionInfo(targetPath).FileVersion, out var targetVer))
            {
                return sourceVer > targetVer;
            }

            return true;
        }

        public static PendingOperationReport ProcessPendingUpdates(int maxRetries = 3)
        {
            var report = new PendingOperationReport();
            var updateFile = Path.Combine(Paths.XrmToolBoxPath, "Update.xml");

            if (!File.Exists(updateFile))
            {
                return report;
            }

            var rootPath = Path.GetFullPath(Paths.XrmToolBoxPath);
            var pluginsPath = Path.GetFullPath(Paths.PluginsPath);

            for (int tries = 0; tries < maxRetries; tries++)
            {
                report.CopiedUpdates.Clear();
                try
                {
                    PluginUpdates pus;
                    using (var reader = new StreamReader(updateFile))
                    {
                        pus = (PluginUpdates)XmlSerializerHelper.Deserialize(reader.ReadToEnd(), typeof(PluginUpdates));
                    }

                    TryWaitingForOldProcess(pus.PreviousProcessId);

                    foreach (var pu in pus.Plugins)
                    {
                        var safeDest = ResolveSafePath(pluginsPath, pu.Destination) ?? ResolveSafePath(rootPath, pu.Destination);
                        var safeSource = ResolveSafePath(rootPath, pu.Source);
                        if (safeDest == null || safeSource == null)
                        {
                            report.Errors.Add($"Skipped unsafe pending update entry '{pu.Source}' -> '{pu.Destination}'.");
                            continue;
                        }

                        var destDir = Path.GetDirectoryName(safeDest);
                        if (!string.IsNullOrEmpty(destDir) && !Directory.Exists(destDir))
                        {
                            Directory.CreateDirectory(destDir);
                        }

                        if (File.Exists(safeSource))
                        {
                            File.Copy(safeSource, safeDest, true);
                            report.CopiedUpdates.Add(safeDest);
                        }
                    }

                    File.Delete(updateFile);
                    return report;
                }
                catch (Exception ex)
                {
                    if (tries == maxRetries - 1)
                    {
                        report.Errors.Add($"Failed to apply pending plugin updates: {ex.Message}");
                    }
                    else
                    {
                        Thread.Sleep(200);
                    }
                }
            }

            return report;
        }

        public static PendingOperationReport ProcessPendingDeletions(int maxRetries = 3)
        {
            var report = new PendingOperationReport();
            var deleteFile = Path.Combine(Paths.XrmToolBoxPath, "Deletion.xml");

            if (!File.Exists(deleteFile))
            {
                return report;
            }

            var rootPath = Path.GetFullPath(Paths.XrmToolBoxPath);
            var pluginsPath = Path.GetFullPath(Paths.PluginsPath);

            for (int tries = 0; tries < maxRetries; tries++)
            {
                report.DeletedFiles.Clear();
                try
                {
                    PluginDeletions pds;
                    using (var reader = new StreamReader(deleteFile))
                    {
                        pds = (PluginDeletions)XmlSerializerHelper.Deserialize(reader.ReadToEnd(), typeof(PluginDeletions));
                    }

                    TryWaitingForOldProcess(pds.PreviousProcessId);

                    foreach (var pd in pds.Plugins)
                    {
                        foreach (var filePath in pd.Files)
                        {
                            var candidateRoot = ResolveSafePath(rootPath, filePath);
                            var candidatePlugin = ResolveSafePath(pluginsPath, filePath);
                            if (candidateRoot == null && candidatePlugin == null)
                            {
                                report.Errors.Add($"Skipped unsafe pending deletion path '{filePath}'.");
                                continue;
                            }

                            var pathToDelete = (candidateRoot != null && File.Exists(candidateRoot))
                                ? candidateRoot
                                : (candidatePlugin != null && File.Exists(candidatePlugin) ? candidatePlugin : null);

                            if (pathToDelete != null)
                            {
                                File.Delete(pathToDelete);
                                report.DeletedFiles.Add(pathToDelete);
                            }
                        }
                    }

                    File.Delete(deleteFile);
                    return report;
                }
                catch (Exception ex)
                {
                    if (tries == maxRetries - 1)
                    {
                        report.Errors.Add($"Failed to apply pending plugin deletions: {ex.Message}");
                    }
                    else
                    {
                        Thread.Sleep(500);
                    }
                }
            }

            return report;
        }

        public static string ResolveSafePath(string rootDir, string candidatePath)
        {
            if (string.IsNullOrWhiteSpace(rootDir) || string.IsNullOrWhiteSpace(candidatePath))
            {
                return null;
            }

            try
            {
                var fullRoot = Path.GetFullPath(rootDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                               + Path.DirectorySeparatorChar;
                var combined = Path.IsPathRooted(candidatePath)
                    ? candidatePath
                    : Path.Combine(fullRoot, candidatePath);
                var fullCandidate = Path.GetFullPath(combined);

                return fullCandidate.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase)
                    ? fullCandidate
                    : null;
            }
            catch
            {
                return null;
            }
        }

        public static void TryWaitingForOldProcess(int previousProcessId)
        {
            if (previousProcessId <= 0)
            {
                return;
            }

            try
            {
                using (var currentProcess = Process.GetCurrentProcess())
                using (var oldProcess = Process.GetProcessById(previousProcessId))
                {
                    if (oldProcess.Id != currentProcess.Id && IsSameHostFamily(oldProcess.ProcessName, currentProcess.ProcessName))
                    {
                        oldProcess.WaitForExit(10000);
                    }
                }
            }
            catch
            {
                // Old process already exited or inaccessible
            }
        }

        private static bool IsSameHostFamily(string oldName, string currentName)
        {
            if (string.Equals(oldName, currentName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            bool IsXtbHost(string name) =>
                string.Equals(name, "XrmToolBox", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "XrmToolBox.Cli", StringComparison.OrdinalIgnoreCase);

            return IsXtbHost(oldName) && IsXtbHost(currentName);
        }
    }
}
