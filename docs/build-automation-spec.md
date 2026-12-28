# ビルド自動化・構築改善 作業仕様書

最終確認: 2026-12-04（develop 6876b29f）

パスの `Assets/`、`Packages/`、`ProjectSettings/` はUnityプロジェクト `unity/` を基準とする。今回の確認はソース照合であり、以下の受入条件の実行済み合格を意味しない。


> 本書はUnityビルド自動化の現行仕様と導入時の設計意図を記載する。Gateway 全体設計は
> [seamless-gateway-design.md](seamless-gateway-design.md) を参照。本番C++ビルドは `server-cpp/` を対象とし、ここで扱うUnityサーバーはUnity検証用経路。
>
> 対象 Unity: **6000.3.21f1**（URP）/ ネットワーク: LiteNetLib 2.1.4（`Assets/Packages/Seamless.LiteNetLib.Bounded.2.1.4-bounded-event-network.2/lib/netstandard2.1/LiteNetLib.dll`）
> ブランチ: `feature/build-automation`（マージ済み）
> 最終更新: 2026-09-06

---

## 実装状況（2026-12-04確認）

**A〜E はすべて実装済み**。ただし **C.4 と E.1 の PowerShell 起動スクリプトだけは作られなかった**。
仕様どおりに `tools/build-server.ps1` を叩こうとしても存在しない。実際の入口は以下:

| 仕様 | 実際 |
|---|---|
| A. asmdef 分割 | 実装済み。`Seamless.Shared` / `Seamless.Server` / `Seamless.Client` / `Seamless.Editor` / `Seamless.Tests.EditMode`（＋後から `Seamless.Editor.Tests`, `Seamless.OfflineDebug.Tests.EditMode`） |
| B. ビルド設定の JSON 化 | 実装済み。`unity/ProjectSettings/SeamlessBuildSettings.json` と `Assets/Editor/Build/BuildSettingsStore.cs` |
| C.1–C.3 CLI 入口 | 実装済み。`Assets/Editor/Build/BuildCli.cs`（`BuildServer` / `BuildClient` / `BuildAll`） |
| C.4 起動スクリプト（`tools/*.ps1`） | **作られていない**。旧ローカルWeb入口も撤去済み。Unity CLIを直接実行する（下記 C.4 参照） |
| D. Addressables ビルド統合 | 実装済み |
| E. テスト基盤 | 実装済み。`Assets/Tests/EditMode/`。ただし `tools/run-tests.ps1` は無く、Unity を直接叩く（下記 E.1 参照） |

以下は元の節・設計意図・受入条件を維持し、現在と異なる記述だけを更新した。導入済み機能を新規に再実装する指示ではない。

---

## 0. 厳守事項（プロジェクト規約）

- **エンコーディング**: 全ソースは UTF-8。既存の日本語コメントを壊さない。BOM の有無を変えない。
  `Assets/_Server/Scripts/Server.cs` の `PollEvents` 付近にある既存 mojibake コメントは**触らない**。
- **フォルダ規約**: `_Server/`=サーバー専用、`_Client/`=クライアント専用、`_Shared/`=共通。新規共通型は `_Shared`。
- **新規コメントも日本語**で、既存コードのスタイル（XML doc コメント `/// <summary>`）に合わせる。
- コミット・適用は現在の依頼と正本規約に従う。今回の文書更新ではgit add／commit／pushを行わない。

---

## 0.1 調査済みの確定事実（前提）

