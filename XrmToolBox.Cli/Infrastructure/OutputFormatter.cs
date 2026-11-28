using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace XrmToolBox.Cli.Infrastructure
{
    public static class OutputFormatter
    {
        public static void WriteData(
            ICliConsole console,
            OutputFormat format,
            object jsonPayload,
            string[] headers,
            IEnumerable<string[]> rows)
        {
            switch (format)
            {
                case OutputFormat.Json:
                    console.Out.WriteLine(JsonConvert.SerializeObject(jsonPayload, Formatting.Indented));
                    break;
                case OutputFormat.Csv:
                    WriteCsv(console, headers, rows);
                    break;
                case OutputFormat.Table:
                default:
                    WriteTable(console, headers, rows);
                    break;
            }
        }

        public static void WriteObject(
            ICliConsole console,
            OutputFormat format,
            object jsonPayload,
            IEnumerable<KeyValuePair<string, string>> properties)
        {
            if (format == OutputFormat.Json)
            {
                console.Out.WriteLine(JsonConvert.SerializeObject(jsonPayload, Formatting.Indented));
                return;
            }

            if (format == OutputFormat.Csv)
            {
                WriteCsv(console, new[] { "Property", "Value" }, properties.Select(p => new[] { p.Key, p.Value }));
                return;
            }

            var list = properties.ToList();
            if (list.Count == 0)
            {
                return;
            }

            var width = list.Max(p => p.Key?.Length ?? 0);
            foreach (var kvp in list)
            {
                console.Out.WriteLine($"{(kvp.Key ?? string.Empty).PadRight(width)} : {kvp.Value ?? string.Empty}");
            }
        }

        public static void WriteTable(ICliConsole console, string[] headers, IEnumerable<string[]> rows)
        {
            var rowList = rows?.ToList() ?? new List<string[]>();
            if (headers == null || headers.Length == 0)
            {
                return;
            }

            if (rowList.Count == 0)
            {
                console.Out.WriteLine("(no items)");
                return;
            }

            var widths = new int[headers.Length];
            for (int c = 0; c < headers.Length; c++)
            {
                widths[c] = headers[c]?.Length ?? 0;
            }

            foreach (var row in rowList)
            {
                for (int c = 0; c < headers.Length && c < row.Length; c++)
                {
                    var len = (row[c] ?? string.Empty).Length;
                    if (len > widths[c]) widths[c] = len;
                }
            }

            for (int c = 0; c < widths.Length; c++)
            {
                if (widths[c] > 60) widths[c] = 60;
            }

            console.Out.WriteLine(FormatRow(headers, widths));
            console.Out.WriteLine(string.Join("  ", widths.Select(w => new string('-', w))));
            foreach (var row in rowList)
            {
                console.Out.WriteLine(FormatRow(row, widths));
            }
        }

        public static void WriteCsv(ICliConsole console, string[] headers, IEnumerable<string[]> rows)
        {
            if (headers != null && headers.Length > 0)
            {
                console.Out.WriteLine(string.Join(",", headers.Select(EscapeCsv)));
            }

            if (rows == null) return;
            foreach (var row in rows)
            {
                console.Out.WriteLine(string.Join(",", row.Select(EscapeCsv)));
            }
        }

        private static string FormatRow(string[] cells, int[] widths)
        {
            var sb = new StringBuilder();
            for (int c = 0; c < widths.Length; c++)
            {
                if (c > 0) sb.Append("  ");
                var val = c < cells.Length ? (cells[c] ?? string.Empty) : string.Empty;
                val = val.Replace("\r", " ").Replace("\n", " ");
                if (val.Length > widths[c])
                {
                    val = widths[c] > 3 ? val.Substring(0, widths[c] - 3) + "..." : val.Substring(0, widths[c]);
                }
                sb.Append(c == widths.Length - 1 ? val : val.PadRight(widths[c]));
            }
            return sb.ToString();
        }

        private static string EscapeCsv(string value)
        {
            var s = value ?? string.Empty;
            if (s.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0)
            {
                return "\"" + s.Replace("\"", "\"\"") + "\"";
            }
            return s;
        }
    }
}
