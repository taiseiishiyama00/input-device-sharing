---
trigger: always_on
description: input-device-sharing のレイヤー依存・拡張性・ロックアウト防止安全要件
---

# アーキテクチャと安全設計ルール

## 1. レイヤー依存の厳守

- `Protocol` / `Transport` / `Core` は **`net10.0`（OS 非依存）** とし、`System.Windows`・Win32 P/Invoke・NAudio・WPF を一切参照してはならない。
- 依存方向は一方向のみ：
  - `Protocol` ← `Transport` ← `Core` ← `Platform.Windows` ← `App`
  - `Platform.Windows` は `Core` の抽象インターフェース（`IInputCapture`, `IInputInjector`, `IDisplayTopologyProvider`, `IClipboardProvider`, `IMediaSource`, `IMediaSink`）を実装する。
- `App`（WPF）にビジネスロジック・状態遷移・プロトコル処理を書かない。

## 2. 将来拡張のための不変条件

- **複数 PC 対応**：プロトコルおよび `Core` の状態機械は常に `PeerId` を扱い、1 台固定のハードコードをしない。
- **カメラ・コーデック拡張**：メディアフレームは `MediaFrameHeader(StreamId, MediaKind, CodecId, SeqNo, TimestampUs, Flags)` の汎用エンベロープを使い、コーデックは `IMediaCodec`、仮想出力先は `IMediaSink` で差し替え可能にする。
- **セキュリティ**：すべてのネットワーク通信は PSK-ECDH 相互認証と AES-256-GCM 暗号化を通す。平文フォールバックを作らない。PSK やセッション鍵をログに出力しない。

## 3. 操作不能（ロックアウト）防止の必須要件

低レベル入力フックで親 PC の入力を抑止するため、以下を常に満たすこと：

1. **緊急復帰ホットキー**（既定 `Ctrl+Alt+Home`）：フック最上位でローカル判定し、通信状態に関わらず即座に `LocalActive` へ復帰する。
2. **Heartbeat タイムアウト自動復帰**：1 秒間隔で監視し、3 秒応答がなければ切断とみなして即座にローカル入力抑止を解除する。
3. **押下中キーの完全解放**：フォーカス離脱・切断・例外終了時に、子 PC 側で押下中の全キーへ `KeyUp` を注入する。
4. **例外時フェイルセーフ**：フック層およびルーター層で未処理例外が起きた場合、必ずフックを解除して親 PC の操作を回復させる。