- LiteNetLibの参照は各asmdefの実際のprecompiledReferences／overrideReferencesで確認する。旧「全asmdefで指定不要」の一般化は行わない（未確認: DLL importerの現在値は今回再照合していない）。
- Shared／Clientの現行asmdefは `Unity.InputSystem` を参照する。NetworkEntitySpawnerは役割固有の入力型を直接参照せず、除去方針を受け取る。
- `NetworkEntitySpawner` は `Addressables.InstantiateAsync` を使う → Shared は `Unity.Addressables` / `Unity.ResourceManager` 参照が要る。
- gRPC/Protobufは使用されている。生成コードは `Assets/_Client/Scripts/Protos/AuthGrpc.cs`、`Assets/_Server/Scripts/Protos/ZoneGrpc.cs`、PacketRoundTripTestsにもGoogle.Protobuf参照がある。未使用DLLとして除去しない。
- `Assets/AddressableAssetsData/link.xml` と `ProjectSettings/ScriptableBuildPipeline.json` は**既に Git 追跡済み**。
- 合成IDは実装済み。stateBlobの全契約は（未確認: 本書のビルド範囲を超えるため再照合していない）。`NetworkEntityManager` は現在ゾーン上位8bit＋ローカル下位24bitの合成IDとfreeLocalIdsの再利用を実装する。旧 `nextEntityId++` 説明は無効。本仕様のテストは現存ロジックのみ対象。

---

## A. asmdef 本格分割（タスク1・最優先）

当初のAssembly-CSharp一体構成から分割済み。主要5アセンブリのほかにもEditor/PlayMode/OfflineDebug等のテスト用asmdefがある。

### A.1 作成する asmdef

| アセンブリ名 | 配置（その .asmdef を置くフォルダ） | includePlatforms | references（名前参照） |
|---|---|---|---|
| `Seamless.Shared` | `Assets/_Shared/Scripts/` | （空＝全プラットフォーム） | `Unity.Addressables`, `Unity.ResourceManager`, `Unity.InputSystem`, `Unity.Behavior` |
| `Seamless.Server` | `Assets/_Server/Scripts/` | （空） | `Seamless.Shared`, `Unity.Behavior`, `Unity.Behavior.SerializableGUID` |
| `Seamless.Client` | `Assets/_Client/Scripts/` | （空） | `Seamless.Shared`, `Unity.InputSystem`, `UnityEngine.UI`, `Unity.RenderPipelines.Core.Runtime`, `Unity.RenderPipelines.Universal.Runtime`, `Unity.TextMeshPro`, `SteamAudioUnity` |
| `Seamless.Editor` | `Assets/Editor/` | `Editor` のみ | `Seamless.Shared`, `Seamless.Server`, `Seamless.Client`, `Unity.Addressables.Editor`, `Unity.TextMeshPro`, `Unity.InputSystem`, `Unity.RenderPipelines.Core.Runtime`, `Unity.RenderPipelines.Universal.Runtime` |
| `Seamless.Tests.EditMode` | `Assets/Tests/EditMode/`（新規作成） | `Editor` のみ | `Seamless.Shared`, `Seamless.Server`, `Seamless.Client`, `SteamAudioUnity`, `Unity.Behavior`, `Unity.Behavior.SerializableGUID`, `UnityEngine.TestRunner`, `UnityEditor.TestRunner`, `Unity.Addressables`, `Unity.ResourceManager`, `Unity.Addressables.Editor`, `Unity.InputSystem`, `Unity.RenderPipelines.Universal.Runtime`, `Unity.TextMeshPro` |

- 参照一覧は上記の現行asmdefを正とする。LiteNetLib等のprecompiledReferencesとoverrideReferencesも各JSONに従う。
- 参照は **GUID ではなく名前**（`"Unity.Addressables"` 等）で記述する（asmdef の `"references"` は名前で書ける）。

### A.2 各 asmdef の中身（雛形）

`Seamless.Shared.asmdef`:
```json
{
  "name": "Seamless.Shared",
  "references": [
    "Unity.Addressables",
    "Unity.ResourceManager",
    "Unity.InputSystem",
    "Unity.Behavior"
  ],
  "autoReferenced": true
}
```

`Seamless.Server.asmdef`:
```json
{
  "name": "Seamless.Server",
  "references": [
    "Seamless.Shared",
    "Unity.Behavior",
    "Unity.Behavior.SerializableGUID"
  ],
  "autoReferenced": true
}
```

`Seamless.Client.asmdef`:
```json
{
  "name": "Seamless.Client",
  "references": [
    "Seamless.Shared",
    "Unity.InputSystem",
    "UnityEngine.UI",
    "Unity.RenderPipelines.Core.Runtime",
    "Unity.RenderPipelines.Universal.Runtime",
    "Unity.TextMeshPro",
    "SteamAudioUnity"
  ],
  "autoReferenced": true
}
```

