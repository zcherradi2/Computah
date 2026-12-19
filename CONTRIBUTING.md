# Contributing to Computah

Thanks for wanting to help. Bug reports, fixes, and new ideas are all welcome.

## Build and run

You need Windows 10 or 11 and the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```powershell
.\build.ps1                                 # stops Computah, publishes to .\app, starts it again
dotnet build Computah.csproj -c Release     # compile check only
dotnet test tests\Computah.Tests -c Release # the test suite (about a minute)
.\beta.ps1                                  # a release: dist\Computah-beta-<v>.zip and dist\Computah-Setup-<v>.exe
```

To try a change, you'll also need an agent: an Anthropic or DeepSeek API key for the built-in agent, or Claude Code /
Codex / Qwen Code installed and signed in.

## Tests

- `tests/Computah.Tests` runs off-screen and needs no API key. A few tests move the real mouse or open browser
  windows: if one fails while you're using the PC, run it again on its own before you assume it's broken.
- `tests/Computah.Tests/_live` calls real models and drives real apps. They pass straight away unless an environment
  variable turns them on (`COMPUTAH_LIVE=1` and similar, named at the top of each test), because they cost money and
  take over the screen.
- A change in behaviour comes with a test that shows it.

## Finding your way

`develop.md` is the engineering log: how the pieces fit together, why things are the way they are, what was verified,
and what's still open. Read the section on the part you're changing before you change it.

- `src/App.cs`: tray, hotkeys, sessions, first run
- `src/BubbleWindow*.cs`: one conversation (input, streaming, cards, hints on screen, actions)
- `src/Capture.cs`, `src/ScreenMemory.cs`: what the agent sees
- `src/Actions.cs`: what it does with the mouse and keyboard (`ActionRunner`), and what needs an OK (`ActionSafety`)
- `src/BuiltinSession.cs`, `src/AgentSession.cs`, `src/CodexSession.cs`: the agents
- `src/Prompts.cs`: what the agent is told
- `installer/Setup.cs`: the installer (C# 5, built with Windows' own compiler)

## Pull requests

- One topic per pull request, with a short description of what changes for the person using Computah.
- Keep the safety rules: nothing that lets the agent act without the person's consent, and nothing that sends their
  data anywhere new without saying so.
- No personal data in commits: no logs, settings, screenshots, or paths with your user name.

By contributing you agree that your contribution is licensed under the Apache License 2.0, as the rest of the project.
