# Third-party notices

**SqlDb Transfer** is © 2026 Per Hejndorf and is licensed under the [MIT License](LICENSE), except where stated below. This file lists the third-party components and assets it uses, each under its own licence. Licence texts and copyright notices are kept by the upstream projects at the *Source* links; where a licence requires its notice to travel with binaries, the upstream package already carries it.

_Last reviewed: 2026-12-30. Versions are the ones resolved in this repository at that date; Dependabot keeps them current, so check the project files for the exact version of a given release._

## Libraries included in the application

| Library | Version | Licence | Source | Modified |
|---|---|---|---|---|
| Microsoft.Data.Sqlite, with Microsoft.Data.Sqlite.Core | 10.0.16 | MIT | [NuGet](https://www.nuget.org/packages/Microsoft.Data.Sqlite/10.0.16) · [source](https://github.com/dotnet/efcore) | No |
| SQLitePCLRaw (bundle, core, lib and provider e_sqlite3) | 2.1.14 | Apache-2.0 | [NuGet](https://www.nuget.org/packages/SQLitePCLRaw.bundle_e_sqlite3/2.1.14) · [source](https://github.com/ericsink/SQLitePCL.raw) | No |
| SQLite, through SQLitePCLRaw | as resolved | Public domain | [source](https://sqlite.org) | No |
| MySqlConnector | 3.1.0 | MIT | [NuGet](https://www.nuget.org/packages/MySqlConnector/3.1.0) · [source](https://github.com/mysql-net/MySqlConnector) | No |
| Microsoft.Extensions.Logging.Abstractions and Microsoft.Extensions.DependencyInjection.Abstractions, through MySqlConnector | 10.0.16 | MIT | [NuGet](https://www.nuget.org/packages/Microsoft.Extensions.Logging.Abstractions/10.0.16) · [source](https://github.com/dotnet/dotnet) | No |
| CommunityToolkit.Mvvm | 8.4.2 | MIT | [NuGet](https://www.nuget.org/packages/CommunityToolkit.Mvvm/8.4.2) · [source](https://github.com/CommunityToolkit/dotnet) | No |
| Velopack | 1.3.39-g8d2844f | MIT | [NuGet](https://www.nuget.org/packages/Velopack/1.3.39-g8d2844f) · [source](https://github.com/velopack/velopack) | No |

## Assets

| Asset | Licence | Notes |
|---|---|---|
| App icon (`src/SqlDbTransfer.Wpf/app.ico`, `tools/app-512.png`) | MIT, as this repository | Drawn by `tools/make_icon.py` |
| Buy Me a Coffee button (`src/SqlDbTransfer.Wpf/Assets/bmc-button.png`) | Buy Me a Coffee brand asset | Used as a link to the author's page |
| Screenshot (`images/screenshot.png`) | MIT, as this repository | Taken of the app itself |

## Runtime requirements, not included

| Component | Licence | Source |
|---|---|---|
| .NET 10 Desktop Runtime | MIT | [dotnet.microsoft.com](https://dotnet.microsoft.com/download/dotnet/10.0); the installer adds it when missing |

## Development tools, not included

| Tool | Licence | Used for |
|---|---|---|
| xUnit, Microsoft.NET.Test.Sdk | Apache-2.0 / MIT | The test project |
| Pillow | MIT-CMU (HPND) | `tools/make_icon.py` |
| vpk (Velopack CLI) | MIT | Packing releases |
