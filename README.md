# Computah

A desktop assistant for Windows that sees your screen, shows you things on it, and can do them for you.

Press **Alt+A** in any app and ask. Computah looks at what you're looking at (the screen, the window's controls, the
text you selected), and the answer appears in a small bubble next to your pointer. It doesn't just describe: it points
at the button, draws a box around the wrong number, opens the file at the right line, and, if you let it, uses the
mouse and keyboard itself.

> The screen is a shared imagination: you should be able to get anything done by talking, and when showing beats
> describing, the agent shows.

## See it work

▶ **[Watch the full 17-minute demo](https://youtu.be/sOeO_ZwVpJg)**, unedited, on YouTube.

Every clip below comes from one unedited recording: Computah was given a single prompt, "give a live demo of
yourself", and did all of it on its own (sped up where it was waiting).

| | |
|:---:|:---:|
| **It sees and does.** Finds the wrong total, fixes it, fills in the form. | **It builds live.** A New Year's Eve countdown, made on a canvas. |
| ![Computah fixes the total and fills in the form](docs/media/fix-and-fill.gif) | ![A countdown built live on a canvas](docs/media/countdown.gif) |
| **It listens.** JFK's moon speech plays; the transcript, with timestamps, is made on the PC. | **It imagines in 3D.** A rocket sculpted from a script. |
| ![JFK's speech transcribed with timestamps](docs/media/listen.gif) | ![A 3D rocket sculpted from a script](docs/media/rocket.gif) |

**Then it was asked for "magic".** It made *Orb Runner*, a game that plays itself, from nothing, and changed it live as
it was asked: a red ball, falling moons, an eye-shaped nebula behind it all (10× speed).

![Orb Runner, a game Computah built and changed live](docs/media/orb-runner.gif)

![Press Alt+A in any app](docs/media/finale.gif)

## Install

Download `Computah-Setup-<version>.exe` from [Releases](../../releases) and run it. It installs for your Windows account
only, without administrator rights. The first start asks which AI to use and offers a two-minute tour on a practice
page.

The builds aren't signed yet, so Windows SmartScreen warns you: click **More info → Run anyway**.

**Which AI:** Computah's own agent runs on an API key you bring (Anthropic, DeepSeek, or any OpenAI-compatible
service such as OpenRouter, Groq, or a local Ollama). It can also drive **Claude Code**, **Codex**, or **Qwen Code**
if they're installed and signed in. Your keys are stored encrypted for your Windows account and only sent to that
service.

## What it does

| | |
|---|---|
| **Sees** | A screenshot of the screen under your pointer, a sharp crop around the pointer, the window's controls as a numbered list, and the selected text. After the first look, only what changed is sent. |
| **Shows** | Hints drawn on your real screen: a pointer, a box, an underline, a sketch. File, folder, and change cards, every edit with an Undo. |
| **Does** | Clicks, types, drags, scrolls, and presses keys, with a dial you control: off, ask first, or on. Send, Pay, Delete, and the like always ask. **Esc** stops it at any time. Every action and command is logged. |
| **Listens** | Hold Alt+A to talk (speech recognition runs locally). Hands-free call mode with spoken replies. Transcribes audio files, links, or whatever your PC is playing; a floating button shows while it listens. |
| **Works on its own** | Long tasks: it estimates the time and keeps going until the goal is reached. Shifts of several hours, with a stand-in for your decisions. Long conversations are summarized and continued in a fresh branch, so they stay fast and cheap. |
| **Builds** | Canvases: describe an app or a page, watch it being built, click on it to change it. Mock-ups and 3D sketches. |
| **Browses** | Its own browser, where the agent works in tabs you can watch while yours stays yours. |
| **From your phone** | A Telegram bot that talks to your sessions, voice notes included. |

Everything stays on your PC in `%LOCALAPPDATA%\Computah`: conversations, settings, screenshots (deleted after 7
days by default), and the command log. Only what a message needs is sent to the AI you chose.

| Keys | |
|---|---|
| `Alt+A` | new conversation about what's on screen |
| `Ctrl+Alt+A` | continue the last conversation |
| hold `Alt+A` | talk instead of typing |
| `Esc` | stop whatever the agent is doing |

## Build from source

Windows 10 or 11 and the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```powershell
.\build.ps1                                 # build and start it
dotnet test tests\Computah.Tests -c Release # about 2,500 tests, off-screen, no API key needed
.\beta.ps1                                  # the zip and the installer, in dist\
```

C# and WPF on .NET 10. [`develop.md`](develop.md) is the engineering log: how it fits together, the decisions behind
it, what's verified, and what's open. [`CONTRIBUTING.md`](CONTRIBUTING.md) explains how to help.

## Author

Created by **Zakariae Cherradi** ([@zcherradi2](https://github.com/zcherradi2)). Contributions are welcome:
see [`CONTRIBUTING.md`](CONTRIBUTING.md).

## License

[Apache License 2.0](LICENSE), copyright 2026 Zakariae Cherradi and the Computah contributors. Third-party components keep their own licenses, listed in [`NOTICE`](NOTICE).
**Sculta** (`tools/sculta`, the 3D engine) is a separate GPL-3.0 program that Computah starts; it isn't part of
Computah's code.
