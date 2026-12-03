# input-device-sharing

PowerToys Mouse Without Borders 相当のソフト KVM（マウス・キーボード・クリップボード共有）に、カーソル連動の低遅延マイク共有を統合した入力デバイス共有ツール。

## 技術スタック

- **言語 / ランタイム**: C# / .NET 10 (LTS)
- **UI**: WPF（`net10.0-windows`、タスクトレイ常駐＋設定画面。UI は薄く保ちロジックを持たせない）
- **テスト**: xUnit（`dotnet test`）
- **対象 OS**: v1 は Windows 10 / 11（同一 LAN、親 PC 1 台 → 子 PC 1 台）。将来の他 OS・複数子 PC・カメラ共有に対応できる抽象化を維持する

## ソリューション構成

- `src/InputDeviceSharing.Protocol` (`net10.0`): パケット定義・バイナリフレーミング・コーデック抽象
- `src/InputDeviceSharing.Transport` (`net10.0`): PSK-ECDH 相互認証・AES-256-GCM による TCP（制御/入力/クリップボード）および UDP（メディア）通信
- `src/InputDeviceSharing.Core` (`net10.0`): フォーカス状態機械・マルチモニター境界計算・AudioRouter・ClipboardSync・OS 抽象インターフェース
- `src/InputDeviceSharing.Platform.Windows` (`net10.0-windows`): Win32 フック / `SendInput` / モニター DPI / クリップボード / WASAPI 音声アダプタ
- `src/InputDeviceSharing.App` (`net10.0-windows`): WPF トレイ常駐 UI・設定永続化・DI 構成
- `tests/*`: 各プロジェクト対応の xUnit テストプロジェクト

## ビルド・テストコマンド

```powershell
dotnet build InputDeviceSharing.sln
dotnet test InputDeviceSharing.sln
```

## 開発の進め方

- 機能追加・変更は原則 **OS 非依存の Protocol / Transport / Core 層を TDD で実装** し、Windows アダプタと UI は薄い結合層として実装する。
- セキュリティ（PSK・セッション鍵・設定ファイル内の秘密情報）をログやリポジトリに出力しない。
- 詳細な設計制約・テスト規約・Windows 低レベル実装の注意点は `.agents/rules/` を参照すること。
