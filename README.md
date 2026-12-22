# PiP-Tool-EX

[日本語](#日本語) | [English](#english)

## 日本語

Windows の画面やウィンドウの一部を、常に手前に小窓（ピクチャー・イン・ピクチャー）表示できるツールです。  
[LionelJouin/PiP-Tool](https://github.com/LionelJouin/PiP-Tool) をベースに、画面領域の切り抜き・録画・スクショなどの機能を追加しています。

### ダウンロード

最新のビルド済みファイルは [Releases](https://github.com/stoweCL/PiP-Tool-EX/releases) からダウンロードできます。

1. [Releases](https://github.com/stoweCL/PiP-Tool-EX/releases) ページから最新の `PiP-Tool-EX.zip` をダウンロードし、任意のフォルダに解凍します。
2. 解凍したフォルダ内の `PiP-Tool-EX.exe` を起動します。

※録画機能を使う場合は別途 `ffmpeg.exe` が必要です（詳しくは [動作環境](#動作環境) を参照してください）。

### できること

- **ウィンドウや画面の一部を小窓表示**
  - ウィンドウ全体・ウィンドウの一部・画面に映っている範囲をそのまま PiP 表示できます。
- **小窓の自由な調整**
  - ドラッグで移動、端のドラッグで拡大縮小、`Alt + ドラッグ` で表示範囲のトリミングができます。
- **スクリーンショット（`Ctrl + S`）**
  - 小窓に映っている範囲を PNG 保存し、同時にクリップボードへコピーします。
- **音声付き録画（`Ctrl + R`）**
  - 小窓の範囲を MP4 / MKV で録画できます。アプリ単体の音声（Windows 10 2004+）・デスクトップ音声・マイク録音や、NVIDIA GPU エンコード（AV1 / HEVC / H.264）に対応しています。
  - 録画中の赤い枠線は右クリックメニューから非表示にできます。
- **ランチャー画面の調整**
  - ウィンドウ検索、自由リサイズ、表示倍率変更（`Ctrl + ホイール` / `Ctrl + 0` でリセット）、最前面ピン留めに対応。
- **日本語 / 英語対応**
  - OS の言語に自動対応し、設定からいつでも切り替えられます。

### おすすめの使い方（仮想デスクトップで動画を見ながら作業）

Windows の仮想デスクトップ機能と組み合わせると、作業画面を散らかさずに動画を見られます。

1. `Win + Tab` で **デスクトップ 2** を作成し、そこで動画を流して PiP ウィンドウを作成する
2. もう一度 `Win + Tab` を開き、**PiP ウィンドウだけ** を **デスクトップ 1** へドラッグして移動する
3. 元の動画プレイヤーはデスクトップ 2 に置いたまま、メインのデスクトップ 1 では小窓だけを表示して快適に視聴できます

### よく使う操作

- **PiP ウィンドウ**：`Ctrl+S` スクショ / `Ctrl+R` 録画開始・停止 / `Alt+ドラッグ` トリミング / `Alt+ダブルクリック` トリミング解除 / 右クリックで各種設定
- **ランチャー**：端をドラッグでリサイズ / `Ctrl+ホイール` 倍率変更 / `Ctrl+0` サイズを戻す

### 動作環境

- **OS**：Windows 10 / 11 (64-bit) ※**Windows 専用**（Windows 環境でのみ動作確認済み。macOS / Linux 非対応）
- **ランタイム**：.NET Framework 4.8
- **アプリ単体の音声録音**：Windows 10 2004 以降
- **GPU エンコード（任意）**：NVIDIA GPU（NVENC 対応環境で AV1 / HEVC / H.264 を利用可能。非対応環境では CPU の `libx264` に自動で切り替わります）
- **FFmpeg（録画機能を使う場合のみ）**：別途 [FFmpeg](https://ffmpeg.org/) の `ffmpeg.exe` を用意して、`PiP-Tool-EX.exe` と同じフォルダに置くか `PATH` に追加（または録画設定から指定）してください。※本リポジトリには同梱していません。

### ビルド

Visual Studio で `PiP Tool.sln` を開き、NuGet パッケージを復元して `PiP-Tool` を `Release` でビルドします（`PiP-Tool.Installer` のビルドは不要です）。

※個人開発のツールのため、ご利用は自己責任でお願いします。

---

## English

A Windows tool that pins any window or screen region on top in a small Picture-in-Picture (PiP) window.  
Based on [LionelJouin/PiP-Tool](https://github.com/LionelJouin/PiP-Tool), with added region capture, recording, and screenshot features.

### Download

Prebuilt binaries are available on the [Releases](https://github.com/stoweCL/PiP-Tool-EX/releases) page.

1. Download the latest `PiP-Tool-EX.zip` from [Releases](https://github.com/stoweCL/PiP-Tool-EX/releases) and extract it to a folder of your choice.
2. Run `PiP-Tool-EX.exe` inside the extracted folder.

*`ffmpeg.exe` is required only for recording and is not bundled (see [System Requirements](#system-requirements)).*

### Features

- **Pin windows or screen regions**
  - Show a whole window, part of a window, or a visible screen region directly in PiP mode.
- **Easy window adjustments**
  - Drag to move, drag edges to resize, and `Alt + drag` to crop.
- **Screenshots (`Ctrl + S`)**
  - Saves the PiP view as a PNG and copies it to the clipboard.
- **Video & audio recording (`Ctrl + R`)**
  - Record the PiP view to MP4 / MKV with per-app audio (Windows 10 2004+), desktop audio, microphone capture, and NVIDIA GPU encoding (AV1 / HEVC / H.264).
  - The red recording border can be turned off from the right-click menu.
- **Customizable launcher**
  - Window search, free resizing, UI scaling (`Ctrl + Wheel` / `Ctrl + 0` to reset), and an optional always-on-top pin.
- **English & Japanese UI**
  - Follows your OS language automatically and can be switched anytime in settings.

### Recommended Tip (Watch Videos Across Virtual Desktops)

Combine PiP-Tool-EX with Windows virtual desktops to keep your main workspace clutter-free:

1. Press `Win + Tab` to create **Desktop 2**, play your video there, and create a PiP window
2. Open `Win + Tab` again and drag **only the PiP window** onto **Desktop 1**
3. Leave the original video window hidden on Desktop 2 and enjoy watching only the small PiP view on your main desktop

### Shortcuts

- **PiP window**: `Ctrl+S` screenshot / `Ctrl+R` start or stop recording / `Alt+drag` crop / `Alt+double-click` reset crop / right-click for settings
- **Launcher**: drag edges to resize / `Ctrl+Wheel` scale / `Ctrl+0` reset size

### System Requirements

- **OS**: Windows 10 / 11 (64-bit) — **Windows only** (tested on Windows only; macOS and Linux are not supported)
- **Runtime**: .NET Framework 4.8
- **Per-app audio capture**: Windows 10 2004 or later
- **GPU encoding (optional)**: NVIDIA GPU with NVENC for AV1 / HEVC / H.264 (automatically falls back to CPU `libx264` otherwise)
- **FFmpeg (for recording only)**: Provide `ffmpeg.exe` from [FFmpeg](https://ffmpeg.org/) by placing it next to `PiP-Tool-EX.exe`, adding it to `PATH`, or selecting it in Recording Settings. *(Not bundled in this repository.)*

### Build

Open `PiP Tool.sln` in Visual Studio, restore NuGet packages, and build the `PiP-Tool` project in `Release` mode (`PiP-Tool.Installer` is not needed).

*This is a personal project provided as-is; please use it at your own risk.*

---

## Credits & License

- Original Project: [LionelJouin/PiP-Tool](https://github.com/LionelJouin/PiP-Tool) by Lionel Jouin
- License: MIT License — see [LICENSE](LICENSE) for details.
