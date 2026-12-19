# Builds Computah into .\app and (re)starts it.
$ErrorActionPreference = 'Stop'

# A .NET 10 SDK: the one on PATH if it has it, else a per-user install (%LOCALAPPDATA%\Microsoft\dotnet).
$dotnet = 'dotnet'
$hasSdk10 = $false
try { $hasSdk10 = [bool](& dotnet --list-sdks 2>$null | Select-String '^10\.') } catch { }
if (-not $hasSdk10) {
    $user = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe'
    if ((Test-Path $user) -and (& $user --list-sdks 2>$null | Select-String '^10\.')) {
        $dotnet = $user
        $env:DOTNET_ROOT = Split-Path $user
        $env:DOTNET_MULTILEVEL_LOOKUP = '0'
    } else {
        throw "Computah needs the .NET 10 SDK: https://dotnet.microsoft.com/download/dotnet/10.0"
    }
}

# stop the running copy and wait until it has let go of its files
Get-Process Computah -ErrorAction SilentlyContinue | ForEach-Object { $_.Kill(); [void]$_.WaitForExit(10000) }
& $dotnet publish "$PSScriptRoot\Computah.csproj" -c Release -o "$PSScriptRoot\app" --nologo -v q
if ($LASTEXITCODE -ne 0) { throw "Build failed" }
# native libraries for other platforms (the packages ship them all; the app is win-x64 only)
Get-ChildItem "$PSScriptRoot\app\runtimes" -Directory -ErrorAction SilentlyContinue |
    Where-Object Name -ne 'win-x64' | Remove-Item -Recurse -Force
Start-Process "$PSScriptRoot\app\Computah.exe"
Write-Host "Computah is running in the tray. Alt+A: new session, Ctrl+Alt+A: continue."
