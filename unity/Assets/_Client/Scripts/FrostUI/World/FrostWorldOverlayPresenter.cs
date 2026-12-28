using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using UnityEngine.UIElements;

/// <summary>
/// ワールド空間に紐づく Frost UI 表示（敵の名札・ダメージ数字・依頼人の看板）を
/// <see cref="FrostUiRoot.Layer.World"/> 上の固定プールで管理する。
/// </summary>
public sealed class FrostWorldOverlayPresenter : MonoBehaviour
{
    private const int MaxQuestSigns = 8;
    private const float DamageHeadOffset = 2.1f;
    private const float DamageRiseHeight = 0.8f;

    private sealed class EnemyRecord
    {
        public int Key;
        public GameObject Entity;
        public Transform Transform;
        public EnemyDefinition Definition;
        public float HeadOffset;
        public bool HasAuthoritativeHealth;
        public int CurrentHealth;
        public int MaxHealth;
    }

    private sealed class NameplateView
    {
        public VisualElement Root;
        public Label Title;
        public FrostBar Bar;
    }

    private static readonly Dictionary<int, EnemyRecord> RegisteredEnemies = new();
    private static FrostWorldOverlayPresenter _instance;

    private readonly List<NameplateView> _nameplateViews = new(FrostNameplatePool.MaxVisible);
    private readonly List<Label> _damageLabels = new(FrostDamageNumberPool.DefaultCapacity);
    private readonly List<Label> _signLabels = new(MaxQuestSigns);
    private readonly FrostDamageNumberPool _damagePool = new();
    private readonly List<FrostNameplateCandidate> _candidateBuffer = new();
    private readonly List<int> _staleKeys = new();
    private FrostUiRoot _uiRoot;
    private VisualElement _root;
    private ClientQuestSystem _questSystem;
    private AdventureTrailQuestSignPresenter[] _signs;
    private float _nextSignScanTime;

    internal static void RegisterEnemy(GameObject entity)
    {
        if (entity != null)
            RegisterEnemy(entity, ResolveEnemyDefinition(entity));
    }

    /// <summary>Frost モードでスポーンした敵を名札対象として登録する。</summary>
    public static void RegisterEnemy(GameObject entity, EnemyDefinition definition)
    {
        if (entity == null || definition == null)
            return;

        int key = entity.GetInstanceID();
        if (RegisteredEnemies.ContainsKey(key))
            return;

        RegisteredEnemies[key] = new EnemyRecord
        {
            Key = key,
            Entity = entity,
            Transform = entity.transform,
            Definition = definition,
            HeadOffset = ResolveHeight(entity.transform),
        };
    }

    internal static EnemyDefinition ResolveEnemyDefinition(GameObject entity)
    {
        if (entity.TryGetComponent(out EnemyCreaturePresentation presentation) && presentation.Definition != null)
            return presentation.Definition;

        // 既存の敵プレハブの EnemyBase は Client アセンブリから直接参照できない。
        foreach (Component component in entity.GetComponents<Component>())
        {
            if (component == null)
                continue;

            PropertyInfo property = component.GetType().GetProperty("Definition", BindingFlags.Instance | BindingFlags.Public);
            if (property?.PropertyType == typeof(EnemyDefinition) && property.GetValue(component) is EnemyDefinition definition)
                return definition;
        }

        return null;
    }

    /// <summary>サーバー確定の敵 HP を反映する。</summary>
    public static void UpdateEnemyHealth(int entityId, int currentHealth, int maxHealth)
    {
        if (maxHealth <= 0)
            return;

        GameObject entity = NetworkEntityManager.GetEntity(entityId);
        if (entity == null)
            return;

        int key = entity.GetInstanceID();
        if (!RegisteredEnemies.TryGetValue(key, out EnemyRecord record))
            return;

        record.HasAuthoritativeHealth = true;
        record.CurrentHealth = Mathf.Clamp(currentHealth, 0, maxHealth);
        record.MaxHealth = maxHealth;
    }

    /// <summary>ダメージ数字を表示するかを設定から判定する。</summary>
    public static bool ShouldShowDamageNumbers()
    {
        ClientSettingsService settings = ClientSettingsService.Instance;
        return settings == null || settings.GetSettingValue(ClientSettingId.ShowDamageNumbers) > 0f;
    }

