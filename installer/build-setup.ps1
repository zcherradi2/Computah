# Builds dist\Computah-Setup-<version>.exe from the beta zip (beta.ps1 calls it; run it alone after beta.ps1 too).
# Compiled with the C# compiler of .NET Framework 4, which every Windows 10 and 11 has: nothing to install.
param([Parameter(Mandatory)][string]$Version, [Parameter(Mandatory)][string]$Zip)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { throw "csc.exe of .NET Framework 4 not found: $csc" }
$work = Join-Path $root 'obj\setup'
New-Item -ItemType Directory -Force $work | Out-Null
$ver = Join-Path $work 'Version.cs'
$num = ($Version -replace '[^0-9.]', '') + '.0'
@"
[assembly: System.Reflection.AssemblyVersion("$num")]
[assembly: System.Reflection.AssemblyFileVersion("$num")]
[assembly: System.Reflection.AssemblyInformationalVersion("$Version")]
static class Version { public const string Text = "$Version"; }
"@ | Set-Content -Encoding UTF8 $ver

$common = @('/nologo', '/target:winexe', '/optimize+', '/platform:anycpu',
            "/win32icon:$root\computah.ico", "/win32manifest:$PSScriptRoot\setup.manifest",
            '/r:System.dll', '/r:System.Core.dll', '/r:System.Drawing.dll', '/r:System.Windows.Forms.dll',
            '/r:System.IO.Compression.dll', '/r:System.IO.Compression.FileSystem.dll')
$sources = @("$PSScriptRoot\Setup.cs", $ver)
$uninstaller = Join-Path $work 'uninstall.exe'
& $csc @common "/out:$uninstaller" @sources
if ($LASTEXITCODE -ne 0) { throw "Building the uninstaller failed" }
$setup = Join-Path $root "dist\Computah-Setup-$Version.exe"
& $csc @common "/resource:$Zip,payload.zip" "/resource:$uninstaller,uninstall.exe" "/out:$setup" @sources
if ($LASTEXITCODE -ne 0) { throw "Building the installer failed" }
$mb = [math]::Round((Get-Item $setup).Length / 1MB)
Write-Host "Installer ready: $setup ($mb MB)"