`Seamless.Editor.asmdef`:
```json
{
  "name": "Seamless.Editor",
  "references": [
    "Seamless.Shared",
    "Seamless.Server",
    "Seamless.Client",
    "Unity.Addressables.Editor",
    "Unity.TextMeshPro",
    "Unity.InputSystem",
    "Unity.RenderPipelines.Core.Runtime",
    "Unity.RenderPipelines.Universal.Runtime"
  ],
  "includePlatforms": [
    "Editor"
  ],
  "autoReferenced": true
}
```

`Seamless.Tests.EditMode.asmdef`（A.4 のテストが乗る土台。タスク3で中身を書く）:
```json
{
  "name": "Seamless.Tests.EditMode",
  "references": [
    "Seamless.Shared",
    "Seamless.Server",
    "Seamless.Client",
    "SteamAudioUnity",
    "Unity.Behavior",
    "Unity.Behavior.SerializableGUID",
    "UnityEngine.TestRunner",
    "UnityEditor.TestRunner",
    "Unity.Addressables",
    "Unity.ResourceManager",
    "Unity.Addressables.Editor",
    "Unity.InputSystem",
    "Unity.RenderPipelines.Universal.Runtime",
    "Unity.TextMeshPro"
  ],
  "includePlatforms": [
    "Editor"
  ],
  "overrideReferences": true,
  "precompiledReferences": [
    "nunit.framework.dll",
    "LiteNetLib.dll",
    "Google.Protobuf.dll"
  ],
  "defineConstraints": [
    "UNITY_INCLUDE_TESTS"
  ],
  "autoReferenced": false
}
```

### A.3 導入手順（厳守）

1. 順序は **Shared → Server → Client → Editor → Tests**。各段で Unity にコンパイルさせ、エラーを潰してから次へ。
2. asmdef は Unity Editor 経由で作る（`.meta`/GUID が自動生成される）。手書きする場合は Unity に再インポートさせ `.meta` を生成させる。
3. **分割でコンパイルエラーが出たら、それは既存のレイヤ違反の検出**。例:「`_Client` のコードが `_Server` の型を直接参照」。
   - **安易に相互参照（Client→Server 参照）を足して黙らせない**。
   - 違反箇所（ファイル:行・参照先型）を一覧で報告し、原則「**Client は Server を参照しない / 共通型は Shared へ移す**」で
     解消する修正案を提示してから直す。判断に迷う場合は止めて相談する。
4. `#if UNITY_SERVER` の挙動は asmdef 分割で変わらない（define はアセンブリ跨ぎでも有効）。確認のみ。

### A.3.1 検出された違反と確定解決方針（NetworkEntitySpawner）

以下の表は導入前の違反記録であり、行番号は当時のもの。現在のSharedに同じ違反が存在するという意味ではない。分割で炙り出された違反は `Assets/_Shared/Scripts/NetworkEntitySpawner.cs` の1箇所に集中:

| 行 | 参照先型 | 違反方向 |
|---|---|---|
| 23, 38 | `PlayerController` | Shared → Client |
| 31, 40 | `PlayerMovement` | Shared → Server |
| 97 | `Server`（`Server.Instance`） | Shared → Server |
| 2 | `using NUnit.Framework;` | 本番ファイルにテスト用 using が混入（未使用・分割後コンパイル不能） |

**確定解決方針: 「剥がすコンポーネント方針」を役割層から注入する（依存性注入）**。
Shared は除去の*仕組み*だけ持ち、*どの型を剥がすか*と*サーバー/クライアントの判定*は役割層が持つ。

役割判定は元コードと同じく「**シーンに Server がいるか Client がいるか**」で決める（両アセンブリは
両ビルドに含まれるため `[RuntimeInitializeOnLoadMethod]` では役割を判定できない。`Server`/`Client` の
`Awake` で登録するのが正しい）。

