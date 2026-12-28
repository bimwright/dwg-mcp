<!-- mcp-name: io.github.bimwright/dwg-mcp -->

<p align="center">
  <img src="https://raw.githubusercontent.com/bimwright/.github/master/assets/logos/dwg-mcp.png" alt="dwg-mcp" width="160" />
</p>

<h1 align="center">dwg-mcp</h1>

<p align="center">
  Autodesk AutoCAD 2022-2027 向けローカル Model Context Protocol (MCP) ゲートウェイ。
</p>

<p align="center">
  <a href="https://github.com/bimwright/dwg-mcp/actions/workflows/build.yml"><img src="https://github.com/bimwright/dwg-mcp/actions/workflows/build.yml/badge.svg" alt="build" /></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-Apache%202.0-blue.svg" alt="license" /></a>
  <a href="#対応バージョン"><img src="https://img.shields.io/badge/AutoCAD-2022--2027-186BFF" alt="AutoCAD 2022-2027" /></a>
  <a href="#ツール"><img src="https://img.shields.io/badge/MCP-84%20tools-6C47FF" alt="MCP 84 tools" /></a>
  <a href="https://github.com/bimwright/dwg-mcp/releases/latest"><img src="https://img.shields.io/github/v/release/bimwright/dwg-mcp" alt="latest release" /></a>
  <a href="https://bimwright.dev"><img src="https://img.shields.io/badge/website-bimwright.dev-0B5FFF" alt="website: bimwright.dev" /></a>
</p>

<p align="center">
  <a href="README.md">English</a> | <a href="README.vi.md">Tiếng Việt</a> | <a href="README.zh-CN.md">简体中文</a> | 日本語
</p>

## 概要

`dwg-mcp` は MCP 対応 AI クライアント (Claude、Antigravity、Codex、Grok Build、Pi、OpenCode、Devin、Kilo、Hermes、OpenClaw ほか stdio MCP クライアント) をローカルの Autodesk AutoCAD 2022-2027 セッションにネイティブ ObjectARX .NET API 経由で直接接続します。エンティティ・画層・ブロックの照会、DWG 作図と編集、ビュー取得、DXF 出力、注釈更新、C# スクリプト実行をクラウド中継なしでローカル完結できます。

| 項目 | 内容 |
|---|---|
| ホスト製品 | Autodesk AutoCAD 2022-2027 (Windows) |
| アーキテクチャ | .NET 10 MCP stdio サーバー + 年次別インプロセス AutoCAD プラグイン |
| ローカル通信 | ループバック TCP (2022-2024) / 名前付きパイプ (2025-2027)、トークン認証付き |
| ツール構成 | 10 ツールセット計 84 ツール (素起動時 60 ツール)、C# スクリプトと ToolBaker 対応 |
| 安全制御 | `--read-only` (31 読取専用ツール)、PID・図面固定、アトミックバッチ、LISP 実行禁止 |
| MCP プロトコル | MCP stdio (ツール、プロンプト、明示的な権限アノテーション、レスポンス予算制御) |
| ライセンス | Apache-2.0 |

## 主な機能

| 分野 | できること |
|---|---|
| 照会と監査 | 大規模 DWG のプロファイル取得、密集領域のバンド分割 (`cluster_bands`)、画層・型・WCS 範囲でのページング検索。 |
| 作図と編集 | 線分・円・円弧・ポリライン・矩形・楕円・点・ラスター画像の作成；移動・回転・尺度変更・複写・オフセット・削除、`atomic=true` トランザクション実行。 |
| ブロック・注釈・寸法 | ブロック定義一覧・挿入・分解・属性編集；DBText・MText・MLeader・表・長さ/平行/半径/直径寸法の作成。 |
| 図面管理と出力 | 最近開いた図面と開いている図面の一覧、図面のオープンと切替、許可済みシステム変数の読み書き、保存、`dry_run` 付き Purge、DXF 出力。 |
| 視覚確認 | 全体・窓・エンティティズーム；`CapturePreviewImage` によるネイティブビュー取得、部分領域拡大確認、カメラ復元。 |
| テキスト・Unicode 整形 | 図面テキストの空間クラスタリング、SHX から `Bimwright_Unicode` への変換、文字高さ調整、1 トランザクションでの一括更新。 |
| C# スクリプトと ToolBaker | 構造化 JSON `data` と `compile_only` 診断付きで同期 Roslyn C# を実行；反復手順をベイクツール化。 |
| ホスト UI と変更履歴 | アクティビティトースト (`MCPTOAST`)、セッション履歴 (`MCPHISTORY`)、`dwg:` クリック遷移付きレポート画面 (`MCPREPORTS`)、図面別 SQLite 履歴。 |

