---
trigger: always_on
description: input-device-sharing のコーディング規約・テスト方針・検証ルール
---

# コーディング・テスト規約

## 1. C# / .NET 規約

- `Nullable` を有効化し、null 参照警告を放置しない。
- バイナリシリアライズや音声バッファ処理などホットパスでは、不要なヒープ割り当てを避け `Span<byte>` / `ReadOnlySpan<byte>` / `ArrayPool<byte>` を活用する。
- 非同期処理は `CancellationToken` を必ず伝播させ、終了時のリソースリーク（ソケット・フック・WASAPI ストリーム）を残さない。

## 2. テスト方針

- `Protocol` / `Transport` / `Core` のすべての機能追加・バグ修正は、**xUnit の自動テスト**を伴わせること。
- モックフレームワークに過度に依存せず、シンプルで意図の明確な手書き Fake（例：`FakeInputCapture`, `FakeMediaSink`, `InMemoryTransport`）を優先する。
- テストすべき必須観点：
  - 暗号化・認証：PSK 一致、不一致拒否、改ざん検知、リプレイ拒否
  - ルーティング：マルチモニター境界遷移、緊急復帰、Heartbeat タイムアウト復帰、押下キー全解放
  - 音声ルーティング：`FollowCursor` / `PinToHost` / `PinToClient` 切替、非アクティブ時無音出力、パケット欠損補間
  - クリップボード：ループ防止ハッシュ判定、上限超過スキップ

## 3. 完了前チェック

- コミットやマイルストーン完了報告の前に、必ず `dotnet build InputDeviceSharing.sln` と `dotnet test InputDeviceSharing.sln` がエラー 0 で通ることを確認する。
- Windows 低レベル機能（フック・音声・クリップボード・UI）を変更した際は、実機 2 台 LAN 環境での E2E チェック観点も合わせて提示する。
