# SqlDb Transfer

[![Release](https://img.shields.io/github/v/release/kreaton/SqlDbTransfer)](https://github.com/kreaton/SqlDbTransfer/releases/latest)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue)](LICENSE)
![Windows](https://img.shields.io/badge/platform-Windows-lightgrey)
![.NET 10](https://img.shields.io/badge/.NET-10-lightgrey)
![WPF](https://img.shields.io/badge/UI-WPF-lightgrey)
[![GitHub stars](https://img.shields.io/github/stars/kreaton/SqlDbTransfer?style=flat&logo=github&color=yellow)](https://github.com/kreaton/SqlDbTransfer/stargazers)

⭐ If SqlDb Transfer earns a place on your machine, [star it on GitHub](https://github.com/kreaton/SqlDbTransfer). It's free, made by one developer, and stars are how other people find it. I'd also be grateful if you <a href="https://www.buymeacoffee.com/phejndorf"><img src="https://img.shields.io/badge/buy%20me%20a%20coffee-FFDD00?style=flat&logo=buymeacoffee&logoColor=black" alt="buy me a coffee ☕" align="top"></a> to show your appreciation.

⬇️ **[Download the installer](https://github.com/kreaton/SqlDbTransfer/releases/latest/download/SqlDbTransfer-win-Setup.exe)** · [How to install](#install)

![SqlDb Transfer with a MariaDB database on the left, a SQLite file on the right, and the tables to copy below](images/screenshot.png)

**Copies databases between MariaDB (or MySQL) and SQLite, in either direction. For Windows.**

Choose the server and the file, load the tables, tick the ones you want and start. Tables, rows, indexes, foreign keys and simple views come along, every row count is checked, and whatever can't be carried over is listed.

## Install

**[Download the installer](https://github.com/kreaton/SqlDbTransfer/releases/latest/download/SqlDbTransfer-win-Setup.exe)** and run it. If your PC doesn't have the .NET 10 Desktop Runtime yet, the installer adds it.

The installer isn't code-signed and not many people have downloaded it yet, so expect warnings along the way.

The [illustrated install guide](https://kreaton.github.io/WindowsApps/#install) shows each step, and also covers [other blockers](https://kreaton.github.io/WindowsApps/#blocked) such as Smart App Control, antivirus and work PCs.

**You only need to install it once: the app updates itself.** It checks for a newer version each time it starts, downloads it in the background and installs it when you close the app.

## What it does

- **Both directions**: the arrow in the middle switches between MariaDB to SQLite and SQLite to MariaDB.
- **Failure or cancellation while copying leaves the target as it was.** SQLite is written in one transaction. MariaDB is loaded into `sdt_*` tables that take over the real names only when every row is in.
- **Row counts are verified** for every table.
- **Anything that cannot be carried over is listed as a warning.** Triggers, stored routines, CHECK constraints, FULLTEXT, SPATIAL and expression indexes are not transferred. ENUM and SET become plain text.

## Good to know

- **Types come from the data as well as the declaration** when going to MariaDB, because SQLite does not enforce types. A column whose values do not fit its declared type gets a wider one, with a warning.
- **A round trip changes some types:** auto-increment keys, and the columns that refer to them, come back as `BIGINT`; `FLOAT` comes back as `DOUBLE`, `CHAR` as `VARCHAR`, and the TEXT and BLOB sizes as `LONGTEXT` and `LONGBLOB`.
- **Decimals with more than 15 digits are stored as text in SQLite** (declared `DECIMALTEXT`) to stay exact.
- **`TIMESTAMP` values are stored in SQLite as UTC.**
- **Views are optional and best effort.** Their SQL is copied nearly as is, and can give different results.
- **Replace existing tables** deletes the tables in the target that have the same names. Make a backup first if they matter.
- The app remembers its connection fields in `%AppData%\SqlDbTransfer\settings.json`. The password is never saved.
- The only network traffic is to the server you choose, and the update check against this repository's releases.
- The version is shown in **About**, with the build time and commit.

## Credits

Made by Per Hejndorf, with Claude (Anthropic). **About** lists the libraries too.

- [Microsoft.Data.Sqlite](https://learn.microsoft.com/dotnet/standard/data/sqlite/) and [MySqlConnector](https://mysqlconnector.net) (MIT), for the databases
- [CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet) (MIT), for the window
- [Velopack](https://velopack.io) (MIT), for installs and updates

© 2026 Per Hejndorf

---

## For developers

The app is built with WPF on .NET 10. Installs and updates use Velopack.

| Folder | What's there |
|---|---|
| `src/SqlDbTransfer.Core` | The transfer library. No UI dependency; runs on Windows, Linux and macOS |
| `src/SqlDbTransfer.Wpf` | The Windows app, with the About box, version stamping (`BuildInfo`), background updates (`Updater`) and Velopack's start-up hook (`Program`) |
| `tests/SqlDbTransfer.Core.Tests` | xUnit tests, plus integration tests against a real server |
| `tools/make_icon.py` | Draws the app icon (Python with Pillow) |

### Use from code

```csharp
var server = new MariaDbSettings { Host = "localhost", Database = "shop", User = "me", Password = "..." };
var transfer = DatabaseTransfer.Create(TransferDirection.MariaDbToSqlite, server, "shop.db");
var report = await transfer.RunAsync(new TransferOptions { ReplaceExisting = true });
foreach (var message in report.Messages) Console.WriteLine(message);
```

### Build and run

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). You can also open `SqlDbTransfer.slnx` in a Visual Studio version that supports .NET 10, or in Rider.

```powershell
dotnet build SqlDbTransfer.slnx
```

```powershell
dotnet run --project src/SqlDbTransfer.Wpf
```

### Test

```powershell
dotnet test tests/SqlDbTransfer.Core.Tests
```

The integration tests are skipped unless a test server is given, as `host;port;user;password`. They create and drop their own databases:

```powershell
$env:SQLDBTRANSFER_TEST_SERVER = "127.0.0.1;3307;user;password"
```

### Releases

Every push to `main` runs the tests, also against a MariaDB server (`.github/workflows/mariadb-tests.yml`), and, if they pass, builds and publishes the next version as a GitHub release (`.github/workflows/release.yml`, which runs `src/SqlDbTransfer.Wpf/BuildRelease.ps1` with [Velopack](https://velopack.io)). To push without releasing, add `[skip ci]` to the commit message. To build an installer locally without publishing, run `src\SqlDbTransfer.Wpf\BuildRelease.ps1 -LocalOnly`. It needs the vpk tool at the same version as the Velopack package:

```powershell
dotnet tool install -g vpk --version 1.3.39-g8d2844f
```

The repository must stay public, because the update check reads its releases without logging in.

### Versioning

Major.Minor is set by hand in [`Directory.Build.props`](Directory.Build.props). `BuildRelease.ps1` continues the patch number from the latest GitHub release with that Major.Minor; local builds are x.y.0. The .NET SDK adds the git commit, and `Directory.Build.props` stamps the build time.

## Changelog

See [CHANGELOG.md](https://github.com/kreaton/SqlDbTransfer/blob/changelog/CHANGELOG.md) for what changed in each release. It is rebuilt from the commit history after every release (`.github/workflows/changelog.yml`).

## License & Authorship

This project is distributed under the terms of the [MIT License](LICENSE).

**AI authorship note:** Most of the source code in this repository was generated with AI coding agents (Claude Code), under my direction and review. Purely AI-generated material may not be eligible for copyright protection in some jurisdictions. To the extent any part of this project is protected by copyright, it is licensed under the MIT License, and the license's warranty and liability disclaimers apply to the project as a whole.

<!-- notices:start -->
### Independent development

SqlDb Transfer is an independent, personal project developed by Per Hejndorf. It is not affiliated with, endorsed by or sponsored by MariaDB, Oracle, the SQLite project, Microsoft or any other rights holder. Product names and logos are trademarks of their respective owners and are used only to identify the services and tools the project works with.

### Third-party notices and asset provenance

[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) lists every third-party library the project uses, with version, licence, source and whether it was modified. It also records where the icon and images came from and how they are licensed.
<!-- notices:end -->
