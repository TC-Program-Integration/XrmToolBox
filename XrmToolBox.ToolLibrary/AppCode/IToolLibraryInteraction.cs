using System;
using System.Collections.Generic;
using System.Reflection;
using System.Windows.Forms;

namespace XrmToolBox.ToolLibrary.AppCode
{
    /// <summary>
    /// Abstracts host UI prompts and restart behavior for <see cref="ToolLibrary"/> so it can run in both WinForms GUI and headless CLI hosts.
    /// </summary>
    public interface IToolLibraryInteraction
    {
        Version HostVersion { get; }

        bool ConfirmRestart(string message);

        void ShowError(string message);

        void ShowWarning(string message);

        void RequestRestart();
    }

    public class WinFormsToolLibraryInteraction : IToolLibraryInteraction
    {
        private readonly Form ownerForm;

        public WinFormsToolLibraryInteraction(Form ownerForm = null)
        {
            this.ownerForm = ownerForm;
        }

        public Version HostVersion =>
            Assembly.GetEntryAssembly()?.GetName().Version
            ?? typeof(ToolLibrary).Assembly.GetName().Version;

        public bool ConfirmRestart(string message)
        {
            DialogResult result = ownerForm != null
                ? MessageBox.Show(ownerForm, message, @"Information", MessageBoxButtons.YesNo, MessageBoxIcon.Information)
                : MessageBox.Show(message, @"Information", MessageBoxButtons.YesNo, MessageBoxIcon.Information);

            return result == DialogResult.Yes;
        }

        public void ShowError(string message)
        {
            if (ownerForm != null)
            {
                MessageBox.Show(ownerForm, message, @"Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            else
            {
                MessageBox.Show(message, @"Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        public void ShowWarning(string message)
        {
            if (ownerForm != null)
            {
                MessageBox.Show(ownerForm, message, @"Warning", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            else
            {
                MessageBox.Show(message, @"Warning", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        public void RequestRestart()
        {
            Application.Restart();
        }
    }

    public class HeadlessToolLibraryInteraction : IToolLibraryInteraction
    {
        public HeadlessToolLibraryInteraction(Version hostVersion = null)
        {
            HostVersion = hostVersion ?? typeof(ToolLibrary).Assembly.GetName().Version;
        }

        public Version HostVersion { get; }

        public List<string> Errors { get; } = new List<string>();

        public List<string> Warnings { get; } = new List<string>();

        public bool RestartRequested { get; private set; }

        public bool ConfirmRestart(string message) => false;

        public void ShowError(string message)
        {
            if (!string.IsNullOrEmpty(message))
            {
                Errors.Add(message);
            }
        }

        public void ShowWarning(string message)
        {
            if (!string.IsNullOrEmpty(message))
            {
                Warnings.Add(message);
            }
        }

        public void RequestRestart()
        {
            RestartRequested = true;
        }
    }
}