    /// <summary>サーバー確定の被ダメージ数字をプールへ積む。</summary>
    public static void ShowDamageNumber(int entityId, int amount)
    {
        if (amount <= 0 || _instance == null || !ShouldShowDamageNumbers())
            return;

        if (NetworkEntityManager.GetEntity(entityId) == null)
            return;

        _instance._damagePool.Spawn(entityId, amount, Time.unscaledTime);
    }

    /// <summary>テスト用に静的登録を初期化する。</summary>
    internal static void ResetForTests()
    {
        RegisteredEnemies.Clear();
    }

    private void Start()
    {
        _instance = this;
        _uiRoot = FrostUiRoot.EnsureInstance();
        _root = new VisualElement { name = "frost-world-overlay", pickingMode = PickingMode.Ignore };
        _root.AddToClassList("frost-world-root");
        _uiRoot.RegisterView(FrostUiRoot.Layer.World, _root);

        for (int i = 0; i < FrostNameplatePool.MaxVisible; i++)
            _nameplateViews.Add(CreateNameplateView());

        for (int i = 0; i < FrostDamageNumberPool.DefaultCapacity; i++)
            _damageLabels.Add(CreateDamageLabel());

        for (int i = 0; i < MaxQuestSigns; i++)
            _signLabels.Add(CreateSignLabel());
    }

    private void LateUpdate()
    {
        if (_root == null)
            return;

        Camera cam = Camera.main;
        Rect panelRect = _root.panel?.visualTree != null ? _root.panel.visualTree.layout : Rect.zero;
        bool canProject = cam != null && Screen.width > 0 && Screen.height > 0 && panelRect.width > 0f && panelRect.height > 0f;

        UpdateNameplates(cam, panelRect, canProject);
        UpdateDamageNumbers(cam, panelRect, canProject);
        UpdateQuestSigns(cam, panelRect, canProject);
    }

    private void OnDestroy()
    {
        if (_instance == this)
            _instance = null;

        _damagePool.Clear();
        if (_uiRoot != null && _root != null)
            _uiRoot.UnregisterView(_root);
    }

    private void UpdateNameplates(Camera cam, Rect panelRect, bool canProject)
    {
        _staleKeys.Clear();
        _candidateBuffer.Clear();
        foreach (KeyValuePair<int, EnemyRecord> pair in RegisteredEnemies)
        {
            EnemyRecord record = pair.Value;
            if (record.Entity == null || record.Transform == null)
            {
                _staleKeys.Add(pair.Key);
                continue;
            }

            if (!canProject || !record.Entity.activeInHierarchy || !record.HasAuthoritativeHealth)
                continue;

            float distSq = (record.Transform.position - cam.transform.position).sqrMagnitude;
            _candidateBuffer.Add(new FrostNameplateCandidate(
                record.Key,
                record.Definition.DisplayName,
                record.Definition.Level,
                record.CurrentHealth,
                record.MaxHealth,
                record.HasAuthoritativeHealth,
                distSq));
        }

        for (int i = 0; i < _staleKeys.Count; i++)
            RegisteredEnemies.Remove(_staleKeys[i]);

        List<FrostNameplateDisplay> visible = canProject
            ? FrostNameplatePool.SelectVisible(_candidateBuffer, FrostNameplatePool.MaxVisible)
            : null;

        int viewIndex = 0;
        if (visible != null)
        {
            for (int i = 0; i < visible.Count && viewIndex < _nameplateViews.Count; i++)
            {
                FrostNameplateDisplay display = visible[i];
                if (!RegisteredEnemies.TryGetValue(display.Key, out EnemyRecord record) || record.Transform == null)
                    continue;

                if (!TryProject(cam, panelRect, record.Transform.position + Vector3.up * record.HeadOffset, out Vector2 panelPos))
                    continue;

                NameplateView view = _nameplateViews[viewIndex++];
                view.Root.EnableInClassList("frost-hidden", false);
                view.Title.text = display.Title;
                view.Bar.SetValue(display.HpRatio, 1f);
                view.Root.style.translate = new Translate(panelPos.x, panelPos.y);
            }
        }

        for (int i = viewIndex; i < _nameplateViews.Count; i++)
            _nameplateViews[i].Root.EnableInClassList("frost-hidden", true);
    }

