using System;
using System.Threading;
using XrmToolBox.Cli.Infrastructure;
using XrmToolBox.Core.Runtime;

namespace XrmToolBox.Cli
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            AssemblyRedirector.RegisterStandardRedirects();

            using (var cts = new CancellationTokenSource())
            using (var services = new CliRuntimeServices())
            {
                Console.CancelKeyPress += (sender, eventArgs) =>
                {
                    eventArgs.Cancel = true;
                    cts.Cancel();
                };

                var app = new CliApplication();
                return app.RunAsync(args, services, cts.Token).GetAwaiter().GetResult();
            }
        }
    }
}
