using System;
using System.Collections.Generic;
using System.Globalization;
using Seamless.Admin;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;

public sealed class AdminConsolePresenter : MonoBehaviour
{
    [Serializable] private sealed class WorldList { public AdminWorldMetadataDto[] Items; }
    [Serializable] private sealed class DeleteRequest { public string ObjectId; }
    private AdminClientSystem _system;
    private Canvas _canvas;
    private TextMeshProUGUI _status, _zoneLabel, _objectLabel, _catalogLabel, _saveLabel, _modeLabel;
    private TextMeshProUGUI _kindLabel, _persistenceLabel, _scopeLabel, _targetLabel;
    private readonly List<GameObject> _pages = new();
    private readonly Dictionary<string, TMP_InputField> _fields = new();
    private AdminZoneDto[] _zones = Array.Empty<AdminZoneDto>();
    private AdminWorldPlacementDto[] _objects = Array.Empty<AdminWorldPlacementDto>();
    private AdminWorldMetadataDto[] _saves = Array.Empty<AdminWorldMetadataDto>();
    private readonly List<(string Label, string Prefab, string Enemy)> _catalog = new();
    private int _zoneIndex, _objectIndex, _catalogIndex, _saveIndex, _kindIndex, _scopeIndex;
    private bool _visible, _persistent = true;
    private string _jobId = string.Empty;
    private AdminBuildTarget _buildTarget;
    private AdminPlacementPreview _preview;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Bootstrap()
    {
        Client client = FindFirstObjectByType<Client>();
        if (client != null && client.GetComponent<AdminConsolePresenter>() == null) client.gameObject.AddComponent<AdminConsolePresenter>();
    }

    private void Start()
    {
        _system = GetComponent<AdminClientSystem>() ?? gameObject.AddComponent<AdminClientSystem>();
        _system.OperationCompleted += OnOperationCompleted;
        _system.AuthorizationChanged += OnAuthorizationChanged;
        _catalog.Add(("立方体", "Admin/Builtin/Cube", ""));
        _catalog.Add(("球", "Admin/Builtin/Sphere", ""));
        _catalog.Add(("円柱", "Admin/Builtin/Cylinder", ""));
        AdminEnemyCatalog enemies = Resources.Load<AdminEnemyCatalog>(AdminEnemyCatalog.ResourcePath);
        if (enemies != null) foreach (EnemyDefinition enemy in enemies.Definitions)
            if (enemy != null) _catalog.Add((enemy.DisplayName + " / " + enemy.EnemyId, enemy.PrefabKey, enemy.EnemyId));
        BuildUi(); SetVisible(false); _system.RequestCapabilities();
    }

    private void OnDestroy()
    {
        if (_system != null) { _system.OperationCompleted -= OnOperationCompleted; _system.AuthorizationChanged -= OnAuthorizationChanged; }
        HudInputGate.SetPointerRequired("AdminConsole", false); HudInputGate.IsComposingText = false;
    }

    private void Update()
    {
        if (Keyboard.current == null) return;
        if (Keyboard.current.f10Key.wasPressedThisFrame && !HudInputGate.IsComposingText) SetVisible(!_visible);
        if (_visible && Keyboard.current.escapeKey.wasPressedThisFrame) SetVisible(false);
        if (_modeLabel != null && _system != null) _modeLabel.text = "管理ワールド  ·  編集版 " + _system.WorldRevision + "  ·  F10で開閉";
        if (_preview != null && _preview.IsActive && !_system.IsAuthorized) _preview.Cancel();
    }

    private void SetVisible(bool visible)
    {
        _visible = visible && _system != null && _system.IsAuthorized;
        if (_canvas != null) _canvas.enabled = _visible;
        HudInputGate.SetPointerRequired("AdminConsole", _visible);
        if (!_visible) { HudInputGate.IsComposingText = false; EventSystem.current?.SetSelectedGameObject(null); }
    }

    private void OnAuthorizationChanged(bool allowed)
    {
        if (!allowed) { SetVisible(false); SetFreeCamera(false); _preview?.Cancel(); return; }
        _system.Send(AdminOperation.ListZones, "{}"); Message("管理権限を確認しました。接続先を選択してください。");
    }