    private void UpdateDamageNumbers(Camera cam, Rect panelRect, bool canProject)
    {
        bool show = canProject && ShouldShowDamageNumbers();
        _damagePool.Tick(Time.unscaledTime);
        IReadOnlyList<FrostDamageNumberSlot> slots = _damagePool.Slots;
        for (int i = 0; i < _damageLabels.Count; i++)
        {
            Label label = _damageLabels[i];
            if (!show || i >= slots.Count || !slots[i].Active)
            {
                label.EnableInClassList("frost-hidden", true);
                continue;
            }

            FrostDamageNumberSlot slot = slots[i];
            GameObject target = NetworkEntityManager.GetEntity(slot.EntityId);
            if (target == null)
            {
                _damagePool.Release(i);
                label.EnableInClassList("frost-hidden", true);
                continue;
            }

            Vector3 world = target.transform.position + Vector3.up * (DamageHeadOffset + slot.Progress * DamageRiseHeight);
            if (!TryProject(cam, panelRect, world, out Vector2 panelPos))
            {
                label.EnableInClassList("frost-hidden", true);
                continue;
            }

            label.EnableInClassList("frost-hidden", false);
            label.text = slot.Amount.ToString();
            label.style.translate = new Translate(panelPos.x, panelPos.y);
            label.style.opacity = slot.Alpha;
        }
    }

    private void UpdateQuestSigns(Camera cam, Rect panelRect, bool canProject)
    {
        if (Time.unscaledTime >= _nextSignScanTime)
        {
            _nextSignScanTime = Time.unscaledTime + 1f;
            _signs = FindObjectsByType<AdventureTrailQuestSignPresenter>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
            _questSystem ??= FindFirstObjectByType<ClientQuestSystem>();
        }

        int viewIndex = 0;
        if (canProject && _signs != null)
        {
            IReadOnlyList<ClientQuestView> quests = _questSystem != null ? _questSystem.GetOrderedQuests() : null;
            for (int i = 0; i < _signs.Length && viewIndex < _signLabels.Count; i++)
            {
                AdventureTrailQuestSignPresenter sign = _signs[i];
                if (sign == null || !sign.isActiveAndEnabled)
                    continue;

                if (!TryProject(cam, panelRect, sign.transform.position + Vector3.up * 2.1f, out Vector2 panelPos))
                    continue;

                Label label = _signLabels[viewIndex++];
                label.EnableInClassList("frost-hidden", false);
                label.text = AdventureTrailQuestSignPresenter.BuildLabelText(quests, sign.RequesterNodeId);
                label.style.translate = new Translate(panelPos.x, panelPos.y);
            }
        }

        for (int i = viewIndex; i < _signLabels.Count; i++)
            _signLabels[i].EnableInClassList("frost-hidden", true);
    }

    private static bool TryProject(Camera cam, Rect panelRect, Vector3 worldPos, out Vector2 panelPos)
    {
        Vector3 screen = cam.WorldToScreenPoint(worldPos);
        if (screen.z <= 0f)
        {
            panelPos = default;
            return false;
        }

        panelPos = new Vector2(
            screen.x / Screen.width * panelRect.width,
            (1f - screen.y / Screen.height) * panelRect.height);
        return true;
    }

    private NameplateView CreateNameplateView()
    {
        var root = new VisualElement { pickingMode = PickingMode.Ignore };
        root.AddToClassList("frost-nameplate");
        root.AddToClassList("frost-hidden");
        var title = new Label { pickingMode = PickingMode.Ignore };
        title.AddToClassList("frost-nameplate__title");
        var bar = new FrostBar();
        bar.AddToClassList("frost-nameplate__bar");
        root.Add(title);
        root.Add(bar);
        _root.Add(root);
        return new NameplateView { Root = root, Title = title, Bar = bar };
    }

    private Label CreateDamageLabel()
    {
        var label = new Label { pickingMode = PickingMode.Ignore };
        label.AddToClassList("frost-damage");
        label.AddToClassList("frost-hidden");
        _root.Add(label);
        return label;
    }

    private Label CreateSignLabel()
    {
        var label = new Label { pickingMode = PickingMode.Ignore };
        label.AddToClassList("frost-quest-sign");
        label.AddToClassList("frost-hidden");
        _root.Add(label);
        return label;
    }

    private static float ResolveHeight(Transform entity)
    {
        float highest = 1.6f;
        foreach (Renderer renderer in entity.GetComponentsInChildren<Renderer>())
            highest = Mathf.Max(highest, renderer.bounds.max.y - entity.position.y + 0.3f);
        return highest;
    }
}
