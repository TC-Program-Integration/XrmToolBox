using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows.Forms;
using System.Xml;
using XrmToolBox.AppCode;
using XrmToolBox.Core.Plugins;
using XrmToolBox.Core.Runtime;
using XrmToolBox.Extensibility;
using XrmToolBox.Extensibility.Forms;
using XrmToolBox.Forms;
using XrmToolBox.New;

namespace XrmToolBox
{
    internal static class Program
    {
        public static void RedirectAssembly(string shortName)
        {
            AssemblyRedirector.RedirectAssembly(shortName);
        }

        public static void ShowErrorDialog(Exception exception, string heading = null, string extrainfo = null, bool allownewissue = true)
        {
            if (exception == null)
            {
                return;
            }
            using (var ed = new ErrorDetail(null, exception, heading, extrainfo, allownewissue))
            {
                ed.ShowDialog();
            }
        }

        /// <summary>
        /// Performs checks to ensure that Windows Identity Foundation is available
        /// </summary>
        /// <returns></returns>
        private static bool CheckRequiredAssemblies()
        {
            try
            {
                Assembly.Load(
                    "Microsoft.IdentityModel, Version=3.5.0.0, Culture=neutral, PublicKeyToken=31BF3856AD364E35");
                return true;
            }
            catch
            {
                if (
                    MessageBox.Show(
                        "Unable to find Windows Identity Foundation 3.5 on this computer\r\n\r\nThis program cannot work properly.\r\n\r\nDo you want to display information on how to install this required component on your computer?",
                        "Error", MessageBoxButtons.YesNo, MessageBoxIcon.Error) == DialogResult.Yes)
                {
                    if (Environment.OSVersion.Version.Major > 6 ||
                        Environment.OSVersion.Version.Major == 6 && Environment.OSVersion.Version.Minor > 1)
                    {
                        Process.Start("http://blogs.technet.com/b/tvishnun1/archive/2012/06/12/windows-identity-foundation-in-windows-8.aspx");
                    }
                    else
                    {
                        Process.Start("http://support.microsoft.com/kb/974405");
                    }
                }

                return false;
            }
        }