    private void OnOperationCompleted(AdminOperation operation, AdminResultPacket result)
    {
        if (!result.Succeeded)
        {
            Message("実行できません: " + result.ErrorCode + "  " + result.Message);
            if (result.ErrorCode == "RevisionConflict") Send(AdminOperation.GetSnapshot, "{}");
            return;
        }
        try
        {
            if (operation == AdminOperation.ListZones)
            {
                _zones = JsonUtility.FromJson<AdminZoneListDto>(result.PayloadJson).Zones ?? Array.Empty<AdminZoneDto>();
                int current = GetComponent<Client>().CurrentZoneId;
                int selected = Array.FindIndex(_zones, zone => zone.ZoneInstanceId == _system.SelectedZoneInstanceId);
                _zoneIndex = selected >= 0 ? selected : Math.Max(0, Array.FindIndex(_zones, zone => zone.ZoneId == current));
                RedrawZone(); Send(AdminOperation.GetSnapshot, "{}");
            }
            else if (operation == AdminOperation.GetSnapshot)
            {
                _objects = JsonUtility.FromJson<AdminWorldDocumentDto>(result.PayloadJson)?.Placements ?? Array.Empty<AdminWorldPlacementDto>();
                _objectIndex = Mathf.Clamp(_objectIndex, 0, Math.Max(0, _objects.Length - 1)); RedrawObject(false);
            }
            else if (operation == AdminOperation.ListWorlds)
            {
                _saves = JsonUtility.FromJson<WorldList>("{\"Items\":" + result.PayloadJson + "}").Items ?? Array.Empty<AdminWorldMetadataDto>();
                _saveIndex = Mathf.Clamp(_saveIndex, 0, Math.Max(0, _saves.Length - 1)); RedrawSave(false);
            }
            else if (operation == AdminOperation.BuildWorld)
            {
                _jobId = JsonUtility.FromJson<AdminBuildJobSummaryDto>(result.PayloadJson).JobId;
                Message("ビルドを受け付けました。ジョブ " + _jobId + "。「進捗を確認」で結果を取得できます。"); return;
            }
            else if (operation == AdminOperation.BuildStatus)
            {
                var status = JsonUtility.FromJson<AdminBuildJobStatusDto>(result.PayloadJson);
                Message(status.State + "  " + status.Message + "\n" + status.ArtifactPath); return;
            }
            else if (operation == AdminOperation.SaveWorld)
            {
                _fields["SaveId"].text = JsonUtility.FromJson<AdminWorldDocumentDto>(result.PayloadJson).SaveId;
                _system.Send(AdminOperation.ListWorlds, "{}"); Send(AdminOperation.GetSnapshot, "{}");
            }
            else if (operation == AdminOperation.TransferPlayer)
            {
                _system.Send(AdminOperation.ListZones, "{}");
                Message("移動を要求しました。接続先の情報を更新しています。"); return;
            }
            else if (operation == AdminOperation.UpdateWorldObject || operation == AdminOperation.SpawnNpc || operation == AdminOperation.DeleteWorldObject || operation == AdminOperation.UpdateEnemyTuning || operation == AdminOperation.LoadWorld)
                Send(AdminOperation.GetSnapshot, "{}");
            Message("完了: " + operation + "  " + result.Message);
        }
        catch (Exception exception) { Message("応答を表示できません: " + exception.GetType().Name); }
    }

