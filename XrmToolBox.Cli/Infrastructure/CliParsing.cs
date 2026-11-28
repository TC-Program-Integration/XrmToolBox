using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Web;

namespace XrmToolBox.Cli.Infrastructure
{
    public enum OutputFormat
    {
        Table,
        Json,
        Csv
    }

    public class CliGlobalOptions
    {
        public string OverridePath { get; set; }
        public OutputFormat Format { get; set; } = OutputFormat.Table;
        public bool Quiet { get; set; }
        public bool Verbose { get; set; }
        public bool NonInteractive { get; set; }
        public bool HelpRequested { get; set; }
        public bool VersionRequested { get; set; }
        public string ProtocolPlugin { get; set; }
        public string ProtocolConnection { get; set; }
        public string ProtocolData { get; set; }
    }

    public class ParsedCliArgs
    {
        public CliGlobalOptions Global { get; } = new CliGlobalOptions();
        public List<string> Positionals { get; } = new List<string>();
        public Dictionary<string, List<string>> Options { get; } = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        public List<string> PassthroughArgs { get; } = new List<string>();
        public Dictionary<string, string> PassthroughOptions { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public List<string> PassthroughPositionals { get; } = new List<string>();
        public string[] RawArgs { get; set; }

        public string GetOption(params string[] names)
        {
            foreach (var name in names)
            {
                if (Options.TryGetValue(name, out var values) && values.Count > 0)
                {
                    return values[values.Count - 1];
                }
            }
            return null;
        }

        public IReadOnlyList<string> GetAllOptions(params string[] names)
        {
            var list = new List<string>();
            foreach (var name in names)
            {
                if (Options.TryGetValue(name, out var values))
                {
                    list.AddRange(values);
                }
            }
            return list;
        }

        public bool HasFlag(params string[] names)
        {
            foreach (var name in names)
            {
                if (Options.TryGetValue(name, out var values))
                {
                    if (values.Count == 0) return true;
                    var last = values[values.Count - 1];
                    if (string.IsNullOrEmpty(last) || !string.Equals(last, "false", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
            return false;
        }
    }

    public static class CliParser
    {
        private static readonly HashSet<string> GlobalFlagNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "json", "quiet", "q", "verbose", "v", "non-interactive", "help", "h", "version"
        };

        private static readonly HashSet<string> KnownFlagOptions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "json", "quiet", "q", "verbose", "v", "non-interactive", "help", "h", "version",
            "cli-only", "include-hidden", "mvp", "open-source", "updates-only",
            "accept-license", "defer-restart", "all", "yes", "y",
            "no-save-secret", "clear-impersonation", "secret-stdin", "password-stdin",
            "use-mfa", "mfa", "no-connection", "interactive", "i",
            "all-pages", "custom-only", "attributes", "managed", "unmanaged",
            "overwrite", "publish", "async"
        };

        public static ParsedCliArgs Parse(string[] args, ISet<string> extraFlagNames = null)
        {
            var parsed = new ParsedCliArgs { RawArgs = args };
            if (args == null || args.Length == 0)
            {
                return parsed;
            }

            // Support xrmtoolbox: URL protocol syntax
            var protocolArg = args.FirstOrDefault(a => a != null && a.StartsWith("xrmtoolbox:", StringComparison.OrdinalIgnoreCase));
            if (protocolArg != null)
            {
                ParseProtocolUri(protocolArg, parsed);
            }

            var inPassthrough = false;
            for (int i = 0; i < args.Length; i++)
            {
                var arg = args[i];
                if (arg == null) continue;

                if (inPassthrough)
                {
                    parsed.PassthroughArgs.Add(arg);
                    continue;
                }

                if (arg == "--")
                {
                    inPassthrough = true;
                    continue;
                }

                if (arg.StartsWith("/overridepath:", StringComparison.OrdinalIgnoreCase))
                {
                    parsed.Global.OverridePath = arg.Substring("/overridepath:".Length).Trim().Trim('"');
                    continue;
                }

                if (arg.StartsWith("/plugin:", StringComparison.OrdinalIgnoreCase))
                {
                    AddOption(parsed.Options, "plugin", arg.Substring("/plugin:".Length).Trim().Trim('"'));
                    continue;
                }

                if (arg.StartsWith("/connection:", StringComparison.OrdinalIgnoreCase))
                {
                    AddOption(parsed.Options, "connection", arg.Substring("/connection:".Length).Trim().Trim('"'));
                    continue;
                }

                if (arg.StartsWith("--"))
                {
                    var body = arg.Substring(2);
                    string key;
                    string value = null;
                    var eq = body.IndexOf('=');
                    if (eq >= 0)
                    {
                        key = body.Substring(0, eq);
                        value = body.Substring(eq + 1);
                    }
                    else
                    {
                        key = body;
                    }

                    if (!HandleGlobalOption(key, value, args, ref i, parsed))
                    {
                        if (value == null && !IsKnownFlag(key, extraFlagNames) && i + 1 < args.Length && !IsOptionLike(args[i + 1]))
                        {
                            value = args[++i];
                        }
                        AddOption(parsed.Options, key, value ?? "true");
                    }
                    continue;
                }

                if (arg.StartsWith("-") && arg.Length > 1 && !char.IsDigit(arg[1]))
                {
                    var key = arg.Substring(1);
                    string value = null;
                    var eq = key.IndexOf('=');
                    if (eq >= 0)
                    {
                        value = key.Substring(eq + 1);
                        key = key.Substring(0, eq);
                    }

                    if (!HandleGlobalOption(key, value, args, ref i, parsed))
                    {
                        if (value == null && !IsKnownFlag(key, extraFlagNames) && i + 1 < args.Length && !IsOptionLike(args[i + 1]))
                        {
                            value = args[++i];
                        }
                        AddOption(parsed.Options, key, value ?? "true");
                    }
                    continue;
                }

                if (!arg.StartsWith("xrmtoolbox:", StringComparison.OrdinalIgnoreCase))
                {
                    parsed.Positionals.Add(arg);
                }
            }

            ParsePassthroughTokens(parsed, extraFlagNames);
            return parsed;
        }

        private static bool HandleGlobalOption(string key, string inlineValue, string[] args, ref int index, ParsedCliArgs parsed)
        {
            if (string.Equals(key, "override-path", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(key, "overridepath", StringComparison.OrdinalIgnoreCase))
            {
                var val = inlineValue ?? (index + 1 < args.Length ? args[++index] : string.Empty);
                parsed.Global.OverridePath = val.Trim('"');
                return true;
            }

            if (string.Equals(key, "format", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(key, "f", StringComparison.OrdinalIgnoreCase))
            {
                var isPluginRun = parsed.Positionals.Count > 0 &&
                    (string.Equals(parsed.Positionals[0], "run", StringComparison.OrdinalIgnoreCase) ||
                     (string.Equals(parsed.Positionals[0], "plugin", StringComparison.OrdinalIgnoreCase) &&
                      parsed.Positionals.Count > 1 &&
                      string.Equals(parsed.Positionals[1], "run", StringComparison.OrdinalIgnoreCase)));
                if (string.Equals(key, "f", StringComparison.OrdinalIgnoreCase) && isPluginRun)
                {
                    var peek = inlineValue ?? (index + 1 < args.Length ? args[index + 1] : null);
                    if (string.IsNullOrEmpty(peek) || !Enum.TryParse<OutputFormat>(peek, true, out _))
                    {
                        return false;
                    }
                }

                var val = inlineValue ?? (index + 1 < args.Length ? args[++index] : "table");
                if (Enum.TryParse<OutputFormat>(val, true, out var fmt))
                {
                    parsed.Global.Format = fmt;
                }
                else
                {
                    throw new ArgumentException($"Invalid output format '{val}'. Supported formats: table, json, csv.");
                }
                return true;
            }

            if (!GlobalFlagNames.Contains(key))
            {
                return false;
            }

            var flagEnabled = inlineValue == null || !string.Equals(inlineValue, "false", StringComparison.OrdinalIgnoreCase);
            switch (key.ToLowerInvariant())
            {
                case "json":
                    if (flagEnabled) parsed.Global.Format = OutputFormat.Json;
                    break;
                case "quiet":
                case "q":
                    parsed.Global.Quiet = flagEnabled;
                    break;
                case "verbose":
                case "v":
                    parsed.Global.Verbose = flagEnabled;
                    break;
                case "non-interactive":
                    parsed.Global.NonInteractive = flagEnabled;
                    break;
                case "help":
                case "h":
                    parsed.Global.HelpRequested = flagEnabled;
                    break;
                case "version":
                    parsed.Global.VersionRequested = flagEnabled;
                    break;
            }
            return true;
        }

        private static bool IsKnownFlag(string key, ISet<string> extraFlagNames) =>
            KnownFlagOptions.Contains(key) || (extraFlagNames != null && extraFlagNames.Contains(key));

        private static void ParsePassthroughTokens(ParsedCliArgs parsed, ISet<string> extraFlagNames = null)
        {
            for (int i = 0; i < parsed.PassthroughArgs.Count; i++)
            {
                var tok = parsed.PassthroughArgs[i];
                if (tok.StartsWith("--") && tok.Length > 2)
                {
                    var body = tok.Substring(2);
                    var eq = body.IndexOf('=');
                    if (eq >= 0)
                    {
                        parsed.PassthroughOptions[body.Substring(0, eq)] = body.Substring(eq + 1);
                    }
                    else if (!IsKnownFlag(body, extraFlagNames) && i + 1 < parsed.PassthroughArgs.Count && !IsOptionLike(parsed.PassthroughArgs[i + 1]))
                    {
                        parsed.PassthroughOptions[body] = parsed.PassthroughArgs[++i];
                    }
                    else
                    {
                        parsed.PassthroughOptions[body] = "true";
                    }
                }
                else if (tok.StartsWith("-") && tok.Length > 1 && !char.IsDigit(tok[1]))
                {
                    var key = tok.Substring(1);
                    var eq = key.IndexOf('=');
                    if (eq >= 0)
                    {
                        parsed.PassthroughOptions[key.Substring(0, eq)] = key.Substring(eq + 1);
                    }
                    else if (!IsKnownFlag(key, extraFlagNames) && i + 1 < parsed.PassthroughArgs.Count && !IsOptionLike(parsed.PassthroughArgs[i + 1]))
                    {
                        parsed.PassthroughOptions[key] = parsed.PassthroughArgs[++i];
                    }
                    else
                    {
                        parsed.PassthroughOptions[key] = "true";
                    }
                }
                else
                {
                    parsed.PassthroughPositionals.Add(tok);
                }
            }
        }

        private static void ParseProtocolUri(string protocolArg, ParsedCliArgs parsed)
        {
            var idx = protocolArg.IndexOf(':');
            if (idx < 0 || idx + 1 >= protocolArg.Length) return;

            var decoded = HttpUtility.UrlDecode(protocolArg.Substring(idx + 1));
            var rg = new Regex(@"\/([a-zA-Z]*)\:\""(.*?)\""", RegexOptions.Multiline | RegexOptions.Singleline);
            foreach (Match match in rg.Matches(decoded))
            {
                if (match.Groups.Count != 3) continue;
                var k = match.Groups[1].Value.ToLowerInvariant();
                var v = match.Groups[2].Value;
                if (k == "plugin") parsed.Global.ProtocolPlugin = v;
                else if (k == "connection") parsed.Global.ProtocolConnection = v;
                else if (k == "data") parsed.Global.ProtocolData = v;
            }
        }

        private static bool IsOptionLike(string arg) =>
            arg == "--" ||
            (arg.StartsWith("--") && arg.Length > 2) ||
            (arg.StartsWith("-") && arg.Length > 1 && !char.IsDigit(arg[1]));

        private static void AddOption(Dictionary<string, List<string>> dict, string key, string value)
        {
            if (!dict.TryGetValue(key, out var list))
            {
                list = new List<string>();
                dict[key] = list;
            }
            list.Add(value);
        }
    }
}