**(1) `NetworkEntitySpawner.cs`（Shared）の導入内容**（実装済み。下記コードは導入時の説明用で、現行は子孫コンポーネントも列挙して除去する）:
- 行2 `using NUnit.Framework;` を**削除**（未使用）。
- 3つの `Type[]` 配列（`ServerStripComponents`/`ClientOwnerStripComponents`/`ClientRemoteStripComponents`）を**削除**。
- `InstantiateAsync` 内の `if (Server.Instance != null) { ... } else { ... }` ブロックを**削除**し、生成成功後に次を呼ぶ:
  ```csharp
  ConfigureSpawnedInstance?.Invoke(obj, isOwner);
  ```
- フックと public ヘルパを追加:
  ```csharp
  /// <summary>
  /// 生成直後のインスタンスに対する役割別の後処理（不要コンポーネント除去など）。
  /// サーバー/クライアントの各役割層が起動時に登録する。Shared は役割固有の型を知らない。
  /// 引数: 生成された GameObject, isOwner（クライアントで自分が操作するエンティティか）。
  /// </summary>
  public static Action<GameObject, bool> ConfigureSpawnedInstance;

  // 型で指定して除去（その型が見えるアセンブリから呼ぶ用）
  public static void StripComponents(GameObject obj, params Type[] componentTypes) { /* 既存実装を public 化 */ }

  // 型名(string)で指定して除去（別アセンブリの型を参照せず剥がす用）。GameObject.GetComponent(string) で解決。
  public static void StripComponents(GameObject obj, params string[] componentTypeNames)
  {
      foreach (var name in componentTypeNames)
      {
          var c = obj.GetComponent(name);
          if (c != null) UnityEngine.Object.Destroy(c);
      }
  }
  ```

**(2) サーバー側ポリシー** — 新規 `Assets/_Server/Scripts/ServerEntityStripPolicy.cs`:
- `public static void Install()` で `NetworkEntitySpawner.ConfigureSpawnedInstance` に登録。
- サーバーは描画系を **型で**剥がす（`typeof(MeshFilter)`, `Renderer`, `Animator`, `AudioSource`,
  `AudioListener`, `ParticleSystem`, `Light` — UnityEngine 標準型で Server から見える）。
- `PlayerController`（Client型）/ `PlayerInput`（InputSystem型）は **型名(string)** で剥がす
  （Server に Client/InputSystem 参照を足さないため）: `StripComponents(obj, "PlayerController", "PlayerInput")`。
- `isOwner` はサーバーでは無視。
- `Server.Awake()` の末尾（既存 mojibake コメント行には触れない）で `ServerEntityStripPolicy.Install()` を呼ぶ。

**(3) クライアント側ポリシー** — 新規 `Assets/_Client/Scripts/ClientEntityStripPolicy.cs`:
- `public static void Install()` で登録。
- owner／remote共通: 現在のPlayerMovementは `Assets/_Shared/Scripts/Player/PlayerMovement.cs`。生成直後に取得し `enabled=false` とする。旧Server型を型名で剥がす方式ではない。
- remote: `PlayerController`／`PlayerInput` を型で剥がす。ownerは入力を有効化し、キーボード・マウスまたはモバイルの仮想Gamepadを明示的に割り当てる。
- `Client.Awake()` の末尾で `ClientEntityStripPolicy.Install()` を呼ぶ。

> 導入時の目的は役割ごとの除去方針を維持することだった。現行のPlayerMovement無効化と入力割り当ては上記実装に従う。役割判定が「`Server.Instance` の有無」から
> 「どちらの役割が `Install()` を呼んだか＝シーン構成」に変わるが、シーンは元々サーバー/クライアントで別なので等価。
> どちらも未登録のシーンでは何も剥がさない（フォールバック安全）。

### A.4 完了条件

- Unity Editor でコンパイルエラー 0。
- 主要5つのasmdefと各 `.meta` が存在し、現行参照が解決する。
- `Seamless.Client` から `Seamless.Server` の型が**見えない**（参照していない）こと。

---

## B. ビルド設定の JSON 化（タスク2・EditorPrefs 廃止）

`Assets/Editor/Build/BuildSettingsStore.cs` でJSON保存へ移行済み。GUIとCLIが同じ設定読み書きを通り、旧EditorPrefsには依存しない。