## 活用例

[![dwg-mcp により AutoCAD 2025 でネイティブ作成した ISO A1 一般配置図: 平面図、A-A 断面図、ベースプレート・フランジ詳細図、ネイティブ BOM 表、BIMwright 表題欄](.github/assets/showcase/autocad-engineering-sheet.png)](.github/assets/showcase/autocad-engineering-sheet.png)

*AutoCAD 2025 ネイティブ ISO A1 図面 (494 ネイティブエンティティ: 属性付きブロック、ハッチング、寸法、ネイティブ BOM 表、ロゴ画像) を `dwg_send_code`、`dwg_attach_image`、`dwg_capture_view_image` で作成。クリックでフル解像度 (`3308 x 2337`) を表示します。*

AutoCAD 2025 で 78 ツールのベンチマークを検証済み ([ベンチマーク記録](docs/benchmarks/2026-11-23-autocad-2025.md))、実務図面で 220 回の実行実績があります。

すぐ試せるプロンプト例:

- "この DWG のプロファイルを取得し、モデル空間で要素数が多い画層を一覧化して AutoCAD リンク付きで報告して。"
- "ハンドル `7F5AD` と `7F5AE` の影響調査を行い、画層 `A-NOTE` に移動してプロパティを再確認して。"
- "`(1200, 450)` にブロック `VALVE-CHECK` を挿入し、属性 `V-104` を設定して周辺ビューをキャプチャして。"
- "画層 `A-DIM` の通り芯に沿って長さ寸法を追加し、`dry_run=true` で未使用オブジェクトを確認して DXF に出力して。"

## クイックスタート

### 方法 1: AI エージェントによる自動インストール

ローカル端末を実行できる AI エージェント (Claude、Antigravity、Codex、Grok Build、Pi、OpenCode、Devin、Kilo、Hermes、OpenClaw など) に以下を貼り付けます:

```text
Check the current version of AutoCAD in this PC and install the BIMwright dwg-mcp latest release for me
```

### 方法 2: 手動インストール (Windows Setup または PowerShell ZIP)

