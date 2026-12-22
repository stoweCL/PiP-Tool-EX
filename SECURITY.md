# Security Policy

[日本語](#日本語) | [English](#english)

## 日本語

### サポート対象バージョン

セキュリティ修正は原則として最新のメジャーバージョン（`main` および最新の GitHub Releases）に対して提供されます。

| バージョン | サポート状況 |
| --- | --- |
| `1.x`（最新リリース） | :white_check_mark: サポート対象 |
| `< 1.0` | :x: サポート対象外 |

### 脆弱性の報告方法

セキュリティ上の脆弱性を発見した場合は、**公開の Issue や Pull Request に悪用方法や再現コード（PoC）を投稿しないでください。**

1. リポジトリの [Security](https://github.com/stoweCL/PiP-Tool-EX/security) タブで GitHub の Private Vulnerability Reporting（Security Advisories）が利用可能な場合は、そちらから非公開で報告してください。
2. 非公開報告が利用できない場合は、[Issues](https://github.com/stoweCL/PiP-Tool-EX/issues) に脆弱性の詳細や悪用手順を含めず、「セキュリティに関する非公開連絡を希望」とだけ記載して `@stoweCL` までお知らせください。折り返し連絡方法をご案内します。

### 報告に含めていただきたい情報

- 対象バージョン（例：`v1.0.0` またはコミットハッシュ）
- OS 環境（例：Windows 11 64-bit）
- 脆弱性の概要と想定される影響範囲
- 再現手順（可能であれば最小限の手順）
- 修正案があればその内容

### 対応方針と対象範囲

- 個人開発のオープンソースプロジェクトのためベストエフォートでの対応となりますが、報告受領後できる限り速やか（目安：7日以内）に初回確認を行い、修正および公開時期を調整します。
- 録画機能で使用する `ffmpeg.exe` は本リポジトリには同梱していません。FFmpeg 本体に起因する脆弱性については、[FFmpeg](https://ffmpeg.org/) プロジェクトへご報告ください。

---

## English

### Supported Versions

Security fixes are generally provided for the latest release series (`main` and the latest GitHub Releases).

| Version | Supported |
| --- | --- |
| `1.x` (Latest release) | :white_check_mark: Supported |
| `< 1.0` | :x: Not supported |

### Reporting a Vulnerability

If you discover a security vulnerability, **please do not disclose exploit details or proof-of-concept code in public Issues or Pull Requests.**

1. Check the repository's [Security](https://github.com/stoweCL/PiP-Tool-EX/security) tab and submit a private report via GitHub Private Vulnerability Reporting (Security Advisories) if enabled.
2. If private vulnerability reporting is not available there, open a brief [GitHub Issue](https://github.com/stoweCL/PiP-Tool-EX/issues) **without** including sensitive details or exploit steps, asking `@stoweCL` for a private contact channel.

### What to Include

- Affected version (e.g., `v1.0.0` or commit SHA)
- Operating system version (e.g., Windows 11 64-bit)
- Summary of the vulnerability and potential impact
- Minimal steps to reproduce
- Suggested fix or mitigation, if any

### Response & Scope

- Because this is a personal open-source project maintained on a best-effort basis, we aim to acknowledge reports promptly (typically within 7 days) and coordinate a fix before public disclosure.
- `ffmpeg.exe` is an external binary not bundled with PiP-Tool-EX. Vulnerabilities in FFmpeg itself should be reported upstream to the [FFmpeg](https://ffmpeg.org/) project.
