# Sculta (the 3D engine of 3D imaginations)

`sculta.exe` is Sculta 0.4.6, a headless 3D modeler for AI agents (formerly "Forma"), by wrong-nebula. It is free
software under the GNU General Public License, version 3 or later: see `LICENSE` in this folder.

- Source: https://github.com/wrong-nebula/sculta, tag `v0.4.6` (commit 48d3a98).
- Built unchanged from that source with `build-sculta.ps1` in this folder
  (`cargo build --locked --profile static-release -p forma-cli`, C runtime linked statically; the program inside is
  still named `forma`).
- SHA-256 of this build: `735aaa204d502458969d5ffea8f6be4af012643cf470f2308859aaddbadd5691` (built with the build machine's paths remapped out: see build-sculta.ps1).

Computah ships it as a separate program and only runs it (`Sculta.cs`: `eval --scene --no-strict --no-fs --render …`);
it is not linked into Computah. You may get its source from the link above, rebuild it, or replace this file with your
own build.
