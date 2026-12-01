# Example Windows 11 Widget Provider (C# / Windows App SDK)

This is an example **Windows 11 Widget Provider** built with C#, `.NET 8`, and the **Windows App SDK** (`Microsoft.Windows.Widgets.Providers`), following the [official Microsoft Learn Windows Widgets documentation](https://learn.microsoft.com/en-us/windows/apps/develop/widgets/).

## What's Included

- **[ExampleWidgetProvider.csproj](ExampleWidgetProvider.csproj)** — Single-project MSIX console app targeting `net8.0-windows10.0.19041.0` with `Microsoft.WindowsAppSDK`.
- **[Package.appxmanifest](Package.appxmanifest)** — Registers the out-of-process COM server (`windows.comServer`) and the `com.microsoft.windows.widgets` app extension with two widget definitions:
  - `Counting_Widget` (`small`, `medium`): Interactive counter with **Increment** and **Reset** Adaptive Card actions.
  - `Weather_Widget` (`medium`): Sample status/weather card with a **Refresh** Adaptive Card action.
- **[Program.cs](Program.cs)** & **[FactoryHelper.cs](FactoryHelper.cs)** — Registers `WidgetProviderFactory<WidgetProvider>` via `CoRegisterClassObject` so the Windows 11 Widgets Board can activate the provider on demand.
- **[WidgetProvider.cs](WidgetProvider.cs)** — Implements `IWidgetProvider` (`CreateWidget`, `DeleteWidget`, `OnActionInvoked`, `OnWidgetContextChanged`, `Activate`, `Deactivate`) and recovers pinned widget instances via `WidgetManager.GetDefault().GetWidgetInfos()`.
- **[Templates/](Templates/)** — Adaptive Card v1.5 JSON templates (`CountingWidgetTemplate.json` and `WeatherWidgetTemplate.json`).
- **[Assets/](Assets/)** & **[Public/](Public/)** — MSIX package logos and widget picker icons/screenshots referenced by `Package.appxmanifest`.

## Prerequisites

1. **Windows 11** with **Developer Mode** enabled (*Settings → System → For developers → Developer Mode*).
2. **.NET 8 SDK** and **Windows App SDK / WinUI** workload (e.g., Visual Studio 2022+ with *Windows application development* workload).

## Build & Run

### Option 1: Visual Studio
1. Open `ExampleWidgetProvider.csproj` in Visual Studio 2022 (or newer).
2. Select `x64` (or `ARM64`) as the solution platform.
3. Right-click the project → **Deploy** (this builds and registers the MSIX package locally).
4. Press `Win + W` to open the **Windows 11 Widgets Board**, click **+** (Add widgets), and pin **Counting Widget** or **Sample Status Widget**.

### Option 2: Command Line (`dotnet` / `msbuild`)
```powershell
dotnet restore -p:Platform=x64
msbuild ExampleWidgetProvider.csproj /t:Rebuild /p:Configuration=Debug /p:Platform=x64 /p:AppxPackageSigningEnabled=false
```
> **Note:** Widget providers must be installed as a packaged MSIX app (for example, via Visual Studio **Deploy** or `Add-AppxPackage` on a signed/unpackaged layout) for the Windows 11 Widgets Board to discover `com.microsoft.windows.widgets`.
