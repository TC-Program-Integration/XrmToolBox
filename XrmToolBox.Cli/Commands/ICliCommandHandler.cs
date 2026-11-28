using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using XrmToolBox.Cli.Infrastructure;

namespace XrmToolBox.Cli.Commands
{
    public interface ICliCommandHandler
    {
        string Name { get; }
        IReadOnlyList<string> Aliases { get; }
        string Description { get; }
        void WriteHelp(ICliConsole console);
        Task<int> ExecuteAsync(ParsedCliArgs args, CliRuntimeServices services, CancellationToken cancellationToken);
    }
}
