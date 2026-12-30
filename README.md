# FastAsk

![Platform](https://img.shields.io/badge/platform-Windows-0078D4?style=flat-square)
![.NET](https://img.shields.io/badge/.NET-11.0-512BD4?style=flat-square)
![UI](https://img.shields.io/badge/UI-WPF-38BDF8?style=flat-square)
![License](https://img.shields.io/badge/status-v1.0.0-34D399?style=flat-square)

FastAsk is a lightweight, incognito-like Windows quick-ask popup client for Antigravity. Press `Ctrl + <` from anywhere to open an already pre-warmed empty chat window immediately, send a question using your default model and reasoning effort, view streaming replies and expandable tool call details, and close the window to automatically archive the conversation in Antigravity.

## Features

- **Instant `Ctrl + <` Global Hotkey**: Uses Win32 `RegisterHotKey` (`VK_OEM_102` for Turkish Q `<`) and keeps one unused empty chat window pre-warmed in RAM so every press opens immediately.
- **Multi-Window Support**: Every hotkey press opens a separate empty chat window.
- **Archive on Close**: Conversations are only created on the first sent message and are archived automatically in Antigravity when the window closes.
- **Model & Effort Selection**: Pick models and reasoning efforts per window, with `Gemini Helium (Low)` as the default.
- **Live Streaming & Tool Details**: Streams assistant replies directly from Antigravity's local Connect HTTP+JSON API (`StreamAgentStateUpdates`) and displays collapsible tool call cards with full input, result, and status details.
- **FastAsk-Only Custom Agents Instructions**: Add extra instructions in Settings that are appended as a custom `declarativeMixinConfig.promptSections` entry solely for conversations started from FastAsk, leaving your global `AGENTS.md` untouched.
- **Portable Data & Bilingual UI**: Settings and Turkish/English localization files stay in `UserData`, and diagnostic logs stay in `AppCache\Logs` next to the executable.

## Installation

Download the release package from GitHub Releases:

- **`FastAsk.exe`**: Self-contained single-file Windows executable (no runtime install required).
- **`FastAsk-FrameworkDependent-RequiresNET11.exe`**: Framework-dependent single-file executable requiring the **.NET 11 Desktop Runtime** (`win-x64`).

> The executables are digitally signed. To let Windows verify the signature, run `Install-Certificate.cmd` from `SignatureTrust.zip` once. The programs run without it; only the signature stays unverified.

## Keyboard Shortcuts

- `Ctrl + <` — Open a new empty chat window immediately
- `Enter` — Send message
- `Shift + Enter` — Insert a new line
- `Esc` — Close and archive the current chat window
