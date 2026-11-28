using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using XrmToolBox.Extensibility.Interfaces;

namespace XrmToolBox.Cli.Infrastructure
{
    /// <summary>
    /// Implements <see cref="ICliInteraction"/> on top of <see cref="ICliConsole"/> with
    /// safe non-interactive and --yes / --confirm-text handling.
    /// </summary>
    public class ConsoleCliInteraction : ICliInteraction
    {
        private readonly ICliConsole console;
        private readonly bool quiet;
        private readonly string explicitConfirmText;
        private readonly object writeLock = new object();

        public ConsoleCliInteraction(
            ICliConsole console,
            OutputFormat format,
            bool nonInteractive,
            bool autoConfirm,
            bool quiet,
            string explicitConfirmText = null)
        {
            this.console = console ?? throw new ArgumentNullException(nameof(console));
            OutputFormat = ToCliFormat(format);
            NonInteractive = nonInteractive;
            AutoConfirm = autoConfirm;
            this.quiet = quiet;
            this.explicitConfirmText = explicitConfirmText;
        }

        public bool NonInteractive { get; }
        public bool AutoConfirm { get; }
        public bool IsInputRedirected => console.IsInputRedirected;
        public CliOutputFormat OutputFormat { get; }
        public TextReader Input => console.In;
        public TextWriter Output => console.Out;
        public TextWriter Error => console.Error;

        public void WriteNotice(CliNoticeSeverity severity, string message)
        {
            if (string.IsNullOrWhiteSpace(message))
            {
                return;
            }

            if (quiet && (severity == CliNoticeSeverity.Info || severity == CliNoticeSeverity.Success))
            {
                return;
            }

            string prefix;
            switch (severity)
            {
                case CliNoticeSeverity.Success: prefix = "[OK]"; break;
                case CliNoticeSeverity.Warning: prefix = "[WARN]"; break;
                case CliNoticeSeverity.Error: prefix = "[ERROR]"; break;
                case CliNoticeSeverity.Info:
                default: prefix = "[INFO]"; break;
            }

            lock (writeLock)
            {
                console.Error.WriteLine($"{prefix} {message}");
            }
        }

        public void WritePanel(string title, string content)
        {
            lock (writeLock)
            {
                if (OutputFormat == CliOutputFormat.Json)
                {
                    console.Out.WriteLine(JsonConvert.SerializeObject(new { Title = title, Content = content }, Formatting.Indented));
                    return;
                }

                if (!string.IsNullOrWhiteSpace(title))
                {
                    console.Out.WriteLine($"=== {title} ===");
                }

                if (!string.IsNullOrEmpty(content))
                {
                    console.Out.WriteLine(content);
                }
            }
        }

        public void WriteTable(IReadOnlyList<string> headers, IEnumerable<IReadOnlyList<string>> rows)
        {
            var headerArr = (headers ?? Array.Empty<string>()).ToArray();
            var rowList = (rows ?? Enumerable.Empty<IReadOnlyList<string>>())
                .Select(r => (r ?? Array.Empty<string>()).ToArray())
                .ToList();

            lock (writeLock)
            {
                if (OutputFormat == CliOutputFormat.Json)
                {
                    var objects = rowList.Select(row =>
                    {
                        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        for (int i = 0; i < headerArr.Length; i++)
                        {
                            var key = string.IsNullOrWhiteSpace(headerArr[i]) ? $"col{i + 1}" : headerArr[i];
                            dict[key] = i < row.Length ? (row[i] ?? string.Empty) : string.Empty;
                        }
                        return dict;
                    }).ToList();

                    console.Out.WriteLine(JsonConvert.SerializeObject(objects, Formatting.Indented));
                    return;
                }

                if (OutputFormat == CliOutputFormat.Csv)
                {
                    OutputFormatter.WriteCsv(console, headerArr, rowList);
                    return;
                }

                OutputFormatter.WriteTable(console, headerArr, rowList);
            }
        }

