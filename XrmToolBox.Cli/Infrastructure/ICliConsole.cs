using System;
using System.IO;
using System.Text;

namespace XrmToolBox.Cli.Infrastructure
{
    public interface ICliConsole
    {
        TextWriter Out { get; }
        TextWriter Error { get; }
        TextReader In { get; }
        bool IsInputRedirected { get; }

        string ReadLine();
        string ReadSecret(string prompt);
        bool Confirm(string prompt, bool defaultYes = false);
    }

    public class SystemCliConsole : ICliConsole
    {
        public TextWriter Out => Console.Out;
        public TextWriter Error => Console.Error;
        public TextReader In => Console.In;
        public bool IsInputRedirected => Console.IsInputRedirected;

        public string ReadLine() => Console.ReadLine();

        public string ReadSecret(string prompt)
        {
            if (IsInputRedirected)
            {
                return Console.In.ReadLine();
            }

            Console.Error.Write(prompt);
            var sb = new StringBuilder();
            while (true)
            {
                var key = Console.ReadKey(intercept: true);
                if (key.Key == ConsoleKey.Enter)
                {
                    Console.Error.WriteLine();
                    break;
                }
                if (key.Key == ConsoleKey.Backspace)
                {
                    if (sb.Length > 0)
                    {
                        sb.Length--;
                    }
                }
                else if (!char.IsControl(key.KeyChar))
                {
                    sb.Append(key.KeyChar);
                }
            }

            return sb.ToString();
        }

        public bool Confirm(string prompt, bool defaultYes = false)
        {
            if (IsInputRedirected)
            {
                return false;
            }

            var suffix = defaultYes ? " [Y/n]: " : " [y/N]: ";
            Console.Error.Write(prompt + suffix);
            var raw = Console.ReadLine();
            if (raw == null)
            {
                return false;
            }

            var input = raw.Trim();
            if (string.IsNullOrEmpty(input))
            {
                return defaultYes;
            }

            return string.Equals(input, "y", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(input, "yes", StringComparison.OrdinalIgnoreCase);
        }
    }
}