### B.1 保存先とスキーマ

- ファイル: **`ProjectSettings/SeamlessBuildSettings.json`**（ローカル保存値と既定値を区別する）。
- スキーマ（`JsonUtility` でラウンドトリップできる形。既存 `BuildSettings` struct と `SceneList` をベースに）:

```jsonc
{
  "outputRoot": "Builds",
  "developmentBuild": false,
  "cleanBeforeBuild": false,
  "selectedTarget": 0,                 // 0=Client, 1=Server（既存 BuildTargetKind と一致）
  "clientScenes": { "paths": ["Assets/_Client/Scenes/AdventureTrailWorld.unity"], "enabled": [true] },
  "serverScenes": { "paths": ["Assets/_Server/Scenes/AdventureTrailVillage.unity"], "enabled": [true] },
  "streamedClientScenes": []
}
```

### B.2 読み書きの設計と実装

- `BuildScript.cs` の `LoadSettings`/`SaveSettings`（固定行番号ではなくメソッド名で参照）、および入れ子クラス
  `BuildSettings.Load`、`SceneList.Load`/`Save` の **読み書き先を EditorPrefs → 上記 JSON ファイル**に差し替える。
- 設定の読み書きは新しい static ヘルパ（例 `BuildSettingsStore`）に集約し、**GUI(BuildScript) と CLI(BuildCli) が同じコードを通る**ようにする。
- EditorWindow の UI・操作感は変更しない（保存ボタン等そのまま）。
- 移行は「JSON が無ければデフォルト値で新規作成」でよい（旧 EditorPrefs からの自動移行は不要）。
- JSON 読み込み失敗時は警告ログ＋デフォルトにフォールバック（既存 `SceneList.Load` の try/catch と同じ堅牢性を保つ）。

---

## C. CLI ビルド入口（タスク2・batchmode 対応）

`-batchmode -executeMethod` で叩けるビルド入口を作り、GUI 無しでビルドできるようにする。

### C.1 ビルドコアの分離（実装済みの設計意図）

- 導入前はBuildClient/BuildServerがEditorWindowのinstanceフィールドに依存していた。現在はstaticコアが設定とシーン配列を受け取る。
- これらを **B の JSON 設定（`BuildSettingsStore`）からシーン配列を取得**する形に変え、EditorWindow 非依存の static コアにする。
- GUI（`BuildScript`）はそのコアを呼ぶだけにする（重複ロジックを残さない）。

### C.2 CLI 入口

- 新規 `Assets/Editor/Build/BuildCli.cs`（`Seamless.Editor` asmdef 内、`#if UNITY_EDITOR` で囲む、static クラス）。
- 公開 static メソッド（引数なし。`-executeMethod` から呼ばれる）:
  - `BuildCli.BuildServer` — サーバー（Dedicated Server / `StandaloneBuildSubtarget.Server`）をビルド。
  - `BuildCli.BuildClient` — クライアントをビルド。
  - `BuildCli.BuildAll` — クライアント→サーバーの順に両方ビルド。
- いずれも JSON 設定を読んでビルドコアを呼ぶ。

### C.3 batchmode 安全化（終了コード規約）

- 既存の `EditorUtility.DisplayDialog(...)` 呼び出しは、**`Application.isBatchMode` の時はダイアログを出さず**
  `Debug.LogError(...)` に置き換える（batchmode でダイアログは表示できず固まる/無視される）。
- **終了コード規約**:
  - ビルド成功 → 正常終了（`-quit` に任せる。明示するなら `EditorApplication.Exit(0)`）。
  - ビルド失敗・シーン未設定・例外 → `Debug.LogError` 後に **`EditorApplication.Exit(1)`**（CI が失敗検知できるよう非0）。
- GUI 経由（`Application.isBatchMode == false`）の挙動は現状維持（ダイアログ表示）。

### C.4 起動の入口（Unity CLI直接実行）

ローカルWebコントロールパネルによるUnityビルド・起動機能は撤去済み（2026-11-17, `0c30b4a8`）。現行 `tools/control-panel/server.js` はk3s／i3のリモート管理を扱う。旧 `control-panel.cmd` やUnity実行ファイルの固定既定値は使わない。

