# QuickVoice

**English** | [简体中文](README.zh-CN.md)

Minimal Windows push-to-talk voice input tool powered by Alibaba Cloud Bailian (DashScope) ASR. Zero NuGet dependencies, no Windows IME/TSF registration, and zero conflicts with Microsoft Pinyin, Sogou, or Rime.

## Features

- **Pure Push-to-Talk**: Hold **Right `Ctrl`** in any input box to record, release to paste automatically. Other keys never cancel or interrupt recording.
- **No Clipped Words**: Always-on 16kHz PCM16 in-memory ring buffer (`250ms` pre-roll, never writes audio to disk).
- **Dynamic Custom Model List**: Tray menu loads all models directly from `config.json -> models` (supports custom names, hover descriptions, and optional per-model `ws_url` / `api_key` overrides).
- **Adaptive Light/Dark Theme**: Floating status pill and tray menu follow Windows theme live.
- **Bilingual UI**: Switch between `Auto`, `English`, and `中文` from the tray menu (code, comments, and logs stay strictly English).
- **Resilient & Lightweight**: Global exception handlers, automatic key-up recovery, silence-based accidental-press protection (never cuts off long speech), 2 MB rotating log, and Task Scheduler auto-start with crash restart.

## Quick Start

1. Copy `config.example.json` to `config.json` (or edit the existing `config.json`) and set `api_key`.
   - You can also set the `DASHSCOPE_API_KEY` environment variable (takes priority over `config.json`).
2. Run `QuickVoice.exe`.
3. Right-click the tray icon to switch models, language, auto-start, or reconnect the microphone.
4. Edit `replace.txt` (`wrong=right`, one rule per line) for instant deterministic fixes without restarting.

## Which Model Should I Pick?

| Model ID | Best For | Live Interim Text | Est. Price (per hr) | Monthly (5 hr) | Release Latency* |
| --- | --- | --- | --- | --- | --- |
| `qwen-audio-3.1-asr-flash-message` | **Default pick**: cheapest, removes fillers ("um/uh") and cleans phrasing | No (full sentence on release) | **~¥0.29** *(measured ~12 tok/s)* | **~¥1.45** | **~380 ms** |
| `fun-asr-realtime-2026-02-28` | **Speed & live preview**: see words appear as you speak, strong dialects | **Yes** | **¥1.19** (`¥0.00033/s`) | **~¥5.94** | **~260 ms** |

*\*Measured on a local test machine; actual latency and token usage may vary and are not guaranteed.*

> Tip: Avoid legacy `qwen3-asr-flash*` models — they are marked for deprecation on Bailian.  
> To add any other DashScope-compatible duplex WebSocket ASR model, append an entry under `models` in `config.json` and restart.

## Configuration (`config.json`)

See [`config/config.example.json`](config/config.example.json) for a full template:

| Field | Description | Default |
| --- | --- | --- |
| `api_key` | DashScope API key (`DASHSCOPE_API_KEY` env var overrides) | `""` |
| `ws_url` | Encrypted `wss://` WebSocket endpoint | `wss://dashscope.aliyuncs.com/api-ws/v1/inference` |
| `model` | Active model ID (auto-updated when switching from the tray menu) | `qwen-audio-3.1-asr-flash-message` |
| `models` | List of tray-selectable models (`id`, `name`, `description`, optional `ws_url`, optional `api_key`) | 2 default models |
| `hotkey` | Push-to-talk key name (see table below) | `RControlKey` |
| `language` | UI language: `auto`, `en`, or `zh` | `auto` |
| `hold_threshold_ms` | Short-tap guard in ms (`30–600`) | `120` |
| `pre_roll_ms` | In-memory pre-roll buffer in ms (`0–1000`) | `250` |
| `restore_clipboard` | Restore previous clipboard text after pasting (only if unchanged) | `true` |
| `clipboard_restore_delay_ms` | Delay before restoring clipboard (`80–1000`) | `180` |
| `max_silence_seconds` | Auto-stop only after continuous silence (never interrupts active speech; `0` disables) | `20` |

