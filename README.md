# Nax-Translate

Nax-Translate is a fast, lightweight Windows desktop translator that works with your **DeepL Pro** or **Gemini** subscription. It was called Nax-DeepL before version 1.2.0. It starts quickly, stays small in the tray and keeps working when your network changes.

![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11-blue)
![.NET](https://img.shields.io/badge/.NET-11-purple)
[![License: Nax Source-Available](https://img.shields.io/badge/license-Nax%20Source--Available-blue.svg)](LICENSE)

## Features

- **Instant translation:** type or paste, and the translation appears after a short pause.
- **Global hotkey:** press `Ctrl+C+C` anywhere to translate the copied text.
- **Survives network switches:** when Windows switches networks (Wi-Fi, LAN or VPN), the app drops its old connections and retries on the new network instead of going blank.
- **Login once:** you sign in with your DeepL Pro account in the browser. The session is renewed automatically and stored encrypted for your Windows user.
- **Automatic target language:** when the text is already in the target language, German switches to English (US) and every other language switches to German.
- **Classic, Next-gen or Gemini:** the engine switch picks the DeepL model, or translates through your signed-in Google account. The status line shows which engine translated and how long it took.
- **Language swap:** one click flips source and target.
- **System tray:** the app starts in the tray with its window hidden, minimizing and closing the window hide it to the tray, and one click on the tray icon opens it again. Starting the app a second time opens the window of the running one. Both "Im Infobereich starten" (start in the tray) and "In den Infobereich minimieren" (minimize to the tray) can be switched off in the ⚙ Einstellungen menu.
- **Start with Windows:** an optional entry starts the app when you sign in to Windows.
- **German and English interface** with a dark theme.

## Requirements

- Windows 10 or 11 (64-bit)
- [.NET 11 Desktop Runtime](https://dotnet.microsoft.com/en-us/download/dotnet/11.0) (x64)
- An active **DeepL Pro** subscription for the Classic and Next-gen engines
- For the Gemini engine: the `agy` CLI installed and signed in with your Google account by running `agy` once. The older Gemini CLI no longer accepts personal Google sign-ins. API keys are not used.

## The Gemini engine

Pick **Gemini** in the engine switch to translate with Gemini through the installed `agy` CLI and its Google sign-in. The app keeps one `agy acp` backend ready while Gemini is selected and connected and talks to it with the Agent Client Protocol over stdin and stdout; it never opens a network port. API keys and gateway settings in the environment are not passed on, so translations always use your Google sign-in and its plan allowance.

The backend runs the app's own agent, defined in a private working folder. It has no tools and replaces the agy CLI's general coding prompt with translation rules that preserve facts, negations, uncertainty, attribution, names, quantities, and unspecified personal gender, and it inherits none of your rules, skills, plugins, hooks, subagents or MCP servers. Telemetry is switched off. Before any text is sent, the app checks that the session runs this agent, and it refuses the session otherwise. The agy CLI is also set to ask before every tool action, and the app never allows one. If the agent ever announced a tool call or asked the app for anything, the backend would be stopped at once and the answer thrown away. Every text gets a new session, so no translation sees an earlier one, and one session is prepared ahead of time so a translation does not wait for it to start.

The agy CLI saves every session as a conversation. The app isolates these in its own private temporary folder, separate from your personal conversations, deletes each session as soon as its translation is done, and removes the whole folder when Gemini is deselected or disconnected, when the app exits and at the next start after a crash.

While Gemini is picked, a switch next to the target language sets the tone. **Natural** (the default) translates the way people in Germany would naturally say it and picks du or Sie to suit the text. **Formal** always uses Sie, and **Informal** always uses du. The choice is saved, and changing it translates the current text again. When you look up a single word or short phrase (up to three words) with Gemini, a compact **Bedeutung / Meaning** card appears below the translation with a brief explanation in the original source language, while Copy still copies only the translation.

**⚙ Einstellungen → Gemini trennen** stops Gemini and blocks further sends; **Mit Gemini verbinden** checks the sign-in and reconnects. The model is **Gemini Helium with low thinking** (`gemini-helium-low`), and if a configured model is later retired the app automatically falls back to an available low-thinking Gemini model. To select another model, set `"gemini_model"` in the app's settings file to one of the names `agy models` lists.

## Installation

1. Download `Nax-Translate-<version>-setup.exe` from the [latest release](https://github.com/Naxterra/Nax-Translate/releases/latest).
2. Run it. It installs for your Windows user only, into `%LOCALAPPDATA%\Programs\Nax-Translate`, so no administrator rights are needed. It adds a Start menu entry and, if you choose, a desktop shortcut.
3. Click **⚙ Einstellungen → Bei DeepL anmelden** to sign in. This opens the DeepL login in your browser.

After the first login the session is saved, and later starts connect automatically.

To uninstall, use **Settings → Apps → Installed apps**. The uninstaller removes the "Start with Windows" entry and asks whether to delete your settings and the saved login as well.

An installed Nax-DeepL is updated in place: the setup moves the program to the new folder and replaces the old shortcuts. Settings from the earlier names "Nax-DeepL" and "Better DeepL Translator" are taken over automatically on the first start, including the login and the "Start with Windows" entry.

## Usage

| Action | How |
|---|---|
| Translate | Type in the left box to translate after a short pause, or paste text to start immediately. |
| Translate clipboard | Press `Ctrl+C+C` to bring the window forward and translate the copied text immediately. |
| Switch languages | Use the dropdowns or click ⇌ to swap. |
| Copy result | Click **📋 Kopieren / Copy**. |
| Switch engine | Use the Classic, Next-gen and Gemini switch. |
| Log out of DeepL or switch account | ⚙ Einstellungen → Von DeepL abmelden |
| Connect or disconnect Gemini | ⚙ Einstellungen → Mit Gemini verbinden / Gemini trennen |

## Building from source

```
git clone https://github.com/Naxterra/Nax-Translate.git
cd Nax-Translate
dotnet publish Nax-Translate.csproj -c Release -r win-x64 --no-self-contained -o dist
```

Run the tests with `dotnet test`. Building requires the .NET 11 SDK.

For opt-in live translation checks, run `dotnet run --project tools/TranslationCheck -c Release -- --suite=all` from the repository root. This uses the existing agy Google sign-in and counts against its usage limits. The synthetic corpus covers all six German, English and Turkish directions, automatic switching, idioms, ambiguity, quantities and embedded instructions. Replies and timings are written to `artifacts/translation-check-<model>-all.json`. Review each translation against its `Review` notes: the tool reports request and source-label errors, but does not automatically grade meaning or the actual output language. Use `--suite=focused` for the harder cross-language cases, `--suite=edge` for switching and context cases, `--suite=linguistic` for idioms, ambiguity and modal negation, or `--suite=holdout` for logical scope, unspecified gender, context-dependent words and sender attribution. Use `--model=<name>` and `--output=artifacts/<name>.json` for model comparisons.

The app icon is drawn by a small tool. To change it, edit `tools\IconMaker\Program.cs` and run `dotnet run --project tools/IconMaker -- icon.ico logo.png` from the repository root, which writes the icon in all sizes from 16 to 256 pixels and the logo for the window's header.

To build the installer, run `installer\build.ps1` in PowerShell. It needs Inno Setup 7 (`winget install JRSoftware.InnoSetup.7`) and writes the setup file to `artifacts\installer`.

## Disclaimer

This app uses DeepL's internal web API on behalf of your own authenticated DeepL Pro account. It is not affiliated with or endorsed by DeepL SE. Use it in accordance with DeepL's Terms of Service.

## Author

**Naxterra**, [github.com/Naxterra](https://github.com/Naxterra)

## License

This software is under the Nax Source-Available License 1.1. You may install and use the official release builds, privately and at work, and you may read the source code. Modifying the software, redistributing it and selling it need the written permission of the owner. See [LICENSE](LICENSE).