        public void WriteDiff(string title, string oldText, string newText, string oldLabel = "environment", string newLabel = "local")
        {
            var diffLines = ComputeLineDiff(oldText ?? string.Empty, newText ?? string.Empty);

            lock (writeLock)
            {
                if (OutputFormat == CliOutputFormat.Json)
                {
                    console.Out.WriteLine(JsonConvert.SerializeObject(new
                    {
                        Title = title,
                        OldLabel = oldLabel,
                        NewLabel = newLabel,
                        HasChanges = diffLines.Any(l => l.StartsWith("+", StringComparison.Ordinal) || l.StartsWith("-", StringComparison.Ordinal)),
                        Lines = diffLines
                    }, Formatting.Indented));
                    return;
                }

                if (!string.IsNullOrWhiteSpace(title))
                {
                    console.Out.WriteLine($"=== {title} ===");
                }

                console.Out.WriteLine($"--- {oldLabel}");
                console.Out.WriteLine($"+++ {newLabel}");

                if (diffLines.Count == 0)
                {
                    console.Out.WriteLine("(identical)");
                    return;
                }

                foreach (var line in diffLines)
                {
                    console.Out.WriteLine(line);
                }
            }
        }

        public void WriteObject(object jsonPayload, IEnumerable<KeyValuePair<string, string>> tableFields = null)
        {
            lock (writeLock)
            {
                OutputFormatter.WriteObject(
                    console,
                    ToOutputFormat(OutputFormat),
                    jsonPayload,
                    tableFields ?? Array.Empty<KeyValuePair<string, string>>());
            }
        }

        public void ReportProgress(string message, int? percent = null)
        {
            if (quiet || string.IsNullOrWhiteSpace(message))
            {
                return;
            }

            var prefix = percent.HasValue ? $"[{percent.Value}%] " : string.Empty;
            lock (writeLock)
            {
                console.Error.WriteLine($"{prefix}{message}");
            }
        }

        public string PromptText(string prompt, string defaultValue = null, bool required = false)
        {
            if (NonInteractive)
            {
                if (!string.IsNullOrEmpty(defaultValue))
                {
                    return defaultValue;
                }

                if (required)
                {
                    throw new InvalidOperationException($"Interactive input is required for '{prompt}' (disabled by --non-interactive).");
                }

                return null;
            }

            while (true)
            {
                var suffix = string.IsNullOrEmpty(defaultValue) ? ": " : $" [{defaultValue}]: ";
                console.Error.Write((prompt ?? "Enter value") + suffix);
                var line = console.ReadLine();
                if (line == null)
                {
                    if (!string.IsNullOrEmpty(defaultValue))
                    {
                        return defaultValue;
                    }

                    if (required)
                    {
                        throw new InvalidOperationException($"No input supplied for '{prompt}'.");
                    }

                    return null;
                }

                var trimmed = line.Trim();
                if (string.IsNullOrEmpty(trimmed))
                {
                    if (!string.IsNullOrEmpty(defaultValue))
                    {
                        return defaultValue;
                    }

                    if (required)
                    {
                        console.Error.WriteLine("A value is required.");
                        continue;
                    }

                    return string.Empty;
                }

                return trimmed;
            }
        }

        public string PromptSecret(string prompt)
        {
            if (NonInteractive)
            {
                throw new InvalidOperationException($"Secret input is required for '{prompt}' (disabled by --non-interactive).");
            }

            return console.ReadSecret((prompt ?? "Enter secret") + ": ");
        }

