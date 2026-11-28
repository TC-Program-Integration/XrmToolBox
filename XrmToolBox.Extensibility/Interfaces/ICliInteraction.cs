using System;
using System.Collections.Generic;
using System.IO;

namespace XrmToolBox.Extensibility.Interfaces
{
    public enum CliNoticeSeverity
    {
        Info,
        Success,
        Warning,
        Error
    }

    public enum CliOutputFormat
    {
        Table,
        Json,
        Csv
    }

    public sealed class CliChoice<T>
    {
        public string Label { get; set; }

        public string Description { get; set; }

        public T Value { get; set; }

        public bool IsSelected { get; set; }

        public bool Disabled { get; set; }

        public string DisabledReason { get; set; }
    }

    public sealed class CliSelection<T>
    {
        public bool IsCancelled { get; set; }

        public int SelectedIndex { get; set; } = -1;

        public T Value { get; set; }

        public static CliSelection<T> Cancelled() => new CliSelection<T> { IsCancelled = true, SelectedIndex = -1 };
    }

    public sealed class CliMultiSelection<T>
    {
        public bool IsCancelled { get; set; }

        public IReadOnlyList<int> SelectedIndices { get; set; } = Array.Empty<int>();

        public IReadOnlyList<T> Values { get; set; } = Array.Empty<T>();

        public static CliMultiSelection<T> Cancelled() => new CliMultiSelection<T> { IsCancelled = true };
    }

    /// <summary>
    /// Interactive terminal, confirmation, diff, and structured-output host services provided by XrmToolBox CLI to plugins.
    /// </summary>
    public interface ICliInteraction
    {
        bool NonInteractive { get; }

        bool AutoConfirm { get; }

        bool IsInputRedirected { get; }

        CliOutputFormat OutputFormat { get; }

        TextReader Input { get; }

        TextWriter Output { get; }

        TextWriter Error { get; }

        void WriteNotice(CliNoticeSeverity severity, string message);

        void WritePanel(string title, string content);

        void WriteTable(IReadOnlyList<string> headers, IEnumerable<IReadOnlyList<string>> rows);

        void WriteDiff(string title, string oldText, string newText, string oldLabel = "environment", string newLabel = "local");

        void WriteObject(object jsonPayload, IEnumerable<KeyValuePair<string, string>> tableFields = null);

        void ReportProgress(string message, int? percent = null);

        string PromptText(string prompt, string defaultValue = null, bool required = false);

        string PromptSecret(string prompt);

        bool Confirm(
            string title,
            string message,
            IEnumerable<string> details = null,
            string confirmLabel = null,
            string cancelLabel = null,
            bool defaultValue = false);

        bool ConfirmWithText(
            string title,
            string message,
            string expectedText,
            IEnumerable<string> details = null,
            string warning = null);

        bool ConfirmList(
            string title,
            string message,
            IEnumerable<string> items,
            string warning = null,
            string confirmLabel = null);

        CliSelection<T> SelectOne<T>(
            string title,
            string prompt,
            IReadOnlyList<CliChoice<T>> choices,
            int? defaultIndex = null);

        CliMultiSelection<T> SelectMany<T>(
            string title,
            string prompt,
            IReadOnlyList<CliChoice<T>> choices);
    }
}