## Hotkey Cheat Sheet

Use exact `System.Windows.Forms.Keys` names in `config.json`:

| Physical Key | `hotkey` Value | Notes |
| --- | --- | --- |
| Right `Ctrl` | `RControlKey` | **Recommended default** — rarely conflicts with apps |
| Left `Ctrl` | `LControlKey` | Works, chords like `Ctrl+C` still cancel safely |
| Right `Shift` | `RShiftKey` | May toggle Chinese/English in Microsoft Pinyin |
| Left `Shift` | `LShiftKey` | May toggle Chinese/English in Microsoft Pinyin |
| `F8` – `F12` | `F8`, `F9`, `F10`, `F11`, `F12` | Clean dedicated keys |
| `Pause / Break` | `Pause` | Great unused key on full keyboards |
| `Scroll Lock` | `Scroll` | Rarely used by apps |
| `Insert` | `Insert` | Dedicated key |
| `Caps Lock` | `Capital` | Still toggles Caps Lock when released |
| Menu Key | `Apps` | Key between Right `Win` and Right `Ctrl` |
| `Alt` keys | `LMenu` / `RMenu` | **Not recommended** — `Alt` activates app menu bars and can break pasting |

## Network Tip

For lower latency, add `dashscope.aliyuncs.com` (or `*.aliyuncs.com`) to your proxy direct/bypass rules if you use one.

## Build & Publish

Run `.\scripts\build-all.ps1` to produce all three release packages under `dist\`:

- `dist\dotnet-fdd` — `.NET 10` framework-dependent single-file (~240 KB; requires `.NET 10` Desktop Runtime)
- `dist\dotnet-self-contained` — `.NET 10` self-contained compressed single-file (~49 MB; zero prerequisites)
- `dist\net48` — `.NET Framework 4.8` (~85 KB; runs on stock Windows 10/11 — keep `QuickVoice.exe.config` beside `QuickVoice.exe`)

## Project Structure

```text
quick-voice/
├── src/QuickVoice/
│   ├── Program.cs                 # Entry point & global exception handlers
│   ├── App/                       # VoiceAppContext, DictationController, Config, Localization, ThemeSupport
│   ├── Audio/                     # winmm PCM16 capture + pre-roll ring buffer
│   ├── Asr/                       # DashScope duplex WebSocket client
│   ├── Platform/                  # Hotkey hook, paste injector, Task Scheduler, net48 shims
│   └── UI/                        # TrayController & non-focus-stealing StatusOverlay
├── config/                        # config.example.json & replace.txt
├── scripts/                       # build-all.ps1 & uninstall.ps1
└── .github/workflows/             # CI build & release automation
```

## Privacy & Logging

- No audio is written to disk and no voice data leaves the machine unless you hold the hotkey.
- When you hold the hotkey, audio is sent directly from your computer to your configured ASR endpoint (DashScope by default) over TLS (`wss://`) using your own API key.
- This project collects **no telemetry, analytics, or personal data**, and sends **no data to the developer or any third party** other than your configured ASR endpoint.
- `quick-voice.log` (auto-rotated at 2 MB) stays strictly on your local disk and records lifecycle events, latency, token counts, and errors only — never your API key or recognized text.

## Code Signing Policy

Free code signing provided by [SignPath.io](https://signpath.io/), certificate by [SignPath Foundation](https://signpath.org/). *(Application pending / upon approval, release binaries built on GitHub-hosted runners will be signed via SignPath.)*

### Project Roles

- **Author / Committers**: [@rio-csharp](https://github.com/rio-csharp)
- **Reviewers**: [@rio-csharp](https://github.com/rio-csharp)
- **Approvers**: [@rio-csharp](https://github.com/rio-csharp)

All repository administrators use GitHub multi-factor authentication (MFA).

## Uninstall

1. Uncheck **Auto-start** in the tray menu (automatically deletes the `QuickVoice` scheduled task), exit, and delete the folder.
2. Or run `.\scripts\uninstall.ps1` (add `-RemoveFolder` to remove the directory as well).

## License

[MIT](LICENSE)