環境変数 `UNITY_EXE` に対象Editorの絶対パスを設定し、Unityプロジェクトを指定する。batchmodeは起動後にtargetを切り替えられないため、起動時にtargetとsubtargetを明示する。

```powershell
& $env:UNITY_EXE -batchmode -quit -projectPath P:\UnityProjects\SeamlessMMO\unity `
    -buildTarget StandaloneWindows64 -standaloneBuildSubtarget Server `
    -executeMethod BuildCli.BuildServer -logFile Logs/build-server.log
```

Playerはsubtarget PlayerとBuildCli.BuildClient。LinuxはStandaloneLinux64／ServerとBuildCli.BuildLinuxServer。Androidは `-buildTarget Android -executeMethod BuildCli.BuildAndroidClient`。Development用入口はBuildDevelopmentClient／BuildDevelopmentServer。VS00専用入口はBuildVs00Harnessで `-vs00OutputRoot` が必須。GenerateLinkXmlも公開される。

既存Editorが同じプロジェクトを開いている場合は競合を避ける。終了コードはBuildCliの成功0／失敗1で判定し、ログと生成物の存在も確認する。CLI実行だけで本番C++サーバーへの適用を行ったとは扱わない。

---



## D. Addressables ビルド統合（タスク2）

プレイヤービルド時に Addressables コンテンツが古い/欠落する事故を防ぐ。

- C で整理したビルドコア内、**`BuildPipeline.BuildPlayer` の直前**で Addressables コンテンツを明示ビルドする:

```csharp
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Settings;
// ...
AddressableAssetSettings.BuildPlayerContent(out AddressablesPlayerBuildResult result);
if (!string.IsNullOrEmpty(result.Error))
{
    // 失敗扱い: batchmode は LogError + Exit(1)、GUI はダイアログ（C.3 と同じ分岐ヘルパを使う）
    return false;
}
```

- `AddressableAssetSettings.asset` の `m_BuildAddressablesWithPlayerBuild` は **0 のまま据え置き**
  （明示ビルドするので二重ビルドを避ける）。
- 任意: ビルド設定 UI に「Addressables も併せてビルド」トグルを足してもよいが、**既定 ON** とする。
- 通常StandaloneではPlayer subtargetの場合に実行する。Dedicated Server側に無条件では実行しない。AndroidおよびAdminWorldには明示呼び出しがある。

---

## E. テスト基盤（タスク3・EditMode）

設定 §7/§9 のような純ロジックを将来テストファーストで書ける土台を用意し、まず**現存ロジック**の回帰テストを置く。

### E.1 配置と asmdef