**Windows Setup（.exe、v2.6.1 以降）：** [GitHub Releases](https://github.com/bimwright/dwg-mcp/releases/latest) から `DwgMcp.Setup-<tag>-win-x64.exe` をダウンロードし、AutoCAD を終了してから実行し、AutoCAD のバージョンと接続する AI アプリを選択します。管理者権限は不要です。まだコード署名がないため、実行前に Windows が確認を求めた場合は `.sha256` ファイルと照合してください。削除するには **Windows の設定 -> アプリ -> インストールされているアプリ -> dwg-mcp** を開きます。

**PowerShell Setup ZIP：**

1. **最新リリースをダウンロード:** [GitHub Releases](https://github.com/bimwright/dwg-mcp/releases/latest) から `DwgMcp.Setup-<tag>-win-x64.zip` を取得して展開します。
2. **インストーラーを実行:** AutoCAD を閉じ、展開フォルダで PowerShell を開いて `-WhatIf` 確認後にインストールします:

```powershell
powershell -ExecutionPolicy Bypass -File .\install.ps1 -WhatIf
powershell -ExecutionPolicy Bypass -File .\install.ps1
```

3. **ソースからインストールする場合:** リポジトリを取得してビルドし、対象年のスクリプトを実行します:

```powershell
git clone https://github.com/bimwright/dwg-mcp.git
cd dwg-mcp
dotnet build src/Bimwright.Dwg.sln
powershell -ExecutionPolicy Bypass -File .\scripts\install.ps1 -Years 2024
```

**動作確認:** AI クライアントを再起動し、AutoCAD で DWG を開いて `dwg_get_drawing_info` の実行を依頼します。

詳細手順 (アップグレード、アンインストール、NuGet、Claude Desktop MCPB、各クライアント設定): [docs/install.md](docs/install.md) | [docs/mcp-client-wiring.md](docs/mcp-client-wiring.md)。

## アーキテクチャ

```text
AI クライアント (Claude / Antigravity / Codex / Grok Build / Pi / OpenCode / ...)
  |  MCP over stdio
  v
Bimwright.Dwg.Server (.NET 10 コンソールゲートウェイ)
  |  ループバック TCP (2022-2024) または名前付きパイプ (2025-2027) + セッショントークン
  v
Bimwright.Dwg.Plugin (AutoCAD 2022-2027 シェル)
  |  Application.Idle ディスパッチ + Document.LockDocument()
  v
Autodesk AutoCAD .NET API (ObjectARX 2022-2027)
```

- ローカル 2 プロセス構成: サーバーは AutoCAD SDK に依存せず、AutoCAD 未導入環境でもビルド・テスト可能です。
- メインスレッド安全: `DwgApiExecutor` と `MainThreadExecutor` が `Application.Idle` 上で直列実行してから図面ロックを取得します。
- スレッド・検出・Roslyn 分離・プロトコル詳細: [ARCHITECTURE.md](ARCHITECTURE.md)。

## 対応バージョン

| バージョン | ObjectARX | プラグイン TFM | 通信方式 | 備考 |
|---|---|---|---|---|
| AutoCAD 2022-2024 | 24.1-24.3 | `net48` | ループバック TCP | 共通ソースから年次別シェルをビルド |
| AutoCAD 2025-2026 | 25.0-25.1 | `net8.0-windows` | 名前付きパイプ | Windows ループバックファイアウォール警告を回避 |
| AutoCAD 2027 | 26.0 | `net10.0-windows` | 名前付きパイプ | ネイティブ .NET 10 ホスト対応 |

リリース版 Setup ZIP には AutoCAD `2022-2027` 全 6 バージョン向けのビルド済みプラグインを同梱しており、`manifest.json` で確認できます。

## ツール

| ツールセット | 既定 | 読取専用 | 件数 | 代表例 |
|---|---:|---:|---:|---|
| `query` | はい | 12 | 12 | `dwg_health`, `dwg_get_drawing_profile`, `dwg_query_entities`, `dwg_cluster_bands`, `dwg_inspect_lisp` |
| `modify` | はい | 0 | 21 | `dwg_create_layer`, `dwg_create_line`, `dwg_create_polyline`, `dwg_move_entities`, `dwg_erase_entities` |
| `meta` (`code`) | はい | 10 | 21 | `dwg_switch_target`, `dwg_open_drawing`, `dwg_survey_change_impact`, `dwg_batch_execute`, `dwg_send_code` |
| `view` | はい | 3 | 6 | `dwg_zoom_extents`, `dwg_zoom_to_entity`, `dwg_capture_view_image`, `dwg_inspect_view_region`, `dwg_restore_view` |
| `toolbaker` | 任意 | 3 | 6 | `dwg_list_baked_tools`, `dwg_run_baked_tool`, `dwg_list_bake_suggestions`, `dwg_accept_bake_suggestion` |
| `annotation` | 任意 | 0 | 4 | `dwg_create_text`, `dwg_create_mtext`, `dwg_create_leader`, `dwg_create_table` |
| `block` | 任意 | 2 | 5 | `dwg_list_blocks`, `dwg_get_block_attributes`, `dwg_insert_block`, `dwg_set_block_attributes`, `dwg_explode_block` |
| `dimension` | 任意 | 0 | 4 | `dwg_create_linear_dimension`, `dwg_create_aligned_dimension`, `dwg_create_radial_dimension`, `dwg_create_diameter_dimension` |
| `export` | 任意 | 0 | 1 | `dwg_export_dxf` |
| `drawing` | 任意 | 1 | 4 | `dwg_get_variables`, `dwg_set_system_variable`, `dwg_save_drawing`, `dwg_purge_drawing` |

素起動時は 60 ツール (読取専用 25 ツール)。`install.ps1` は `"toolsets": ["all"]` を設定し全 84 ツールを有効化します (`--read-only` では 31 ツール)。
全ツール一覧: [docs/tools.md](docs/tools.md)。ベンチマーク: [docs/benchmarks/2026-11-23-autocad-2025.md](docs/benchmarks/2026-11-23-autocad-2025.md)。

## セキュリティと権限

- ローカルループバック専用通信で、セッション毎の 32 バイト CSPRNG セッショントークンにより検証します。
- 書き込み前に `dwg_switch_target` で PID とアクティブ図面の明示確認が必要です。
- `--read-only` は登録時に全書き込み・スクリプト実行ツールを除外します。
- 過去に第三者が作成した AutoLISP スクリプトには未検証の副作用やセキュリティリスクが多く存在するため、`dwg_run_lisp` は常時ブロックされます。旧 `.lsp` は `dwg_inspect_lisp` で実行せずに静的解析し、型付きツールまたは制御された同期 C# (`dwg_send_code`、`--disable-send-code` と `MCPDISABLECODE` で無効化可能) で AI エージェントが意図的に再実装する方針です。
- 広範なワイルドカード `mcp__dwg-mcp__*` は許可せず、[docs/safety.md](docs/safety.md) のテスト検証済み 31 ツール読取専用許可リストを使用してください。
- 詳細ポリシー、自動モード、レスポンス予算、任意ログ: [docs/safety.md](docs/safety.md) | [docs/configuration.md](docs/configuration.md)。

## ドキュメント

| ドキュメント | 内容 |
|---|---|
| [ARCHITECTURE.md](ARCHITECTURE.md) | プロセス構成、スレッド、検出、Roslyn スクリプト、プロトコル |
| [AGENTS.md](AGENTS.md) | AI エージェント向け導入・運用ガイド |
| [docs/install.md](docs/install.md) | Setup ZIP、更新、削除、NuGet、Claude Desktop MCPB、ソースビルド |
| [docs/mcp-client-wiring.md](docs/mcp-client-wiring.md) | Claude、Antigravity、Codex、Grok Build、Pi、OpenCode、Devin、Kilo、Hermes、OpenClaw 設定 |
| [docs/tools.md](docs/tools.md) | 全 84 ツール仕様、空間ページング、出力パスポリシー |
| [docs/configuration.md](docs/configuration.md) | CLI オプション、環境変数、レスポンス予算、出力アーティファクト、ログ |
| [docs/safety.md](docs/safety.md) | ターゲット固定、読取専用許可リスト、権限、C# スクリプト、LISP 制限、ヘルス確認 |
| [PRIVACY.md](PRIVACY.md) | テレメトリなし、GitHub 更新確認の無効化、ローカル保存データ一覧、AI クライアント境界 |
| [docs/host-ui.md](docs/host-ui.md) | トースト通知、セッション履歴、レポート画面、図面別変更履歴 |
| [docs/workflows.md](docs/workflows.md) | 大規模図面監査、安全編集、Unicode テキスト整形、スモークチェック |
| [docs/benchmarks/2026-11-23-autocad-2025.md](docs/benchmarks/2026-11-23-autocad-2025.md) | AutoCAD 2025 全 78 ツール公開ベンチマーク |
| [CHANGELOG.md](CHANGELOG.md) | バージョン履歴とリリースノート |

問題・フィードバック：<https://bimwright.dev/feedback>

## bimwright ファミリー

| リポジトリ | 対象 | ライセンス |
|---|---|---|
| [rvt-mcp](https://github.com/bimwright/rvt-mcp) | Autodesk Revit 2022-2027 MCP ゲートウェイ | Apache-2.0 |
| [dwg-mcp](https://github.com/bimwright/dwg-mcp) | Autodesk AutoCAD 2022-2027 MCP ゲートウェイ (本リポジトリ) | Apache-2.0 |
| [nwd-mcp](https://github.com/bimwright/nwd-mcp) | Autodesk Navisworks Manage 2022-2027 MCP ゲートウェイ | Apache-2.0 |
| [ipt-mcp](https://github.com/bimwright/ipt-mcp) | Autodesk Inventor 2022-2027 MCP ゲートウェイ | Apache-2.0 |
| [bim-wiki](https://github.com/bimwright/bim-wiki) | バイリンガル BIM ナレッジベース (ISO 19650・ベトナム BIM 法規) | CC-BY-SA 4.0 |

## ライセンス

[Apache License 2.0](LICENSE)。サードパーティ表記: [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)。Autodesk、AutoCAD、DWG は Autodesk, Inc. の商標であり、bimwright は独立したオープンソースプロジェクトです。