        public bool Confirm(
            string title,
            string message,
            IEnumerable<string> details = null,
            string confirmLabel = null,
            string cancelLabel = null,
            bool defaultValue = false)
        {
            WriteHeaderAndDetails(title, message, details, warning: null);

            if (AutoConfirm)
            {
                if (!quiet)
                {
                    console.Error.WriteLine($"[auto-confirmed] {confirmLabel ?? "Yes"}");
                }
                return true;
            }

            if (NonInteractive)
            {
                return defaultValue;
            }

            var prompt = string.IsNullOrWhiteSpace(confirmLabel)
                ? "Proceed?"
                : $"{confirmLabel}?";
            var choicesHint = defaultValue ? " [Y/n]: " : " [y/N]: ";
            console.Error.Write(prompt + choicesHint);
            var rawLine = console.ReadLine();
            if (rawLine == null)
            {
                return false;
            }

            var answer = rawLine.Trim();
            if (string.IsNullOrEmpty(answer))
            {
                return defaultValue;
            }

            return string.Equals(answer, "y", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(answer, "yes", StringComparison.OrdinalIgnoreCase);
        }

        public bool ConfirmWithText(
            string title,
            string message,
            string expectedText,
            IEnumerable<string> details = null,
            string warning = null)
        {
            if (string.IsNullOrWhiteSpace(expectedText))
            {
                lock (writeLock)
                {
                    console.Error.WriteLine("Confirmation aborted: expected confirmation text cannot be empty.");
                }
                return false;
            }

            WriteHeaderAndDetails(title, message, details, warning);

            var expected = expectedText.Trim();
            if (!string.IsNullOrWhiteSpace(explicitConfirmText))
            {
                var matched = string.Equals(explicitConfirmText.Trim(), expected, StringComparison.OrdinalIgnoreCase);
                if (!matched)
                {
                    lock (writeLock)
                    {
                        console.Error.WriteLine($"Confirmation failed: --confirm-text did not match '{expected}'.");
                    }
                }
                return matched;
            }

            if (NonInteractive)
            {
                lock (writeLock)
                {
                    console.Error.WriteLine($"Confirmation required. Pass --confirm-text \"{expected}\" to confirm non-interactively.");
                }
                return false;
            }

            console.Error.Write($"Type '{expected}' to confirm (or Enter to cancel): ");
            var rawTyped = console.ReadLine();
            if (rawTyped == null)
            {
                return false;
            }

            var typed = rawTyped.Trim();
            if (string.Equals(typed, expected, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (!string.IsNullOrEmpty(typed))
            {
                lock (writeLock)
                {
                    console.Error.WriteLine($"Confirmation text did not match '{expected}'. Operation cancelled.");
                }
            }
            return false;
        }

        public bool ConfirmList(
            string title,
            string message,
            IEnumerable<string> items,
            string warning = null,
            string confirmLabel = null)
        {
            var list = (items ?? Enumerable.Empty<string>()).ToList();
            WriteHeaderAndDetails(title, message, details: null, warning: warning);

            lock (writeLock)
            {
                const int maxDisplay = 50;
                for (int i = 0; i < Math.Min(list.Count, maxDisplay); i++)
                {
                    console.Error.WriteLine($"  {i + 1}. {list[i]}");
                }
                if (list.Count > maxDisplay)
                {
                    console.Error.WriteLine($"  ... and {list.Count - maxDisplay} more item(s).");
                }
            }

            if (AutoConfirm)
            {
                if (!quiet)
                {
                    lock (writeLock)
                    {
                        console.Error.WriteLine($"[auto-confirmed] {confirmLabel ?? "Yes"}");
                    }
                }
                return true;
            }

            if (NonInteractive)
            {
                return false;
            }

            var prompt = string.IsNullOrWhiteSpace(confirmLabel)
                ? $"Proceed with {list.Count} item(s)?"
                : $"{confirmLabel}?";
            console.Error.Write(prompt + " [y/N]: ");
            var rawAnswer = console.ReadLine();
            if (rawAnswer == null)
            {
                return false;
            }

            var answer = rawAnswer.Trim();
            return string.Equals(answer, "y", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(answer, "yes", StringComparison.OrdinalIgnoreCase);
        }

        public CliSelection<T> SelectOne<T>(
            string title,
            string prompt,
            IReadOnlyList<CliChoice<T>> choices,
            int? defaultIndex = null)
        {
            if (choices == null || choices.Count == 0)
            {
                return CliSelection<T>.Cancelled();
            }

            if (NonInteractive)
            {
                if (defaultIndex.HasValue &&
                    defaultIndex.Value >= 0 &&
                    defaultIndex.Value < choices.Count &&
                    !choices[defaultIndex.Value].Disabled)
                {
                    return new CliSelection<T>
                    {
                        IsCancelled = false,
                        SelectedIndex = defaultIndex.Value,
                        Value = choices[defaultIndex.Value].Value
                    };
                }

                throw new InvalidOperationException($"Interactive selection is required for '{prompt ?? title}' (disabled by --non-interactive).");
            }

            if (!string.IsNullOrWhiteSpace(title))
            {
                console.Error.WriteLine(title);
            }

            var hasUsableDefault = defaultIndex.HasValue &&
                                   defaultIndex.Value >= 0 &&
                                   defaultIndex.Value < choices.Count &&
                                   !choices[defaultIndex.Value].Disabled;

            for (int i = 0; i < choices.Count; i++)
            {
                var c = choices[i];
                var defaultMarker = hasUsableDefault && defaultIndex == i ? " (default)" : string.Empty;
                if (c.Disabled)
                {
                    var reason = string.IsNullOrWhiteSpace(c.DisabledReason) ? "unavailable" : c.DisabledReason;
                    console.Error.WriteLine($"  [-] {c.Label} [{reason}]");
                }
                else
                {
                    var desc = string.IsNullOrWhiteSpace(c.Description) ? string.Empty : $" - {c.Description}";
                    console.Error.WriteLine($"  [{i + 1}] {c.Label}{defaultMarker}{desc}");
                }
            }

            while (true)
            {
                var defaultHint = hasUsableDefault ? $" (Enter={defaultIndex.Value + 1}, q=cancel)" : " (q=cancel)";
                console.Error.Write($"{prompt ?? "Select option"}{defaultHint}: ");
                var line = console.ReadLine();
                if (line == null)
                {
                    return CliSelection<T>.Cancelled();
                }

                var trimmed = line.Trim();
                if (string.IsNullOrEmpty(trimmed))
                {
                    if (hasUsableDefault)
                    {
                        return new CliSelection<T>
                        {
                            SelectedIndex = defaultIndex.Value,
                            Value = choices[defaultIndex.Value].Value
                        };
                    }

                    continue;
                }

                if (string.Equals(trimmed, "q", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(trimmed, "cancel", StringComparison.OrdinalIgnoreCase) ||
                    trimmed == "0")
                {
                    return CliSelection<T>.Cancelled();
                }

                if (int.TryParse(trimmed, out var number) && number >= 1 && number <= choices.Count)
                {
                    var chosen = choices[number - 1];
                    if (chosen.Disabled)
                    {
                        console.Error.WriteLine($"Option [{number}] is disabled: {chosen.DisabledReason ?? "unavailable"}.");
                        continue;
                    }

                    return new CliSelection<T>
                    {
                        SelectedIndex = number - 1,
                        Value = chosen.Value
                    };
                }

                console.Error.WriteLine($"Enter a number between 1 and {choices.Count}, or 'q' to cancel.");
            }
        }

        public CliMultiSelection<T> SelectMany<T>(
            string title,
            string prompt,
            IReadOnlyList<CliChoice<T>> choices)
        {
            if (choices == null || choices.Count == 0)
            {
                return new CliMultiSelection<T>();
            }

            var selected = choices.Select(c => !c.Disabled && c.IsSelected).ToArray();

            if (NonInteractive || AutoConfirm)
            {
                return BuildMultiResult(choices, selected);
            }

            if (!string.IsNullOrWhiteSpace(title))
            {
                console.Error.WriteLine(title);
            }

            while (true)
            {
                for (int i = 0; i < choices.Count; i++)
                {
                    var c = choices[i];
                    if (c.Disabled)
                    {
                        var reason = string.IsNullOrWhiteSpace(c.DisabledReason) ? "blocked" : c.DisabledReason;
                        console.Error.WriteLine($"  [-] [-] {c.Label} ({reason})");
                    }
                    else
                    {
                        var mark = selected[i] ? "x" : " ";
                        var desc = string.IsNullOrWhiteSpace(c.Description) ? string.Empty : $" - {c.Description}";
                        console.Error.WriteLine($"  [{i + 1}] [{mark}] {c.Label}{desc}");
                    }
                }

                const string syntaxHint = "1,3-5, a=all, n=none, Enter/d=done, q=cancel";
                var promptLabel = string.IsNullOrWhiteSpace(prompt)
                    ? $"Toggle numbers/ranges (e.g. {syntaxHint})"
                    : $"{prompt} ({syntaxHint})";
                console.Error.Write($"{promptLabel}: ");
                var line = console.ReadLine();
                if (line == null)
                {
                    return CliMultiSelection<T>.Cancelled();
                }

                var trimmed = line.Trim();
                if (string.IsNullOrEmpty(trimmed) ||
                    string.Equals(trimmed, "d", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(trimmed, "done", StringComparison.OrdinalIgnoreCase))
                {
                    return BuildMultiResult(choices, selected);
                }

                if (string.Equals(trimmed, "q", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(trimmed, "cancel", StringComparison.OrdinalIgnoreCase))
                {
                    return CliMultiSelection<T>.Cancelled();
                }

                if (string.Equals(trimmed, "a", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(trimmed, "all", StringComparison.OrdinalIgnoreCase))
                {
                    for (int i = 0; i < choices.Count; i++)
                    {
                        if (!choices[i].Disabled) selected[i] = true;
                    }
                    continue;
                }

                if (string.Equals(trimmed, "n", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(trimmed, "none", StringComparison.OrdinalIgnoreCase))
                {
                    for (int i = 0; i < choices.Count; i++)
                    {
                        selected[i] = false;
                    }
                    continue;
                }

                ApplyToggleExpression(trimmed, choices, selected);
            }
        }

        private void ApplyToggleExpression<T>(string expr, IReadOnlyList<CliChoice<T>> choices, bool[] selected)
        {
            var tokens = expr.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var tok in tokens)
            {
                var dash = tok.IndexOf('-');
                if (dash > 0 &&
                    int.TryParse(tok.Substring(0, dash), out var start) &&
                    int.TryParse(tok.Substring(dash + 1), out var end))
                {
                    var rawLo = Math.Min(start, end);
                    var rawHi = Math.Max(start, end);
                    if (rawHi < 1 || rawLo > choices.Count)
                    {
                        console.Error.WriteLine($"Range '{tok}' is out of range (1..{choices.Count}).");
                        continue;
                    }

                    var lo = Math.Max(1, rawLo);
                    var hi = Math.Min(choices.Count, rawHi);
                    for (int n = lo; n <= hi; n++)
                    {
                        ToggleSingleIndex(n, choices, selected);
                    }
                    continue;
                }

                if (int.TryParse(tok, out var single))
                {
                    ToggleSingleIndex(single, choices, selected);
                }
                else
                {
                    console.Error.WriteLine($"Unrecognized selection token '{tok}'.");
                }
            }
        }

        private void ToggleSingleIndex<T>(int oneBasedIndex, IReadOnlyList<CliChoice<T>> choices, bool[] selected)
        {
            if (oneBasedIndex < 1 || oneBasedIndex > choices.Count)
            {
                console.Error.WriteLine($"Index {oneBasedIndex} is out of range (1..{choices.Count}).");
                return;
            }

            var idx = oneBasedIndex - 1;
            if (choices[idx].Disabled)
            {
                console.Error.WriteLine($"Item [{oneBasedIndex}] cannot be selected: {choices[idx].DisabledReason ?? "disabled"}.");
                return;
            }

            selected[idx] = !selected[idx];
        }

        private static CliMultiSelection<T> BuildMultiResult<T>(IReadOnlyList<CliChoice<T>> choices, bool[] selected)
        {
            var indices = new List<int>();
            var values = new List<T>();
            for (int i = 0; i < choices.Count; i++)
            {
                if (selected[i] && !choices[i].Disabled)
                {
                    indices.Add(i);
                    values.Add(choices[i].Value);
                }
            }

            return new CliMultiSelection<T>
            {
                SelectedIndices = indices,
                Values = values
            };
        }

        private void WriteHeaderAndDetails(string title, string message, IEnumerable<string> details, string warning)
        {
            if (!string.IsNullOrWhiteSpace(title))
            {
                console.Error.WriteLine($"=== {title} ===");
            }

            if (!string.IsNullOrWhiteSpace(warning))
            {
                console.Error.WriteLine($"[WARN] {warning}");
            }

            if (!string.IsNullOrWhiteSpace(message))
            {
                console.Error.WriteLine(message);
            }

            if (details != null)
            {
                foreach (var detail in details)
                {
                    if (!string.IsNullOrWhiteSpace(detail))
                    {
                        console.Error.WriteLine($"  - {detail}");
                    }
                }
            }
        }

        internal static List<string> ComputeLineDiff(string oldText, string newText)
        {
            var a = SplitLines(oldText);
            var b = SplitLines(newText);

            var result = new List<string>();
            if (a.Length == 0 && b.Length == 0)
            {
                return result;
            }

            // Use DP LCS up to reasonable text size; simple fallback beyond 800 lines to keep diff instant
            if (a.Length * b.Length > 640000)
            {
                foreach (var line in a) result.Add("- " + line);
                foreach (var line in b) result.Add("+ " + line);
                return result;
            }

            var dp = new int[a.Length + 1, b.Length + 1];
            for (int i = a.Length - 1; i >= 0; i--)
            {
                for (int j = b.Length - 1; j >= 0; j--)
                {
                    dp[i, j] = string.Equals(a[i], b[j], StringComparison.Ordinal)
                        ? dp[i + 1, j + 1] + 1
                        : Math.Max(dp[i + 1, j], dp[i, j + 1]);
                }
            }

            bool anyDiff = false;
            int x = 0, y = 0;
            while (x < a.Length && y < b.Length)
            {
                if (string.Equals(a[x], b[y], StringComparison.Ordinal))
                {
                    result.Add("  " + a[x]);
                    x++;
                    y++;
                }
                else if (dp[x + 1, y] >= dp[x, y + 1])
                {
                    anyDiff = true;
                    result.Add("- " + a[x++]);
                }
                else
                {
                    anyDiff = true;
                    result.Add("+ " + b[y++]);
                }
            }

            while (x < a.Length)
            {
                anyDiff = true;
                result.Add("- " + a[x++]);
            }

            while (y < b.Length)
            {
                anyDiff = true;
                result.Add("+ " + b[y++]);
            }

            return anyDiff ? result : new List<string>();
        }

        private static string[] SplitLines(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return Array.Empty<string>();
            }

            return text.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n');
        }

        private static CliOutputFormat ToCliFormat(XrmToolBox.Cli.Infrastructure.OutputFormat fmt)
        {
            switch (fmt)
            {
                case XrmToolBox.Cli.Infrastructure.OutputFormat.Json: return CliOutputFormat.Json;
                case XrmToolBox.Cli.Infrastructure.OutputFormat.Csv: return CliOutputFormat.Csv;
                default: return CliOutputFormat.Table;
            }
        }

        private static XrmToolBox.Cli.Infrastructure.OutputFormat ToOutputFormat(CliOutputFormat fmt)
        {
            switch (fmt)
            {
                case CliOutputFormat.Json: return XrmToolBox.Cli.Infrastructure.OutputFormat.Json;
                case CliOutputFormat.Csv: return XrmToolBox.Cli.Infrastructure.OutputFormat.Csv;
                default: return XrmToolBox.Cli.Infrastructure.OutputFormat.Table;
            }
        }
    }
}