- フォルダ: `Assets/Tests/EditMode/`。asmdef は A.2 の `Seamless.Tests.EditMode.asmdef`。
- 実行方法。`tools/run-tests.ps1` は**作られなかった**ので、Unity を直接叩く:
  ```powershell
  & $env:UNITY_EXE -batchmode -nographics -projectPath P:\UnityProjects\SeamlessMMO\unity `
      -runTests -testPlatform EditMode -testResults results.xml -logFile run.log
  ```
  （`-runTests` 使用時は `-quit` を付けない。Unity 公式仕様。）
  Editor を開いたままだと `unity/` がロックされるので、その場合は ParrelSync クローンを使う。
  所要の旧目安は5〜10分（未確認: 現行テスト数での時間は未測定）。

### E.2 書くテスト（現存ロジックのみ）

**(1) パケット往復テスト** — `PacketRoundTripTests.cs`
- 対象: 実装済みパケット（`NetworkPackets.Movement` の `MoveInputPacket`/`MoveUpdatePacket`、`NetworkPackets.Auth` の
  `LoginRequestPacket`、`NetworkPackets.Entity` のスポーン系）。実在する型・フィールドはコードで確認すること。
- 方法: `NetPacketProcessor` を1つ作り、受信側の購読を設定し、
  `processor.Write(writer, packet)` → 別 reader で `processor.SubscribeReusable<T>(handler)` ＋ `ReadAllPackets` の往復で
  全フィールドが一致することを検証（`Assert.AreEqual`）。float は許容誤差付きで比較。
- 目的: パケットにフィールドを足した/順序を変えた時の回帰検知。

**(2) NetworkEntityManager テスト** — `NetworkEntityManagerTests.cs`
- 対象: `SpawnEntityOnServer`（空きIDの再利用を含む合成ID採番）/ `RegisterEntity` / `GetEntity` / `RemoveEntity`。
- **static 状態の持ち越し問題に対処**: `NetworkEntityManager` は `entities`/`nextLocalId`/`freeLocalIds`/`serverZoneId` がstatic。
  現行 `NetworkEntityManagerTests.cs` はAllocatorStateScopeで状態を隔離し、単調増加と非連続free ID再利用を検査する。以下は追加テスト設計時の選択肢として保持する:
  - (a) ID を**相対比較**（`id2 == id1 + 1`）し、絶対値に依存しないテストにする。登録/取得/削除は
    テスト内でユニークな ID を使い、`GetEntity` の有無で検証する。← 推奨（プロダクション無改変）。
  - (b) どうしても必要なら `internal static void ResetForTests()` を足し `[InternalsVisibleTo("Seamless.Tests.EditMode")]` で公開。
- `RemoveEntity` は内部で `NetworkEntitySpawner.Release(obj)` を呼ぶ。**Addressables で生成していない素の GameObject**を渡すと
  Release が例外/警告を出す可能性があるため、Release が絡む経路の検証は慎重に（必要なら GetEntity==null の確認に留める）。
  GameObject は `[TearDown]` で `Object.DestroyImmediate` し、テストシーンを汚さない。

### E.3 完了条件

- 上記の `-runTests` 実行で EditMode テストが全 pass し、結果 XML が生成される。
- プロダクションコードの変更は最小（理想は 0、必要時のみ E.2(b)）。

---

## 受け入れ確認（全タスク共通）

1. Unity Editor コンパイルエラー 0。
2. `-executeMethod BuildCli.BuildServer`（target/subtargetを明示して直接実行）でヘッドレスの
   サーバー実行体が生成され、終了コード 0。シーン未設定など失敗時に終了コード 非0。
3. クライアントビルドログに `BuildPlayerContent` 実行が出る。
4. `-runTests -testPlatform EditMode` で全テスト pass、結果 XML 生成。
5. `ProjectSettings/SeamlessBuildSettings.json` に設定が保存され、EditorPrefsに依存しない。欠落時のmanifest既定値も検査する。
6. 触ったソースのエンコーディング（UTF-8）・日本語コメントが不変。

## 追加された既定シーン・セル分割と確認範囲

`unity/Assets/Editor/Build/BuildSettingsStore.cs` が `ProjectSettings/SeamlessBuildSettings.json` を読み書きする。JSONは存在しない場合に既定値を作成し、不正な読み込みは警告して既定値へ戻る。ローカルJSONの保存値を、リポジトリ共通の固定シーン一覧とみなさない。

設定は `outputRoot`（既定Builds）、`developmentBuild`、`cleanBeforeBuild`、`selectedTarget`、`clientScenes`／`serverScenes`（pathsとenabled）、`streamedClientScenes`。新規既定値にはAdventureTrailのmanifestに加えStartScene、LoginScene、StarterTownを含む。既存JSONでstreamedClientScenesが欠ける場合は空のまま。指定したクライアントworldのセル分割は `BuildScript.cs` に統合されている。

主要asmdefは `Assets/_Shared/Scripts/Seamless.Shared.asmdef`、`Assets/_Client/Scripts/Seamless.Client.asmdef`、`Assets/_Server/Scripts/Seamless.Server.asmdef`、`Assets/Editor/Seamless.Editor.asmdef`、`Assets/Tests/EditMode/Seamless.Tests.EditMode.asmdef`。役割別の除去ポリシーは `ClientEntityStripPolicy.cs`／`ServerEntityStripPolicy.cs` が実在する。旧文書の「新規作成」指示ではない。


今回のコンパイル、EditMode、Addressables生成、各Playerビルドは未実行。受入条件は要求であり現在の合格記録ではない。