    private void BuildUi()
    {
        if (EventSystem.current == null) new GameObject("AdminEventSystem", typeof(EventSystem), typeof(UnityEngine.InputSystem.UI.InputSystemUIInputModule));
        GameObject root = new("AdminConsoleCanvas", typeof(RectTransform), typeof(Canvas), typeof(UnityEngine.UI.CanvasScaler), typeof(UnityEngine.UI.GraphicRaycaster));
        root.transform.SetParent(transform, false); _canvas = root.GetComponent<Canvas>(); _canvas.renderMode = RenderMode.ScreenSpaceOverlay; _canvas.sortingOrder = 150;
        var scaler = root.GetComponent<UnityEngine.UI.CanvasScaler>(); scaler.uiScaleMode = UnityEngine.UI.CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(1920, 1080); scaler.screenMatchMode = UnityEngine.UI.CanvasScaler.ScreenMatchMode.Expand;
        RectTransform panel = Container(root.transform, "AdminPanel", new Color(0.025f, 0.04f, 0.065f, 0.98f));
        panel.anchorMin = panel.anchorMax = panel.pivot = new Vector2(0.5f, 0.5f); panel.sizeDelta = new Vector2(1440, 980);
        var vertical = panel.gameObject.AddComponent<UnityEngine.UI.VerticalLayoutGroup>();
        vertical.padding = new RectOffset(28, 28, 24, 24); vertical.spacing = 12; vertical.childControlHeight = true; vertical.childForceExpandHeight = false; vertical.childControlWidth = true;
        Label(panel, "ADMIN  /  ワールド管理", 28, 60); _modeLabel = Label(panel, "管理ワールド", 18, 32);
        RectTransform tabs = Row(panel, 44);
        string[] titles = { "サーバー移動", "配置・NPC召喚", "Enemy数値", "保存・ビルド" };
        for (int i = 0; i < titles.Length; i++) { int page = i; Button(tabs, titles[i], () => ShowPage(page)); }
        for (int i = 0; i < titles.Length; i++)
        {
            RectTransform page = Container(panel, "Page" + i, Color.clear); Size(page, 596);
            var layout = page.gameObject.AddComponent<UnityEngine.UI.VerticalLayoutGroup>(); layout.spacing = 10;
            layout.childControlWidth = layout.childControlHeight = true; layout.childForceExpandHeight = false; _pages.Add(page.gameObject);
        }
        BuildZonePage(_pages[0].transform); BuildPlacementPage(_pages[1].transform); BuildEnemyPage(_pages[2].transform); BuildSavePage(_pages[3].transform);
        _status = Label(panel, "ログイン後、管理者権限を確認します。", 18, 84);
        RectTransform footer = Row(panel, 44);
        Button(footer, "観察・自由カメラ", () => { SetFreeCamera(true); SetVisible(false); });
        Button(footer, "プレイ確認に戻る", () => { SetFreeCamera(false); SetVisible(false); }); Button(footer, "閉じる", () => SetVisible(false));
        ShowPage(0); RedrawCatalog(); RedrawObject(false); RedrawSave(false);
    }

    private void BuildZonePage(Transform page)
    {
        Label(page, "稼働中のサーバーを選択", 24, 40); Label(page, "接続先インスタンスと移動先座標を選択します。", 18, 34);
        _zoneLabel = Label(page, "一覧を取得してください", 22, 100);
        RectTransform actions = Row(page, 42);
        Button(actions, "前のサーバー", () => { Cycle(ref _zoneIndex, -1, _zones.Length); RedrawZone(); Send(AdminOperation.GetSnapshot, "{}"); });
        Button(actions, "次のサーバー", () => { Cycle(ref _zoneIndex, 1, _zones.Length); RedrawZone(); Send(AdminOperation.GetSnapshot, "{}"); });
        Button(actions, "一覧更新", () => _system.Send(AdminOperation.ListZones, "{}"));
        Inputs(page, ("SpawnX", "移動先 X", "0"), ("SpawnY", "Y", "3"), ("SpawnZ", "Z", "0"));
        Button(Row(page, 44), "このサーバーへ移動", () => Safe(() => Send(AdminOperation.TransferPlayer, JsonUtility.ToJson(new AdminTransferPlayerRequest { SpawnX = Number("SpawnX"), SpawnY = Number("SpawnY"), SpawnZ = Number("SpawnZ") }))));
        Label(page, "自由カメラ: WASD移動 / Q・E上下 / 右ドラッグ視点 / ホイール速度 / F10で管理画面", 18, 64);
    }

