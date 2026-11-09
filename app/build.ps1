# Builds IPhoneControl.exe with the C# compiler that ships with Windows (no SDK needed).
#   .\build.ps1                      normal build
#   .\build.ps1 -Define MAC_MODE     also builds Mac mode (for Henge, macOS running on the phone)
#   .\build.ps1 -Define DRIVE        also builds the scripted test driver (drive.in)
param([string]$Out = 'IPhoneControl.exe', [string[]]$Define = @())
$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    $csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
    if (-not (Test-Path $csc)) { throw "The .NET Framework 4 compiler was not found at $csc" }
    $wm = "$env:WINDIR\System32\WinMetadata"
    $G = "$env:WINDIR\Microsoft.NET\assembly\GAC_MSIL"
    $refs = @("$wm\Windows.Devices.winmd", "$wm\Windows.Foundation.winmd", "$wm\Windows.Storage.winmd", "$wm\Windows.Media.winmd") +
        (Get-ChildItem "$G\System.Runtime\*\System.Runtime.dll", "$G\System.Runtime.WindowsRuntime\*\System.Runtime.WindowsRuntime.dll",
            "$G\System.Threading.Tasks\*\System.Threading.Tasks.dll", "$G\System.Runtime.InteropServices.WindowsRuntime\*\System.Runtime.InteropServices.WindowsRuntime.dll",
            "$G\System.Collections\*\System.Collections.dll", "$G\System.Collections.Concurrent\*\System.Collections.Concurrent.dll" -ErrorAction SilentlyContinue |
            ForEach-Object FullName) +
        @('System.Windows.Forms.dll', 'System.Drawing.dll', 'System.Core.dll')
    $sources = 'IPhoneControl.cs', 'Ancs.cs', 'PhoneLink.cs', 'Shell.cs', 'FileBridge.cs', 'Calibrate.cs', 'LockedPanel.cs', 'Drive.cs', 'DirectTouch.cs', 'Apps.cs', 'Transfer.cs'
    $a = @('/nologo', "/out:$Out", '/platform:x64', '/target:winexe', '/win32icon:app.ico') + ($refs | ForEach-Object { "/r:$_" })
    if ($Define.Count) { $a += "/define:$($Define -join ';')" }
    & $csc @($a + $sources)
    if ($LASTEXITCODE -ne 0) { throw "Build failed (csc exit $LASTEXITCODE)" }
    Write-Host "Built $Out"
} finally { Pop-Location }
