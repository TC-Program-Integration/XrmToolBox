# XrmToolBox

[![Join the chat at https://gitter.im/MscrmTools/XrmToolBox](https://badges.gitter.im/Join%20Chat.svg)](https://gitter.im/MscrmTools/XrmToolBox?utm_source=badge&utm_medium=badge&utm_campaign=pr-badge&utm_content=badge)

[![Build status](https://ci.appveyor.com/api/projects/status/dp6r9n9vhcprpur6?svg=true)](https://ci.appveyor.com/project/MscrmTools/xrmtoolbox)


XrmToolBox is a Windows application that connects to the Common Data Service for Apps (CDS). Dynamics 365 Customer Engagement (CE) applications, like Dynamics 365 for Sales, Service or Talent also use the Common Data Service for Apps as their foundational data service. XrmToolBox, provides tools to ease customization, configuration and operation tasks for anything built on CDS, including Dynamics 365 CE (formerly CRM) and model-driven PowerApps. It is shipped with more than 30 plugins to make administration, customization or configuration tasks easier and less time consuming.

One of the great points about XrmToolBox is its capability to welcome external plugins written by other developers, just by implementing specific parts of XrmToolBox code.

# Documentation
The documentation is available through the [Wiki](https://github.com/MscrmTools/XrmToolBox/wiki) of XrmToolBox's GitHub repository. You will find information about prerequisites, a list of existing plugins, help on how to connect to your Microsoft Dynamics CRM deployment and much more…
If you feel you can contribute to this documentation, please create a GitHub account and help me to fill the [Wiki](https://github.com/MscrmTools/XrmToolBox/wiki) with as much interesting content as possible.

# XrmToolBox CLI

This repository is a modified fork of [MscrmTools/XrmToolBox](https://github.com/MscrmTools/XrmToolBox) (GNU General Public License v3.0 — see [LICENSE.txt](LICENSE.txt)), modified in 2026 to add `XrmToolBox.Cli.exe`, `XrmToolBox.Core`, and plugin CLI extensibility interfaces (`IXrmToolBoxCliPlugin`, `IXrmToolBoxInteractiveCliPlugin`, `ICliInteraction`).

`XrmToolBox.Cli.exe` provides headless and interactive CLI access to connections, plugins, Tool Library management, Dataverse commands, and configuration. Prebuilt `XrmToolbox.zip` bundles containing both `XrmToolBox.exe` and `XrmToolBox.Cli.exe` are published on [GitHub Releases](https://github.com/TC-Program-Integration/XrmToolBox/releases) for `v*` tags.

**Documentation**: [XrmToolBox CLI documentation](https://tc-program-integration.github.io/docs/tools/xrmtoolbox-cli/overview/)

Build the CLI (or the full solution):

```powershell
dotnet build XrmToolBox.Cli/XrmToolBox.Cli.csproj -c Release
# or
dotnet build XrmToolBox.sln -c Release
```

Both Release output paths are supported:
- `XrmToolBox.Cli\bin\Release\XrmToolBox.Cli.exe` (automatically stages `XrmToolBox.exe` and desktop plugin host assemblies on build so plugins referencing `XrmToolBox.exe` load cleanly)
- `XrmToolBox\bin\Release\XrmToolBox.Cli.exe` (alongside desktop `XrmToolBox.exe`)

Examples:

```powershell
XrmToolBox.Cli.exe plugin list --cli-only
XrmToolBox.Cli.exe plugin rescan
XrmToolBox.Cli.exe run <plugin-or-command> --help
```

# Report bugs or make suggestions
If you have faced a bug or would like to make a suggestion to improve XrmToolBox and its included plugins, please go the [suggestions](https://github.com/MscrmTools/XrmToolBox/issues) section of XrmToolBox GitHub repository. You will have to create an account if you don't have one yet.

# Support XrmToolBox

XrmToolBox is a free tool and will remain like this. But if you think this tool has improved your productivity or saved you time on your Microsoft Dynamics CRM project, then you can help me by donating whatever amount you want through [PayPal](https://www.xrmtoolbox.com/donators/).