    private void BuildPlacementPage(Transform page)
    {
        _catalogLabel = Label(page, "カタログ", 22, 36); RectTransform catalog = Row(page, 38);
        Button(catalog, "前の素材", () => { Cycle(ref _catalogIndex, -1, _catalog.Count); RedrawCatalog(); });
        Button(catalog, "次の素材", () => { Cycle(ref _catalogIndex, 1, _catalog.Count); RedrawCatalog(); });
        Button(catalog, "新規ID", () => _fields["ObjectId"].text = Guid.NewGuid().ToString("N"));
        _objectLabel = Label(page, "配置一覧", 18, 38); RectTransform selection = Row(page, 38);
        Button(selection, "前の配置", () => { Cycle(ref _objectIndex, -1, _objects.Length); RedrawObject(true); });
        Button(selection, "次の配置", () => { Cycle(ref _objectIndex, 1, _objects.Length); RedrawObject(true); });
        Button(selection, "配置一覧更新", () => Send(AdminOperation.GetSnapshot, "{}"));
        Button(selection, "選択へフォーカス", () => Safe(FocusSelection));
        Inputs(page, ("ObjectId", "配置ID", Guid.NewGuid().ToString("N")));
        Inputs(page, ("X", "位置 X", "0"), ("Y", "Y", "1"), ("Z", "Z", "0"));
        Inputs(page, ("RX", "回転 X", "0"), ("RY", "Y", "0"), ("RZ", "Z", "0"));
        Inputs(page, ("SX", "サイズ X", "1"), ("SY", "Y", "1"), ("SZ", "Z", "1"));
        RectTransform mode = Row(page, 38);
        _kindLabel = Button(mode, "単体配置", () => { _kindIndex = (_kindIndex + 1) % 2; _kindLabel.text = _kindIndex == 0 ? "単体配置" : "スポナー配置"; }).GetComponentInChildren<TextMeshProUGUI>();
        _persistenceLabel = Button(mode, "配置を保存（単体NPCは一時）", () => { _persistent = !_persistent; _persistenceLabel.text = _persistent ? "配置を保存（単体NPCは一時）" : "一時配置・召喚"; }).GetComponentInChildren<TextMeshProUGUI>();
        Inputs(page, ("MaxAlive", "スポナー最大数", "3"), ("Radius", "スポーン半径", "5"));
        RectTransform actions = Row(page, 44);
        Button(actions, "プレビュー・地面配置", () => Safe(BeginPreview)); Button(actions, "配置 / 更新", () => Safe(() => Place(ReadPlacement())));
        Button(actions, "複製", () => Safe(() => { _fields["ObjectId"].text = Guid.NewGuid().ToString("N"); Place(ReadPlacement()); }));
        Button(actions, "削除", () => Send(AdminOperation.DeleteWorldObject, JsonUtility.ToJson(new DeleteRequest { ObjectId = Text("ObjectId") })));
    }

    private void BuildEnemyPage(Transform page)
    {
        Label(page, "選択したEnemyの数値を調整", 24, 40); Label(page, "配置タブでEnemy素材と対象配置を選んでください。数値は絶対値です。", 18, 38);
        _scopeLabel = Button(Row(page, 40), "対象: この個体", () => { _scopeIndex = (_scopeIndex + 1) % 3; _scopeLabel.text = "対象: " + new[] { "この個体", "このスポナー", "同じ種類" }[_scopeIndex]; }).GetComponentInChildren<TextMeshProUGUI>();
        Inputs(page, ("HP", "最大HP", "100"), ("Damage", "攻撃力", "10")); Inputs(page, ("Speed", "移動速度", "3"), ("Detection", "索敵距離", "15"));
        Inputs(page, ("Cooldown", "攻撃間隔 秒", "1.5"), ("Reward", "経験値", "10")); Inputs(page, ("Respawn", "再出現 秒", "15"));
        Button(Row(page, 44), "調整を適用", () => Safe(() =>
        {
            var item = _catalog[_catalogIndex]; if (string.IsNullOrEmpty(item.Enemy)) throw new InvalidOperationException("配置タブでEnemyを選択してください。");
            Send(AdminOperation.UpdateEnemyTuning, JsonUtility.ToJson(new AdminEnemyTuningOverrideDto
            {
                Scope = new[] { "Entity", "Spawner", "Type" }[_scopeIndex], TargetId = Text("ObjectId"), EnemyDefinitionId = item.Enemy,
                MaxHealth = Number("HP"), AttackDamage = Number("Damage"), MoveSpeed = Number("Speed"), DetectionRadius = Number("Detection"),
                AttackCooldownSec = Number("Cooldown"), ExperienceReward = Integer("Reward"), RespawnDelaySec = Number("Respawn"),
            }));
        }));
    }

