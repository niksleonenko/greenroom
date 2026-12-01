# Run this in your regular Windows Terminal / PowerShell to capture raw screenshots of Greenroom:
# - Uses fictitious demo account (Adele Vance) + Rick Astley sample preview without altering widget_config.json or window size
# - Captures Overview, all ComboBox submenus, Privacy & Security, About, and one Light mode Overview
$ErrorActionPreference = "Stop"
$dataDir = "$env:LOCALAPPDATA\Packages\Greenroom_bn99ffq6akvca\LocalCache\Local\Greenroom"
$appStatePath = Join-Path $dataDir "app_state.json"
$backupAppState = Join-Path $env:TEMP "greenroom_app_state_backup.json"
$outDir = $PSScriptRoot

$hadAppState = Test-Path $appStatePath
if ($hadAppState) {
    Copy-Item $appStatePath $backupAppState -Force
}

Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type @"
using System;
using System.Runtime.InteropServices;
public class WinCap {
    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);
}
"@
[WinCap]::SetProcessDPIAware() | Out-Null

function Launch-GreenroomWithState($stateJson) {
    taskkill /F /IM Greenroom.exe 2>$null | Out-Null
    Start-Sleep -Milliseconds 400
    New-Item -ItemType Directory -Path $dataDir -Force | Out-Null
    [System.IO.File]::WriteAllText($appStatePath, $stateJson)
    Start-Process "explorer.exe" "shell:AppsFolder\Greenroom_bn99ffq6akvca!App"

    for ($i = 0; $i -lt 40; $i++) {
        Start-Sleep -Milliseconds 250
        $p = Get-Process Greenroom -ErrorAction SilentlyContinue | Where-Object { $_.MainWindowHandle -ne 0 } | Select-Object -First 1
        if ($p) {
            Start-Sleep -Milliseconds 1200
            return $p.MainWindowHandle
        }
    }
    throw "Could not find Greenroom window."
}

function Save-WindowShot($hwnd, $fileName) {
    [WinCap]::SetForegroundWindow($hwnd) | Out-Null
    Start-Sleep -Milliseconds 250
    $rect = New-Object WinCap+RECT
    $hr = [WinCap]::DwmGetWindowAttribute($hwnd, 9, [ref]$rect, [System.Runtime.InteropServices.Marshal]::SizeOf($rect))
    if ($hr -ne 0 -or ($rect.Right - $rect.Left) -le 0) {
        [WinCap]::GetWindowRect($hwnd, [ref]$rect) | Out-Null
    }
    $w = $rect.Right - $rect.Left
    $h = $rect.Bottom - $rect.Top
    $bmp = New-Object System.Drawing.Bitmap $w, $h
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.CopyFromScreen($rect.Left, $rect.Top, 0, 0, (New-Object System.Drawing.Size($w, $h)))
    $bmp.Save((Join-Path $outDir $fileName), [System.Drawing.Imaging.ImageFormat]::Png)
    $g.Dispose(); $bmp.Dispose()
    Write-Host "Captured $fileName (${w}x${h})"
}

function Find-ByAutomationId($root, $id) {
    $cond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $id)
    return $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
}

function Find-ByName($root, $name) {
    $cond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::NameProperty, $name)
    return $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
}

function Capture-Expandable($hwnd, $root, $element, $fileName) {
    if (-not $element) { Write-Warning "Element not found for $fileName"; return }
    try {
        $pat = $element.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern)
        $wasExpanded = $pat.Current.ExpandCollapseState -eq [System.Windows.Automation.ExpandCollapseState]::Expanded
        if (-not $wasExpanded) {
            $pat.Expand()
            Start-Sleep -Milliseconds 450
        }
        Save-WindowShot $hwnd $fileName
        if (-not $wasExpanded) {
            $pat.Collapse()
            Start-Sleep -Milliseconds 250
        }
    }
    catch {
        Write-Warning "Failed to expand/capture ${fileName}: $_"
    }
}

try {
    $basePreviewIdx = 2

    # 1. Default system theme + fictitious account + Rick Astley preview (Large widget)
    $hwnd = Launch-GreenroomWithState "{`"lastPreviewIndex`":$basePreviewIdx,`"demoMode`":true}"
    $root = [System.Windows.Automation.AutomationElement]::FromHandle($hwnd)

    Save-WindowShot $hwnd "01_Overview.png"

    $combos = @(
        @{ Id="AccentColorCombo";       File="02_Submenu_AccentColor.png" },
        @{ Id="SmallArtPositionCombo";  File="03_Submenu_SmallArtPosition.png" },
        @{ Id="LargeArtPositionCombo";  File="04_Submenu_LargeArtPosition.png" },
        @{ Id="ArtStyleCombo";          File="05_Submenu_ArtStyle.png" },
        @{ Id="QueueCountCombo";        File="06_Submenu_UpNextCount.png" }
    )
    foreach ($c in $combos) {
        Capture-Expandable $hwnd $root (Find-ByAutomationId $root $c.Id) $c.File
    }

    Capture-Expandable $hwnd $root (Find-ByName $root "Privacy & Security") "07_Section_PrivacyAndSecurity.png"
    Capture-Expandable $hwnd $root (Find-ByName $root "About") "08_Section_About.png"

    # 2. One Light mode screenshot with no other adjustments
    $hwndLight = Launch-GreenroomWithState "{`"lastPreviewIndex`":$basePreviewIdx,`"demoMode`":true,`"demoTheme`":`"light`"}"
    Save-WindowShot $hwndLight "09_Light_Overview.png"
}
finally {
    taskkill /F /IM Greenroom.exe 2>$null | Out-Null
    Start-Sleep -Milliseconds 300
    if ($hadAppState -and (Test-Path $backupAppState)) {
        Copy-Item $backupAppState $appStatePath -Force
        Remove-Item $backupAppState -Force -ErrorAction SilentlyContinue
    } elseif (-not $hadAppState -and (Test-Path $appStatePath)) {
        Remove-Item $appStatePath -Force -ErrorAction SilentlyContinue
    }
}
