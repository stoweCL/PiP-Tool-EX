# Contributing to PiP-Tool-EX

[日本語](#日本語) | [English](#english)

## 日本語

PiP-Tool-EX へのご関心ありがとうございます。バグ報告、機能要望、ドキュメント改善、Pull Request を歓迎します。

### バグ報告・機能要望

- 新しく Issue を作成する前に、既存の [Issues](https://github.com/stoweCL/PiP-Tool-EX/issues) で同様の報告がないか確認してください。
- **バグ報告**：`Bug report` テンプレートを使用し、Windows のバージョン、PiP-Tool-EX のバージョン、対象アプリ、再現手順、スクリーンショット等をできる限り記載してください。
- **機能要望**：`Feature request` テンプレートを使用し、解決したい課題と期待する動作を記載してください。
- **セキュリティ脆弱性**：公開 Issue ではなく [SECURITY.md](SECURITY.md) に従って報告してください。

### 開発環境とビルド

- **OS**：Windows 10 / 11（64-bit）
- **開発ツール**：Visual Studio（`.NET デスクトップ開発` ワークロード、`.NET Framework 4.8` ターゲット パック）

ビルド手順：

1. このリポジトリをフォークしてローカルにクローンします。
2. Visual Studio で `PiP Tool.sln` を開き、NuGet パッケージを復元します。
3. `PiP-Tool` プロジェクトを `Debug` または `Release`（`x64`）でビルドします（`PiP-Tool.Installer` のビルドは不要です）。
4. 録画機能の動作確認を行う場合は、別途 [FFmpeg](https://ffmpeg.org/) の `ffmpeg.exe` を用意して実行ファイルと同じフォルダに置くか `PATH` に追加してください（`ffmpeg.exe` や大容量バイナリはコミットしないでください）。

### プロジェクト構成

- `PiP-Tool/`：WPF メインアプリケーション（UI・ViewModel・スクリーンショット・録画・ローカライズ）
- `PiP-Tool.Native/`：Win32 / DWM 等のネイティブ API ラッパー
- `PiP-Tool.Shared/`：共通ヘルパー・定数・ロガー
- `PiP-Tool.MachineLearning/`：補助モジュール

### Pull Request のガイドライン

1. `main` ブランチからトピックブランチを作成してください（例：`fix/crop-alignment`、`feat/recording-preset`）。
2. 1 つの PR につき 1 つの目的に絞り、既存の C# / XAML のコードスタイルに合わせて変更してください。
3. UI の文言を追加・変更する場合は、日本語と英語の両方のリソースファイルを更新してください：
   - `PiP-Tool/Resources/Strings/StringResources.xaml`
   - `PiP-Tool/Resources/Strings/StringResources.en.xaml`
4. 変更内容について Windows 上でビルドおよび影響範囲の手動動作確認を行ってください。
5. PR の説明には、変更の目的・変更点・確認した手順を簡潔に記載してください。

### ライセンス

本リポジトリへコントリビューションを提出することにより、提供された変更が本プロジェクトの [MIT License](LICENSE) の下でライセンスされることに同意したものとみなされます。

---

## English

Thank you for your interest in contributing to PiP-Tool-EX! Bug reports, feature suggestions, documentation improvements, and Pull Requests are welcome.

### Reporting Bugs & Requesting Features

- Before opening a new issue, please search existing [Issues](https://github.com/stoweCL/PiP-Tool-EX/issues) to avoid duplicates.
- **Bug reports**: Use the `Bug report` template and include your Windows version, PiP-Tool-EX version, target application, steps to reproduce, and screenshots if helpful.
- **Feature requests**: Use the `Feature request` template and describe the problem you want to solve along with the desired behavior.
- **Security vulnerabilities**: Please follow [SECURITY.md](SECURITY.md) instead of opening a public issue.

### Development Setup & Build

- **OS**: Windows 10 / 11 (64-bit)
- **Toolchain**: Visual Studio with the `.NET desktop development` workload and `.NET Framework 4.8` targeting pack

Build steps:

1. Fork this repository and clone your fork locally.
2. Open `PiP Tool.sln` in Visual Studio and restore NuGet packages.
3. Build the `PiP-Tool` project in `Debug` or `Release` mode (`x64`). Building `PiP-Tool.Installer` is not required.
4. To test recording features, provide `ffmpeg.exe` from [FFmpeg](https://ffmpeg.org/) locally next to `PiP-Tool-EX.exe` or on your `PATH`. Do not commit `ffmpeg.exe` or large binaries.

### Project Structure

- `PiP-Tool/`: Main WPF application (UI, ViewModels, screenshot, recording, localization)
- `PiP-Tool.Native/`: Win32 / DWM native interop definitions
- `PiP-Tool.Shared/`: Shared helpers, constants, and logger
- `PiP-Tool.MachineLearning/`: Auxiliary ML module

### Pull Request Guidelines

1. Create a feature branch from `main` (e.g., `fix/crop-alignment`, `feat/recording-preset`).
2. Keep changes focused on a single concern and follow the existing C# / XAML code style.
3. When adding or modifying user-facing UI text, update both localization resource files:
   - `PiP-Tool/Resources/Strings/StringResources.xaml`
   - `PiP-Tool/Resources/Strings/StringResources.en.xaml`
4. Build the solution on Windows and manually verify the affected behavior.
5. In the PR description, clearly explain what changed, why, and how it was tested.

### License

By submitting a contribution to this repository, you agree that your contribution will be licensed under the project's [MIT License](LICENSE).