    private void BuildSavePage(Transform page)
    {
        Label(page, "ワールドの保存・復元・ビルド", 24, 40); Inputs(page, ("WorldId", "ワールドID", "default")); Inputs(page, ("SaveId", "保存版ID（空欄は最新）", ""));
        _saveLabel = Label(page, "保存一覧を取得してください", 18, 72); RectTransform list = Row(page, 40);
        Button(list, "保存一覧更新", () => _system.Send(AdminOperation.ListWorlds, "{}"));
        Button(list, "前の保存", () => { Cycle(ref _saveIndex, -1, _saves.Length); RedrawSave(true); });
        Button(list, "次の保存", () => { Cycle(ref _saveIndex, 1, _saves.Length); RedrawSave(true); });
        RectTransform operations = Row(page, 44);
        Button(operations, "現在のワールドを保存", () => Send(AdminOperation.SaveWorld, JsonUtility.ToJson(new AdminWorldSaveRequest { WorldId = Text("WorldId") })));
        Button(operations, "選択した版を復元", () => Send(AdminOperation.LoadWorld, JsonUtility.ToJson(new AdminWorldLoadRequest { WorldId = Text("WorldId"), SaveId = Text("SaveId") })));
        _targetLabel = Button(Row(page, 40), "サーバー: Windows", () => { _buildTarget = _buildTarget == AdminBuildTarget.Windows ? AdminBuildTarget.Linux : AdminBuildTarget.Windows; _targetLabel.text = "サーバー: " + _buildTarget; }).GetComponentInChildren<TextMeshProUGUI>();
        RectTransform build = Row(page, 44);
        Button(build, "選択した保存版をビルド", () => _system.Send(AdminOperation.BuildWorld, JsonUtility.ToJson(new AdminBuildWorldRequest { WorldId = Text("WorldId"), SaveId = Text("SaveId"), Target = _buildTarget })));
        Button(build, "進捗を確認", () => { if (_jobId.Length > 0) _system.Send(AdminOperation.BuildStatus, JsonUtility.ToJson(new AdminBuildStatusRequest { JobId = _jobId })); else Message("この画面からビルドを開始してください。"); });
        Label(page, "保存対象は配置・スポナー・Enemy設定です。一時召喚とプレイヤー進行は含みません。\nビルドはworkerで実行されます。完了しても稼働環境への適用は行いません。", 18, 90);
    }

    private bool Send(AdminOperation operation, string json)
    {
        if (_zones.Length == 0) { Message("サーバー一覧を取得して接続先を選択してください。"); return false; }
        var zone = _zones[_zoneIndex];
        bool sent = _system.Send(operation, json, targetZoneName: zone.ZoneName, targetZoneInstanceId: zone.ZoneInstanceId, targetZoneBootLifecycleId: zone.BootLifecycleId);
        if (!sent) Message("送信できません。接続・権限・未完了の操作を確認してください。"); return sent;
    }

