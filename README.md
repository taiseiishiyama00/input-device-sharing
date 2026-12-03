# input-device-sharing

PowerToys Mouse Without Borders 相当の **ソフト KVM（マウス・キーボード・クリップボード／ファイルコピー共有）** に、**カーソル連動の低遅延マイク共有** を統合した Windows 向け入力デバイス共有ツールです。

## 主な機能（v1）

- **マルチモニター対応マウス・キーボード共有**
  - 画面端（上下左右）を越えるだけで親 PC ↔ 子 PC をシームレスに行き来（異なる解像度・DPI 混在環境対応）
  - 日本語 IME（`半角/全角`・`変換`・`無変換`）やショートカットキー（`Win+H` 等）の完全転送
  - RDP / 物理マウス未接続環境向けのソフトウェアカーソル自動描画
  - 安全策：**緊急復帰ホットキー `Ctrl + Alt + Home`**、Heartbeat タイムアウト自動復帰（3 秒）、押下中キー全解放
- **双方向クリップボード＆ファイルコピー共有**
  - テキスト・スクリーンショット画像（PNG）・複数ファイル／フォルダ（`CF_HDROP`、64 KiB チャンク転送、上限 100 MB）
  - SHA-256 無限ループ防止・パストラバーサル対策付き
- **カーソル連動・低遅延マイク共有**
  - 暗号化 UDP（AES-256-GCM + ヘッダ AAD + 64 パケットリプレイ防御）で `48 kHz / 16-bit / Mono` 10ms PCM を超低遅延転送
  - 子 PC にカーソルがある間だけ音声を流し、親 PC に戻ったら即座に無音化（**ピン留め切替**：`カーソル追従` / `親に固定` / `子に固定` にライブ対応）
- **タスクトレイ常駐・自動再接続・スリープ復帰対応**
  - 設定は `%AppData%\InputDeviceSharing\config.json` に自動保存（PSK は Windows DPAPI で暗号化保護）
  - 共有 ON の間は常時 Listen／自動再接続（スリープ復帰・ネットワーク復旧時も即座に再接続）
  - Windows 起動時の自動起動（トレイ常駐）対応

---

## セットアップ手順（2 台の Windows PC・同一 LAN）

### 1. 仮想マイクの準備（子 PC でマイク共有を使う場合）
Windows の仕様上、子 PC に新しい仮想マイクを追加するには無料の **[VB-Cable](https://vb-audio.com/Cable/)** を子 PC へインストールしてください。
- 導入すると `CABLE Input`（入口）と `CABLE Output`（新しいマイク）が追加されます。
- 本アプリ（子 PC 側）は `CABLE Input` を自動検出して親 PC の音声を流し込みます。
- 子 PC の音声入力アプリ／AI ツール側のマイク入力には **`CABLE Output`** を選択してください。

### 2. ファイアウォール（子 PC 側）
同一 LAN 内で以下のポートの受信を許可してください（初回起動時の Windows セキュリティ警告で「プライベートネットワーク」を許可）：
- **TCP 24850**（認証・入力・クリップボード）
- **UDP 24850**（低遅延マイク音声）

### 3. 起動と初回設定
1. **子 PC**：アプリを起動 → **「子 PC（操作・マイク受信側）」** を選択 → 任意の事前共有鍵（PSK）を入力 → 右上トグルを **「共有 ON」** → **「設定を保存・反映」**（表示されている IP を控える）
2. **親 PC**：アプリを起動 → **「親 PC（操作・マイク送信側）」** を選択 → 子 PC の IP・同じ PSK・配置辺を選択 → 右上トグルを **「共有 ON」** → **「設定を保存・反映」**
3. 次回以降はトレイ常駐（および「Windows 起動時に自動起動」ON）で設定不要のまま自動接続されます。

---

## ビルド・テスト・単一 `.exe` 発行

必要環境：**.NET 10 SDK**

```powershell
# ビルド & 全自動テスト
dotnet build InputDeviceSharing.sln
dotnet test InputDeviceSharing.sln

# .NET ランタイム同梱の単一実行ファイル発行（out/win-x64/InputDeviceSharing.App.exe）
dotnet publish src/InputDeviceSharing.App/InputDeviceSharing.App.csproj `
  -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:DebugType=None -p:DebugSymbols=false -o out/win-x64
```

## セキュリティ設計

- すべての TCP/UDP 通信は **PSK-ECDH (P-256) + HKDF-SHA256 相互認証** および **AES-256-GCM 暗号化** を通ります（平文フォールバックなし）。
- 事前共有鍵（PSK）は Windows DPAPI（`CurrentUser` スコープ）で保護して保存し、ログには一切出力しません。
