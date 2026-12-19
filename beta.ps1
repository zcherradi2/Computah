# Builds a beta of Computah to send to other people: dist\Computah-beta-<version>.zip
# Self-contained (no .NET install needed), Windows x64. It doesn't stop or touch the copy running from .\app.
# Nothing personal goes in: settings, sessions, keys and logs live in each user's %LOCALAPPDATA%\Computah, and
# -p:Beta=true leaves this project's folder path out of the exe.
$ErrorActionPreference = 'Stop'

$dotnet = 'dotnet'
$hasSdk10 = $false
try { $hasSdk10 = [bool](& dotnet --list-sdks 2>$null | Select-String '^10\.') } catch { }
if (-not $hasSdk10) {
    $user = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe'
    if ((Test-Path $user) -and (& $user --list-sdks 2>$null | Select-String '^10\.')) {
        $dotnet = $user
        $env:DOTNET_ROOT = Split-Path $user
        $env:DOTNET_MULTILEVEL_LOOKUP = '0'
    } else { throw "Building needs the .NET 10 SDK: https://dotnet.microsoft.com/download/dotnet/10.0" }
}

# a regex for the user name anywhere, except inside the author's credit
function Personal([string]$user, [string]$author) {
    $i = if ($author) { $author.IndexOf($user, [StringComparison]::OrdinalIgnoreCase) } else { -1 }
    if ($i -lt 0) { return [regex]::Escape($user) }
    $before = $author.Substring(0, $i); $after = $author.Substring($i + $user.Length)
    $lb = if ($before) { "(?<!$([regex]::Escape($before)))" } else { '' }
    $la = if ($after) { "(?!$([regex]::Escape($after)))" } else { '' }
    return "$lb$([regex]::Escape($user))$la"
}

# true when a file has one of the patterns: as bytes (Latin-1: UTF-8 and ASCII text), and as UTF-16 (how .NET keeps
# string literals in DLLs and EXEs) read from an even and from an odd byte, since a string can start at either
# (Select-String -Encoding Unicode reads from the first byte only and misses half of them)
function HasPersonal([string]$path, [string[]]$patterns) {
    $b = [IO.File]::ReadAllBytes($path)
    $texts = @([Text.Encoding]::GetEncoding(28591).GetString($b))
    if ($path -match '\.(dll|exe|pdb)$' -and $b.Length -gt 1) {
        $texts += [Text.Encoding]::Unicode.GetString($b)
        $texts += [Text.Encoding]::Unicode.GetString($b, 1, $b.Length - 1)
    }
    foreach ($t in $texts) { foreach ($p in $patterns) { if ([regex]::IsMatch($t, $p, 'IgnoreCase')) { return $true } } }
    return $false
}

$version = ([xml](Get-Content "$PSScriptRoot\Computah.csproj")).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
$out = Join-Path $PSScriptRoot "dist\Computah"
$zip = Join-Path $PSScriptRoot "dist\Computah-beta-$version.zip"
if (Test-Path $out) { Remove-Item $out -Recurse -Force }
New-Item -ItemType Directory -Force (Split-Path $out) | Out-Null

& $dotnet publish "$PSScriptRoot\Computah.csproj" -c Release -o $out --self-contained true -p:Beta=true -p:DebugType=none --nologo -v q
if ($LASTEXITCODE -ne 0) { throw "Build failed" }

Get-ChildItem "$out\runtimes" -Directory -ErrorAction SilentlyContinue | Where-Object Name -ne 'win-x64' | Remove-Item -Recurse -Force
Get-ChildItem $out -Include settings.json, assist.log, *.db, *.pdb -Recurse | Remove-Item -Force
Copy-Item "$PSScriptRoot\docs\BETA.txt" "$out\READ ME FIRST.txt"

# check: no personal path, name or token in the files
# twice: as plain text, and as UTF-16 (how .NET keeps string literals inside DLLs and EXEs)
# (the author's credit, App.Author, is allowed even when it contains the user name)
$author = [regex]::Match((Get-Content "$PSScriptRoot\src\App.cs" -Raw), 'const string Author = "([^"]*)"').Groups[1].Value
$personal = @([regex]::Escape($PSScriptRoot), (Personal $env:USERNAME $author))
$files = Get-ChildItem $out -Recurse -File
$leaks = @($files | Where-Object { HasPersonal $_.FullName $personal })
if ($leaks.Count -gt 0) { $leaks | ForEach-Object { Write-Warning "personal text in $($_.FullName)" }; throw "Not packaged: personal data found" }

if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path $out -DestinationPath $zip -CompressionLevel Optimal
$mb = [math]::Round((Get-Item $zip).Length / 1MB)
Write-Host "Beta ready: $zip ($mb MB)"

# the installer (installer\Setup.cs): Computah-Setup-<version>.exe carries this zip; same check on it
& "$PSScriptRoot\installer\build-setup.ps1" -Version $version -Zip $zip
$setup = Join-Path $PSScriptRoot "dist\Computah-Setup-$version.exe"
$work = Join-Path $PSScriptRoot 'obj\setup\uninstall.exe'
foreach ($f in @($setup, $work)) {
    if (HasPersonal $f $personal) {
        Remove-Item $setup -Force; throw "Not packaged: personal data found in $f"
    }
}