    private AdminWorldPlacementDto ReadPlacement()
    {
        if (_zones.Length == 0) throw new InvalidOperationException("サーバーを選んでください。");
        var item = _catalog[_catalogIndex]; Quaternion rotation = Quaternion.Euler(Number("RX"), Number("RY"), Number("RZ"));
        return new AdminWorldPlacementDto
        {
            ObjectId = Text("ObjectId"), ZoneName = _zones[_zoneIndex].ZoneName, PrefabId = item.Prefab, EnemyDefinitionId = item.Enemy,
            Kind = item.Enemy.Length == 0 ? AdminWorldPlacementKind.Object : (_kindIndex == 0 ? AdminWorldPlacementKind.Npc : AdminWorldPlacementKind.Spawner),
            Persistent = _persistent && !(item.Enemy.Length > 0 && _kindIndex == 0), PositionX = Number("X"), PositionY = Number("Y"), PositionZ = Number("Z"),
            RotationX = rotation.x, RotationY = rotation.y, RotationZ = rotation.z, RotationW = rotation.w,
            ScaleX = Number("SX"), ScaleY = Number("SY"), ScaleZ = Number("SZ"), SpawnMaxAlive = Integer("MaxAlive"), SpawnRadius = Number("Radius"),
        };
    }
    private void Place(AdminWorldPlacementDto placement) => Send(placement.Kind == AdminWorldPlacementKind.Npc ? AdminOperation.SpawnNpc : AdminOperation.UpdateWorldObject, JsonUtility.ToJson(placement));
    private void BeginPreview()
    {
        AdminWorldPlacementDto placement = ReadPlacement(); Camera camera = Camera.main ?? FindFirstObjectByType<Camera>();
        if (camera == null) throw new InvalidOperationException("カメラが見つかりません。"); SetFreeCamera(true);
        _preview = camera.GetComponent<AdminPlacementPreview>() ?? camera.gameObject.AddComponent<AdminPlacementPreview>();
        _preview.Begin(placement, position =>
        {
            Put("X", position.x); Put("Y", position.y); Put("Z", position.z);
            placement.PositionX = position.x; placement.PositionY = position.y; placement.PositionZ = position.z; Place(placement); SetVisible(true);
        }, () => SetVisible(true)); SetVisible(false);
    }
    private void FocusSelection()
    {
        SetFreeCamera(true); Camera camera = Camera.main ?? FindFirstObjectByType<Camera>();
        camera?.GetComponent<AdminFreeCamera>()?.Focus(new Vector3(Number("X"), Number("Y"), Number("Z"))); SetVisible(false);
    }
    private static void SetFreeCamera(bool enabled)
    {
        Camera camera = Camera.main ?? FindFirstObjectByType<Camera>(); if (camera == null) return;
        (camera.GetComponent<AdminFreeCamera>() ?? camera.gameObject.AddComponent<AdminFreeCamera>()).SetActive(enabled);
    }
    private void RedrawZone()
    {
        _objects = Array.Empty<AdminWorldPlacementDto>(); RedrawObject(false);
        if (_zones.Length > 0)
        {
            var zone = _zones[_zoneIndex];
            _system.SetSelectedZone(zone.ZoneName, zone.ZoneInstanceId, zone.BootLifecycleId);
        }
        if (_zoneLabel != null) _zoneLabel.text = _zones.Length == 0 ? "稼働中のサーバーがありません" : $"{_zoneIndex + 1} / {_zones.Length}   {_zones[_zoneIndex].ZoneName}\nインスタンス: {_zones[_zoneIndex].ZoneInstanceId}";
    }
    private void RedrawCatalog() { if (_catalogLabel != null && _catalog.Count > 0) _catalogLabel.text = "素材: " + _catalog[_catalogIndex].Label; }
    private void RedrawObject(bool populate)
    {
        if (_objectLabel == null) return; _objectLabel.text = _objects.Length == 0 ? "配置はありません" : $"{_objectIndex + 1} / {_objects.Length}  {_objects[_objectIndex].ObjectId}";
        if (!populate || _objects.Length == 0) return; var item = _objects[_objectIndex]; _fields["ObjectId"].text = item.ObjectId;
        _catalogIndex = Math.Max(0, _catalog.FindIndex(candidate => candidate.Prefab == item.PrefabId)); RedrawCatalog();
        Put("X", item.PositionX); Put("Y", item.PositionY); Put("Z", item.PositionZ);
        Vector3 rotation = new Quaternion(item.RotationX, item.RotationY, item.RotationZ, item.RotationW).eulerAngles;
        Put("RX", rotation.x); Put("RY", rotation.y); Put("RZ", rotation.z); Put("SX", item.ScaleX); Put("SY", item.ScaleY); Put("SZ", item.ScaleZ);
        Put("MaxAlive", item.SpawnMaxAlive); Put("Radius", item.SpawnRadius); _persistent = item.Persistent; _persistenceLabel.text = _persistent ? "保存対象" : "一時召喚";
        _kindIndex = item.Kind == AdminWorldPlacementKind.Spawner ? 1 : 0; _kindLabel.text = _kindIndex == 0 ? "単体配置" : "スポナー配置";
    }
    private void RedrawSave(bool populate)
    {
        if (_saveLabel == null) return; _saveLabel.text = _saves.Length == 0 ? "保存データはありません" : $"{_saves[_saveIndex].WorldId}  保存版 {_saves[_saveIndex].Revision}\n{_saves[_saveIndex].SaveId}";
        if (populate && _saves.Length > 0) { _fields["WorldId"].text = _saves[_saveIndex].WorldId; _fields["SaveId"].text = _saves[_saveIndex].SaveId; }
    }
    private void ShowPage(int index) { for (int i = 0; i < _pages.Count; i++) _pages[i].SetActive(i == index); }
    private void Message(string message) { if (_status != null) _status.text = message; }
    private void Safe(Action action) { try { action(); } catch (Exception exception) { Message(exception.Message); } }
    private static void Cycle(ref int index, int delta, int count) { index = count == 0 ? 0 : (index + delta + count) % count; }
    private string Text(string key) => _fields[key].text.Trim();
    private float Number(string key)
    {
        if (!float.TryParse(Text(key), NumberStyles.Float, CultureInfo.InvariantCulture, out float value) || float.IsNaN(value) || float.IsInfinity(value)) throw new InvalidOperationException(key + " に有効な数値を入力してください。"); return value;
    }
    private int Integer(string key) { if (!int.TryParse(Text(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value)) throw new InvalidOperationException(key + " に整数を入力してください。"); return value; }
    private void Put(string key, float value) => _fields[key].text = value.ToString("0.###", CultureInfo.InvariantCulture);

    private void Inputs(Transform parent, params (string Key, string Label, string Default)[] entries)
    {
        RectTransform row = Row(parent, 44);
        foreach (var entry in entries)
        {
            Label(row, entry.Label, 18, 40); RectTransform root = Container(row, entry.Key, new Color(0.09f, 0.13f, 0.18f));
            var input = root.gameObject.AddComponent<TMP_InputField>();
            var viewport = new GameObject("Viewport", typeof(RectTransform), typeof(UnityEngine.UI.RectMask2D)).GetComponent<RectTransform>(); viewport.SetParent(root, false); Stretch(viewport, 8);
            TextMeshProUGUI text = Label(viewport, "", 20, 40); Stretch(text.rectTransform, 0);
            input.textViewport = viewport; input.textComponent = text; input.targetGraphic = root.GetComponent<UnityEngine.UI.Image>(); input.text = entry.Default; input.characterLimit = 128;
            input.onSelect.AddListener(_ => HudInputGate.IsComposingText = true); input.onDeselect.AddListener(_ => HudInputGate.IsComposingText = false); _fields.Add(entry.Key, input);
        }
    }
    private static RectTransform Container(Transform parent, string name, Color color)
    {
        var item = new GameObject(name, typeof(RectTransform), typeof(UnityEngine.UI.Image)); item.transform.SetParent(parent, false); item.GetComponent<UnityEngine.UI.Image>().color = color; return item.GetComponent<RectTransform>();
    }
    private static void Size(RectTransform rect, float height)
    {
        var layout = rect.gameObject.GetComponent<UnityEngine.UI.LayoutElement>() ?? rect.gameObject.AddComponent<UnityEngine.UI.LayoutElement>(); layout.minHeight = layout.preferredHeight = height; layout.flexibleWidth = 1;
    }
    private static RectTransform Row(Transform parent, float height)
    {
        RectTransform row = new GameObject("Row", typeof(RectTransform)).GetComponent<RectTransform>(); row.SetParent(parent, false); Size(row, height);
        var group = row.gameObject.AddComponent<UnityEngine.UI.HorizontalLayoutGroup>(); group.spacing = 10; group.childControlWidth = group.childControlHeight = group.childForceExpandWidth = group.childForceExpandHeight = true; return row;
    }
    private static TextMeshProUGUI Label(Transform parent, string value, float size, float height)
    {
        var labelObj = new GameObject("Label", typeof(RectTransform), typeof(TextMeshProUGUI));
        labelObj.transform.SetParent(parent, false);
        TextMeshProUGUI label = labelObj.GetComponent<TextMeshProUGUI>();
        TMP_FontAsset font = Resources.Load<TMP_FontAsset>("Fonts/NotoSansJP-Regular SDF");
        if (font != null)
            label.font = font;
        label.fontSize = size;
        label.color = new Color(0.88f, 0.93f, 0.98f);
        label.alignment = TextAlignmentOptions.MidlineLeft;
        label.text = value; label.raycastTarget = false; label.overflowMode = TextOverflowModes.Ellipsis; Size(label.rectTransform, height); return label;
    }
    private static UnityEngine.UI.Button Button(Transform parent, string title, Action click)
    {
        RectTransform root = Container(parent, title, new Color(0.10f, 0.23f, 0.31f)); var button = root.gameObject.AddComponent<UnityEngine.UI.Button>();
        button.targetGraphic = root.GetComponent<UnityEngine.UI.Image>(); button.onClick.AddListener(() => click());
        var label = Label(root, title, 18, 40); label.alignment = TextAlignmentOptions.Midline; Stretch(label.rectTransform, 4); return button;
    }
    private static void Stretch(RectTransform rect, float padding) { rect.anchorMin = Vector2.zero; rect.anchorMax = Vector2.one; rect.offsetMin = Vector2.one * padding; rect.offsetMax = -Vector2.one * padding; }
}
