# Ex2Ex

[![Join Ex2Ex on Discord](https://img.shields.io/badge/Discord-Join%20Ex2Ex-5865F2?logo=discord&logoColor=white)](https://discord.gg/dJTVnu6wBS)

**One Core. Endless Extensions.**

An overlay and plugin framework for Path of Exile 2.

**[插件来源与鸣谢 / Plugin Sources & Credits](PLUGIN_SOURCES.md)**

Ex2Ex is a Windows x64 .NET overlay application with a plugin-based architecture. The main executable reads data from a running game process, renders an ImGui/ClickableTransparentOverlay UI, and loads plugins from the runtime `Plugins` directory.

This guide is written for users who want to build and run the project from Visual Studio without using command-line tools.

## Community

[Join the Ex2Ex Discord](https://discord.gg/dJTVnu6wBS) for announcements in #releases, setup help, plugin discussions, and feedback.

## Upgrade from GameHelper2

Download the Ex2Ex ZIP manually from [Releases](https://github.com/JoongDa/Ex2Ex/releases), extract it to a new folder, and run Ex2Ex.Launcher.exe. The old Launcher cannot install packages with the new executable names.

## Update the core

Run `update-core.bat -CheckOnly` to preview changes from Gordin/GameHelper2.
Run `update-core.bat` to merge the core in an isolated workspace and build
the solution before applying source changes. A conflict or failed build stops
the update. Requires Git 2.38+ and the .NET SDK used by this solution.

The entire `Plugins/` directory stays local. Commit the updated core baseline
with the source changes and rebuild locally to refresh the runtime DLLs.

Reports and backups are under `.plugin-sync/`. Run `restore-core.bat` to
undo the latest update. Restore stops if an affected file has changed.

## Required Tools

Install these items before opening the project:

- [Visual Studio](https://visualstudio.microsoft.com/downloads/) for Windows. Visual Studio Community is enough.
- Visual Studio workload: [.NET desktop development](https://learn.microsoft.com/en-us/visualstudio/install/workload-component-id-vs-community?view=visualstudio).
- [.NET 10 SDK for Windows x64](https://dotnet.microsoft.com/en-us/download/dotnet/10.0). The Desktop Runtime alone is not enough for compiling; the SDK is required.
- The project source code. You can download it as a ZIP from the repository page, use [GitHub Desktop](https://desktop.github.com/), or use Visual Studio's `Clone a repository` screen.

If Visual Studio reports that `net10.0-windows` is not supported, update Visual Studio and install the .NET 10 SDK from the link above.

## Project Settings

- Solution file: [`GameOverlay.sln`](GameOverlay.sln)
- Target framework: `net10.0-windows`
- Runtime identifier: `win-x64`
- Build platform shown in Visual Studio: `Any CPU`
- Actual output architecture: x64
- Main application project: [`GameHelper/GameHelper.csproj`](GameHelper/GameHelper.csproj)
- Launcher project: [`Launcher/Launcher.csproj`](Launcher/Launcher.csproj)
- Shared runtime setting: [`Directory.Build.props`](Directory.Build.props)
- NuGet package configuration: [`NuGet.config`](NuGet.config)

The solution platform is named `Any CPU`, but the projects set `PlatformTarget` to `x64` and the repository sets `RuntimeIdentifier` to `win-x64`.

## Open The Project

1. Start Visual Studio.
2. Choose `Open a project or solution`.
3. Select [`GameOverlay.sln`](GameOverlay.sln) from the repository root.
4. Wait for Visual Studio to finish loading the solution.
5. If Visual Studio asks whether to restore NuGet packages, allow it.

Open the solution file, not an individual `.csproj` file. Building only the main project can skip the launcher and plugin copy steps.

## Restore Packages

Visual Studio usually restores packages automatically. If it does not:

1. In `Solution Explorer`, right-click the solution `GameOverlay`.
2. Select `Restore NuGet Packages`.
3. Wait until the restore operation finishes without errors.

Keep [`NuGet.config`](NuGet.config) in the repository root. The project uses it during package restore.

## Build In Visual Studio

1. In the Visual Studio toolbar, select `Release`.
2. Keep the platform as `Any CPU`.
3. Open the top menu `Build`.
4. Select `Rebuild Solution`.
5. Wait for `Build succeeded` in the Output window.

For normal use, build `Release`. Use `Debug` only when developing or debugging the code.

## Expected Build Output

After a successful `Release` build, the runnable application is created here:

```text
GameHelper\bin\Release\net10.0-windows\win-x64\
```

That folder should contain files such as:

```text
Ex2Ex.exe
Ex2Ex.Launcher.exe
Ex2Ex.dll
GameOffsets.dll
cimgui.dll
Plugins\
```

The `Plugins` folder should contain the built plugin folders:

```text
Plugins\AutoHotKeyTrigger\
Plugins\HealthBars\
Plugins\PreloadAlert\
Plugins\Radar\
```

## Run The Program

Recommended launch method:

1. In File Explorer, open:

```text
GameHelper\bin\Release\net10.0-windows\win-x64\
```

2. Double-click `Ex2Ex.Launcher.exe`.
3. If Windows asks for administrator permission, accept it.

You can also start `Ex2Ex.exe` directly from the same folder, but `Ex2Ex.Launcher.exe` is the intended entry point because it prepares and starts GameHelper.

Do not run `Ex2Ex.Launcher.exe` from `Launcher\bin\...` unless you know what you are doing. The launcher expects to be next to `Ex2Ex.exe`; the correctly copied launcher is in the `GameHelper\bin\<Configuration>\net10.0-windows\win-x64\` folder.

If the target game is running as administrator, start GameHelper as administrator too. The application manifest requests administrator privileges for the main executable.

## Solution Projects

The Visual Studio solution builds these projects:

- `GameHelper` - main overlay executable.
- `GameOffsets` - game offset/native structure definitions.
- `Launcher` - launcher/update wrapper copied into the main output folder.
- `AutoHotKeyTrigger` - plugin.
- `HealthBars` - plugin.
- `PreloadAlert` - plugin.
- `Radar` - plugin and plugin assets.

Additional folders such as `Plugins/SamplePluginTemplate` and `Plugins/WorldDrawing` are present in the repository but are not included in the solution build by default.

## Why Rebuild The Whole Solution

A full solution build is required because several projects have Visual Studio/MSBuild copy steps:

- `Launcher` copies `Ex2Ex.Launcher.exe` and its required DLLs into the main GameHelper output folder.
- Plugin projects copy their DLLs and assets into `GameHelper\bin\<Configuration>\net10.0-windows\win-x64\Plugins\<PluginName>\`.
- `GameHelper` copies repository documentation into the output folder when present.

If you build only `GameHelper`, the application may start without the launcher, plugin DLLs, or plugin assets.

## Refreshing Game Data

After a PoE2 patch, follow the [game data export guide](GameHelper/Data/README.md) to refresh area names, monster categories, stats and animations from the installed game and review Atlas changes.

## Releases

Pushing code to main publishes a Windows x64 release through [GitHub Actions](https://github.com/JoongDa/Ex2Ex/actions/workflows/release.yml). Markdown-only and docs-only pushes are skipped. The workflow uses the greater of the project version and the highest vX.Y.Z tag, then increments the patch number. It passes that version to MSBuild without editing main.

To publish a specific higher version, select Run workflow on main and enter the version. An empty input skips a commit that was already released. Releases are serialized. A newer code push supersedes a build that has not reached publication. The workflow tests the solution, checks the Launcher payload, publishes a single ZIP and verifies its SHA-256 after downloading it again. Use Chinese commit subjects for Chinese change lists.

## Runtime Configuration

Runtime settings are generated next to the executable when the program runs:

```text
configs\core_settings.json
configs\plugins.json
Plugins\<PluginName>\config\
```

These files are local runtime data and are ignored by Git.

## Troubleshooting

`The current .NET SDK does not support targeting .NET 10.0`

Install the [.NET 10 SDK for Windows x64](https://dotnet.microsoft.com/en-us/download/dotnet/10.0), update Visual Studio, restart Visual Studio, and reopen [`GameOverlay.sln`](GameOverlay.sln).

`NuGet packages did not restore`

Use `Solution Explorer > right-click GameOverlay > Restore NuGet Packages`. Also check `Tools > NuGet Package Manager > Package Manager Settings > Package Sources` and make sure `nuget.org` is enabled.

`Build succeeded, but plugins are missing`

Use `Build > Rebuild Solution`, not `Build Project`. Then check the `Plugins` folder under the `GameHelper` output directory.

`Launcher says Ex2Ex.exe was not found`

You probably started the launcher from the wrong folder. Open `GameHelper\bin\<Configuration>\net10.0-windows\win-x64\` and run the `Ex2Ex.Launcher.exe` located there.

`Overlay does not attach to the game`

Run GameHelper with the same privilege level as the game. If the game is elevated, run GameHelper as administrator.

## Useful Official Links

- [Visual Studio downloads](https://visualstudio.microsoft.com/downloads/)
- [Install Visual Studio and choose workloads](https://learn.microsoft.com/en-us/visualstudio/install/install-visual-studio?view=visualstudio)
- [.NET desktop development workload](https://learn.microsoft.com/en-us/visualstudio/install/workload-component-id-vs-community?view=visualstudio)
- [.NET 10 SDK downloads](https://dotnet.microsoft.com/en-us/download/dotnet/10.0)

For local affix extraction see [GameData setup](tools/affixes/README.md). Run `npm.cmd ci --prefix tools/affixes --ignore-scripts` before building to include the offline decoder.