        /// <summary>
        /// Updates plugin that need to be updated after having use Plugins Store
        /// </summary>
        private static void CopyUpdatedPlugins()
        {
            var report = PendingOperationsProcessor.ProcessPendingUpdates();
            if (report.Errors.Any())
            {
                MessageBox.Show(
                    $@"{string.Join(Environment.NewLine, report.Errors)}

Please start XrmToolBox again to fix this problem",
                    @"Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private static void CurrentDomain_UnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            if (e.ExceptionObject is Exception ex)
            {
                ShowErrorDialog(ex);
            }
            else
            {
                MessageBox.Show("Unhandled error:\n" + e.ToString(), "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        /// <summary>
        /// Ensure that plugins are deployed to roaming user profile
        /// </summary>
        private static void InitializePluginsFolder()
        {
            var assembly = Assembly.GetExecutingAssembly();
            if (assembly.Location == null)
            {
                throw new NullReferenceException("Executing assembly is null!");
            }

            var currentDirectory = new FileInfo(assembly.Location).DirectoryName;
            if (currentDirectory == null)
            {
                throw new NullReferenceException("Current folder is null!");
            }

            PendingOperationsProcessor.InitializePluginsFolder(currentDirectory);
        }

        /// <summary>
        /// Point d'entrée principal de l'application.
        /// </summary>
        [STAThread]
        private static void Main(string[] args)
        {
            AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;

            var isc = new ItSecurityChecker();
            if (isc.IsDisabled())
            {
                var message =
                    "IT department restricted the access to XrmToolBox.\r\n\r\nPlease contact your administrators if you need access to XrmToolBox";
                MessageBox.Show(message, "XrmToolBox restriction detected!", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            if (!CheckRequiredAssemblies())
            {
                return;
            }

            foreach (var arg in args)
            {
                if (arg.ToLower().StartsWith("/overridepath:"))
                {
                    var path = arg.Substring(14).Trim().Trim('"');
                    Paths.OverrideRootPath(path);
                }
            }

            InitializePluginsFolder();
            CopyUpdatedPlugins();
            RemovePlugins();
            RunCommandIfAny();

            // Must be called before the first window is created
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            WelcomeDialog.ShowSplashScreen();

            RedirectAssembly("Newtonsoft.Json");
            RedirectAssembly("McTools.Xrm.Connection");
            RedirectAssembly("McTools.Xrm.Connection.WinForms");
            RedirectAssembly("XrmToolBox.Extensibility");
            RedirectAssembly("XrmToolBox.ToolLibrary");
            RedirectAssembly("Microsoft.Xrm.Sdk");
            RedirectAssembly("Microsoft.Xrm.Sdk.Workflow");
            RedirectAssembly("Microsoft.Crm.Sdk.Proxy");
            RedirectAssembly("Microsoft.Xrm.Tooling.Connector");
            RedirectAssembly("Microsoft.Xrm.Tooling.Ui.Styles");
            RedirectAssembly("Microsoft.Xrm.Tooling.CrmConnectControl");
            RedirectAssembly("Microsoft.IdentityModel.Clients.ActiveDirectory");
            RedirectAssembly("WeifenLuo.WinFormsUI.Docking");
            RedirectAssembly("WeifenLuo.WinFormsUI.Docking.ThemeVS2015");
            RedirectAssembly("ScintillaNET");
            RedirectAssembly("Microsoft.Web.WebView2.Core");
            RedirectAssembly("Microsoft.Web.WebView2.WinForms");
            RedirectAssembly("Microsoft.Toolkit.Uwp.Notifications");
            RedirectAssembly("System.Resources.Extensions");

            OptimizeConnectionSettings();
            SetProxy();

            Application.Run(new NewForm(args));
        }

        /// <summary>
        /// Optimize Connection Settings
        /// </summary>
        /// <remarks>https://docs.microsoft.com/en-us/powerapps/developer/data-platform/xrm-tooling/sample-tpl-crmserviceclient</remarks>
        private static void OptimizeConnectionSettings()
        {
            AssemblyRedirector.OptimizeConnectionSettings();
        }

        private static void RemovePlugins()
        {
            var report = PendingOperationsProcessor.ProcessPendingDeletions();
            if (report.Errors.Any())
            {
                MessageBox.Show(
                    $"{string.Join(Environment.NewLine, report.Errors)}\n\nPlease start XrmToolBox again to fix this problem.",
                    @"Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private static void RunCommandIfAny()
        {
            try
            {
                var xtbExecutionPath = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);

                foreach (var file in Directory.GetFiles(xtbExecutionPath, "*.command.xml"))
                {
                    var doc = new XmlDocument();
                    doc.Load(file);

                    var commandsNodes = doc.SelectNodes("//Command");
                    if (commandsNodes?.Count > 0)
                    {
                        foreach (XmlNode commandNode in commandsNodes)
                        {
                            if (bool.Parse(commandNode.Attributes["Processed"].Value)) continue;

                            var continueAfterPreCheck = false;
                            foreach (XmlElement preCheck in commandNode.SelectNodes("//PreCheck"))
                            {
                                switch (preCheck.Attributes["type"].Value)
                                {
                                    case "FileExists":
                                        continueAfterPreCheck = continueAfterPreCheck || File.Exists(preCheck.InnerText);
                                        break;
                                }
                            }

                            if (!continueAfterPreCheck)
                            {
                                continue;
                            }

                            var description = commandNode.SelectSingleNode("Description").InnerText;
                            var dr = MessageBox.Show("The following command need to be run before XrmToolBox:\n\n" + description, "XrmToolBox pre run command", MessageBoxButtons.OKCancel, MessageBoxIcon.Information);
                            if (dr == DialogResult.OK)
                            {
                                try
                                {
                                    var actions = commandNode.SelectSingleNode("Actions");
                                    foreach (XmlNode actionNode in actions.SelectNodes("Action"))
                                    {
                                        if (!string.IsNullOrEmpty(actionNode.InnerText))
                                        {
                                            var proc = new Process();
                                            proc.StartInfo.WorkingDirectory = xtbExecutionPath;
                                            proc.StartInfo.FileName = "cmd.exe";
                                            proc.StartInfo.Arguments = "/c " + actionNode.InnerText.Replace("{{XTBPATH}}", Paths.XrmToolBoxPath);
                                            proc.StartInfo.CreateNoWindow = true;
                                            proc.StartInfo.UseShellExecute = false;
                                            proc.Start();
                                            proc.Close();
                                        }
                                    }
                                }
                                catch (Exception error)
                                {
                                }
                                finally
                                {
                                    commandNode.Attributes["Processed"].Value = "true";

                                    if (commandNode.Attributes["ProcessDate"] != null)
                                    {
                                        commandNode.Attributes["ProcessDate"].Value = DateTime.Now.ToString();
                                    }
                                    else
                                    {
                                        var attr = commandNode.OwnerDocument.CreateAttribute("ProcessDate");
                                        attr.Value = DateTime.Now.ToString();
                                        commandNode.Attributes.Append(attr);
                                    }
                                }
                            }
                        }
                    }

                    doc.Save(file);
                }
            }
            catch (Exception error)
            {
                // Do nothing if something went wrong here
            }
        }

        private static void SetProxy()
        {
            try
            {
                WebProxyHelper.ApplyProxy();
            }
            catch
            {
                // Ignore any error
            }
        }
    }
}