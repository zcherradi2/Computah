# Builds tools\sculta\sculta.exe from Sculta's source (the 3D engine of 3D imaginations, see SOURCE.md).
# Needs git and Rust (cargo, 1.82 or newer, the MSVC toolchain). Run from anywhere:
#   powershell -File tools\sculta\build-sculta.ps1 [-Tag v0.4.6]
param([string]$Tag = 'v0.4.6')
$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$work = Join-Path $env:TEMP "sculta-build-$Tag"
if (-not (Test-Path $work)) { git clone --depth 1 --branch $Tag https://github.com/wrong-nebula/sculta.git $work }
Push-Location $work
try {
    # the C runtime linked in: it runs without the Visual C++ redistributable. No build machine paths in the exe
    # (they hold the builder's user name, and beta.ps1 refuses to package them): the source, the cargo registry and
    # the toolchain are renamed in panic messages and debug info, and the linker keeps only the PDB's file name.
    $cargoHome = if ($env:CARGO_HOME) { $env:CARGO_HOME } else { Join-Path $env:USERPROFILE '.cargo' }
    $rustupHome = if ($env:RUSTUP_HOME) { $env:RUSTUP_HOME } else { Join-Path $env:USERPROFILE '.rustup' }
    $env:RUSTFLAGS = "-C target-feature=+crt-static --remap-path-prefix=$work=/sculta --remap-path-prefix=$cargoHome=/cargo " +
                     "--remap-path-prefix=$rustupHome=/rustup --remap-path-prefix=$env:USERPROFILE=/home -C link-arg=/PDBALTPATH:%_PDB%"
    cargo build --locked --profile static-release -p forma-cli
    Copy-Item target\static-release\forma.exe (Join-Path $here 'sculta.exe') -Force
    Copy-Item LICENSE (Join-Path $here 'LICENSE') -Force
}
finally { Pop-Location }
& (Join-Path $here 'sculta.exe') --version
(Get-FileHash (Join-Path $here 'sculta.exe') -Algorithm SHA256).Hash
