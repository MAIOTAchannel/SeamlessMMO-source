using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.SceneManagement;
using UnityEngine.UIElements;

/// <summary>
/// カタログ駆動の Frost 設定ページ。保存前はプレビューのみを行い、
/// 確定時に <see cref="ClientSettingsService.Commit"/> で永続化する。
/// </summary>
public sealed class FrostSettingsPage : MonoBehaviour, IFrostSaveableMenuPage
{
    private const string UxmlPath = "FrostUI/Menu/FrostSettingsPage";
    private static readonly ClientSettingCategory[] Categories = (ClientSettingCategory[])Enum.GetValues(typeof(ClientSettingCategory));

    private ClientSettingsService _service;
    private VisualElement _root;
    private Label _titleLabel;
    private Label _summaryLabel;
    private VisualElement _categoriesHost;
    private VisualElement _listHost;
    private Label _descLabel;
    private VisualElement _actionsHost;

    private IReadOnlyList<ClientSettingDefinition> _definitions = Array.Empty<ClientSettingDefinition>();
    private readonly List<Label> _valueLabels = new();
    private int _categoryIndex;
    private int _selectedIndex;
    private bool _subscribed;
    private bool _applyingInput;

    /// <summary>終了操作の確認後に呼ぶフック（テストで差し替え可能）。</summary>
    public Action QuitHandler { get; set; }

    public string PageId => "settings";
    public string TabTitle => "設定";
    public FrostAvatarCameraMode AvatarCameraMode => FrostAvatarCameraMode.Hidden;
    public string KeyHint => FrostText.SettingsKeyHint;
    public bool HasUnsavedChanges => _service != null && _service.IsDirty;

    /// <summary>現在選択中のカテゴリ番号（テスト検証用）。</summary>
    public int SelectedCategoryIndex => _categoryIndex;

    /// <summary>現在選択中の項目番号（テスト検証用）。</summary>
    public int SelectedRowIndex => _selectedIndex;

    public VisualElement BuildView()
    {
        EnsureService();
        VisualTreeAsset template = Resources.Load<VisualTreeAsset>(UxmlPath);
        if (template != null)
        {
            _root = template.Instantiate();
            _root.AddToClassList("frost-settings");
        }
        else
        {
            _root = BuildFallbackTree();
        }

        _titleLabel = _root.Q<Label>("settings-title");
        _summaryLabel = _root.Q<Label>("settings-summary");
        _categoriesHost = _root.Q<VisualElement>("settings-categories");
        _listHost = _root.Q<VisualElement>("settings-list");
        _descLabel = _root.Q<Label>("settings-desc");
        _actionsHost = _root.Q<VisualElement>("settings-actions");

        if (_titleLabel != null)
            _titleLabel.text = TabTitle;

        BuildFooterActions();
        Refresh();
        return _root;
    }

    public VisualElement BuildLeftOverlay() => null;

    public void OnOpened()
    {
        EnsureService();
        EnsureEditTransaction();
        Refresh();
    }

    public void OnClosed()
    {
    }

    public void Refresh()
    {
        if (_root == null || !EnsureService())
            return;

        _categoryIndex = Mathf.Clamp(_categoryIndex, 0, Categories.Length - 1);
        _definitions = ClientSettingsCatalog.GetCategory(Categories[_categoryIndex]);
        _selectedIndex = Mathf.Clamp(_selectedIndex, 0, Mathf.Max(0, _definitions.Count - 1));

        if (_summaryLabel != null)
        {
            string dirtyMark = _service.IsDirty ? "（未保存の変更あり）" : string.Empty;
            _summaryLabel.text = $"{CategoryLabel(Categories[_categoryIndex])}{dirtyMark}";
        }

        RebuildCategories();
        RebuildRows();
        UpdateDescription();
    }

    /// <summary>指定カテゴリへ切り替える。</summary>
    public void SelectCategory(int index)
    {
        _categoryIndex = Mathf.Clamp(index, 0, Categories.Length - 1);
        _selectedIndex = 0;
        Refresh();
    }

    /// <summary>指定カテゴリ ID へ切り替える。</summary>
    public void SelectCategory(ClientSettingCategory category)
    {
        for (int i = 0; i < Categories.Length; i++)
        {
            if (Categories[i] == category)
            {
                SelectCategory(i);
                return;
            }
        }
    }

    /// <summary>未保存の変更を保存し、次の編集に備えて編集状態を再開する。</summary>
    public void SaveUnsavedChanges()
    {
        if (!EnsureService())
            return;

        ApplyInput(() =>
        {
            if (_service.IsEditing)
                _service.Commit();
        });
        Refresh();
    }

    /// <summary>未保存の変更を破棄して保存済み設定へ戻す。</summary>
    public void DiscardUnsavedChanges()
    {
        if (!EnsureService())
            return;

        ApplyInput(() =>
        {
            if (_service.IsEditing)
                _service.Rollback();
        });
        Refresh();
    }

    /// <summary>未保存の変更を戻し、ページ上で編集を続ける。</summary>
    public void RevertChangesAndContinue()
    {
        if (!EnsureService())
            return;

        ApplyInput(() =>
        {
            if (_service.IsEditing)
                _service.Rollback();
            _service.BeginEdit();
        });
        Refresh();
    }

    /// <summary>全設定を初期値へ戻す（確認ダイアログがあれば確認してから適用）。</summary>
    public void RequestRestoreDefaults()
    {
        if (!EnsureService())
            return;

        FrostConfirmDialog confirmDialog = FrostConfirmDialog.FindActive();
        if (confirmDialog != null)
        {
            confirmDialog.Show(
                FrostText.ConfirmRestoreDefaultsTitle,
                FrostText.ConfirmRestoreDefaultsBody,
                "初期設定へ戻す",
                FrostText.ConfirmCancel,
                RestoreDefaultsImmediate);
            return;
        }

        RestoreDefaultsImmediate();
    }

    /// <summary>現在選択中の項目を方向指定で変更、またはアクション実行する。</summary>
    public bool ChangeSelected(int direction)
    {
        if (!EnsureService() || _definitions.Count == 0)
            return false;

        ClientSettingDefinition def = _definitions[_selectedIndex];
        return ChangeDefinition(def, direction);
    }

    public bool HandleInput(Keyboard keyboard)
    {
        if (keyboard == null || !EnsureService())
            return false;

        if (keyboard.pageUpKey.wasPressedThisFrame || keyboard.leftBracketKey.wasPressedThisFrame)
        {
            SelectCategory(FrostTabs.Wrap(_categoryIndex, -1, Categories.Length));
            return true;
        }

        if (keyboard.pageDownKey.wasPressedThisFrame || keyboard.rightBracketKey.wasPressedThisFrame)
        {
            SelectCategory(FrostTabs.Wrap(_categoryIndex, 1, Categories.Length));
            return true;
        }

        if (keyboard.fKey.wasPressedThisFrame)
        {
            SaveUnsavedChanges();
            return true;
        }

        if (keyboard.xKey.wasPressedThisFrame)
        {
            RevertChangesAndContinue();
            return true;
        }

        if (keyboard.rKey.wasPressedThisFrame)
        {
            RequestRestoreDefaults();
            return true;
        }

        if (_definitions.Count == 0)
            return false;

        if (keyboard.upArrowKey.wasPressedThisFrame)
        {
            _selectedIndex = FrostTabs.Wrap(_selectedIndex, -1, _definitions.Count);
            return true;
        }

        if (keyboard.downArrowKey.wasPressedThisFrame)
        {
            _selectedIndex = FrostTabs.Wrap(_selectedIndex, 1, _definitions.Count);
            return true;
        }

        if (keyboard.leftArrowKey.wasPressedThisFrame)
            return ChangeSelected(-1);

        if (keyboard.rightArrowKey.wasPressedThisFrame || keyboard.enterKey.wasPressedThisFrame)
            return ChangeSelected(1);

        return false;
    }

    private void Awake() => EnsureService();

    private void OnDestroy()
    {
        if (_service != null && _subscribed)
        {
            _service.SettingsChanged -= OnSettingsChanged;
            _subscribed = false;
        }
    }

    private bool EnsureService()
    {
        if (_service == null)
            _service = GetComponent<ClientSettingsService>() ?? FindFirstObjectByType<ClientSettingsService>() ?? gameObject.AddComponent<ClientSettingsService>();

        _service.EnsureLoaded();
        if (!_subscribed)
        {
            _service.SettingsChanged += OnSettingsChanged;
            _subscribed = true;
        }

        return _service.Settings != null;
    }

    private void EnsureEditTransaction()
    {
        if (_service != null && !_service.IsEditing)
            _service.BeginEdit();
    }

    private void OnSettingsChanged()
    {
        if (_applyingInput)
        {
            RefreshValueLabelsOnly();
            return;
        }

        Refresh();
    }

    private void ApplyInput(Action action)
    {
        bool previous = _applyingInput;
        _applyingInput = true;
        try
        {
            action?.Invoke();
        }
        finally
        {
            _applyingInput = previous;
        }

        RefreshValueLabelsOnly();
    }

    private bool ChangeDefinition(ClientSettingDefinition def, int direction)
    {
        if (def.Id == ClientSettingId.ResetHudLayout)
        {
            FrostMenuShellPresenter shell = GetComponent<FrostMenuShellPresenter>() ?? FrostMenuShellPresenter.Instance;
            if (shell != null)
                shell.TryOpenPage("hud-layout");
            else
                FrostHudLayoutManager.BeginEdit(ClientSettingsRuntimeApplicators.ResolveHudLayoutLocked(_service.Settings));
            return true;
        }

        if (def.Id == ClientSettingId.RestoreDefaults)
        {
            RequestRestoreDefaults();
            return true;
        }

        if (def.Id == ClientSettingId.QuitGame)
        {
            RequestQuitGame();
            return true;
        }

        if (def.Kind != ClientSettingKind.Action)
        {
            ApplyInput(() =>
            {
                EnsureEditTransaction();
                _service.ChangeSetting(def.Id, direction);
            });
            Refresh();
            return true;
        }

        return false;
    }

    private void RestoreDefaultsImmediate()
    {
        ApplyInput(() =>
        {
            EnsureEditTransaction();
            _service.ResetToDefaults();
        });
        Refresh();
    }

    private void RequestLogout()
    {
        var dialog = FrostConfirmDialog.FindActive();
        if (dialog == null)
            return;

        string message = HasUnsavedChanges
            ? "未保存の設定を破棄してタイトルに戻りますか？"
            : "ログアウトしてタイトルに戻りますか？";
        dialog.Show("ログアウト", message, "タイトルに戻る", FrostText.ConfirmCancel, () =>
        {
            DiscardUnsavedChanges();
            FrontendSceneFlow.DedicatedLoginActive = false;
            SceneManager.LoadScene(FrontendSceneFlow.StartSceneName, LoadSceneMode.Single);
        });
    }

    private void RequestQuitGame()
    {
        Action performQuit = () =>
        {
            if (QuitHandler != null)
                QuitHandler();
            else
                Application.Quit();
        };

        FrostConfirmDialog confirmDialog = FrostConfirmDialog.FindActive();
        if (confirmDialog != null)
        {
            confirmDialog.Show(
                FrostText.ConfirmQuitTitle,
                FrostText.ConfirmQuitBody,
                "終了する",
                FrostText.ConfirmCancel,
                performQuit);
            return;
        }

        Debug.LogWarning("終了確認ダイアログを表示できませんでした。");
    }

    private void RebuildCategories()
    {
        if (_categoriesHost == null)
            return;

        _categoriesHost.Clear();
        for (int i = 0; i < Categories.Length; i++)
        {
            int captured = i;
            var btn = new Label(CategoryLabel(Categories[i]))
            {
                name = "settings-cat-" + Categories[i],
                focusable = true,
            };
            btn.AddToClassList("frost-settings__cat");
            if (i == _categoryIndex)
                btn.AddToClassList("frost-settings__cat--active");
            btn.RegisterCallback<ClickEvent>(_ => SelectCategory(captured));
            _categoriesHost.Add(btn);
        }
    }

    private void RebuildRows()
    {
        if (_listHost == null)
            return;

        _listHost.Clear();
        _valueLabels.Clear();

        for (int i = 0; i < _definitions.Count; i++)
        {
            ClientSettingDefinition def = _definitions[i];
            int captured = i;

            var row = new VisualElement { name = "setting-row-" + def.Id, focusable = true };
            row.AddToClassList("frost-settings__row");
            if (i % 2 == 1)
                row.AddToClassList("frost-row--striped");
            if (i == _selectedIndex)
                row.AddToClassList("frost-row--selected");

            var label = new Label(def.Label) { pickingMode = PickingMode.Ignore };
            label.AddToClassList("frost-settings__label");
            if (def.RequiresRestart)
                label.AddToClassList("frost-settings__label--restart");
            row.Add(label);

            var control = new VisualElement();
            control.AddToClassList("frost-settings__control");
            Label valueLabel = BuildRowControl(control, def, captured);
            _valueLabels.Add(valueLabel);
            row.Add(control);

            row.RegisterCallback<ClickEvent>(_ =>
            {
                if (_selectedIndex != captured)
                {
                    _selectedIndex = captured;
                    UpdateRowSelectionVisuals();
                    UpdateDescription();
                }
            });

            _listHost.Add(row);
        }
    }

    private Label BuildRowControl(VisualElement control, ClientSettingDefinition def, int rowIndex)
    {
        if (def.Kind == ClientSettingKind.Slider)
        {
            var slider = new Slider(def.Minimum, def.Maximum) { name = "slider-" + def.Id };
            slider.AddToClassList("frost-settings__slider");
            slider.SetValueWithoutNotify(_service.GetSettingValue(def.Id));

            var valueLabel = new Label(FormatValue(def)) { name = "value-" + def.Id };
            valueLabel.AddToClassList("frost-settings__value");

            slider.RegisterValueChangedCallback(evt =>
            {
                _selectedIndex = rowIndex;
                ApplyInput(() =>
                {
                    EnsureEditTransaction();
                    float step = def.Step > 0f ? def.Step : 0.01f;
                    float stepped = def.Minimum + Mathf.Round((evt.newValue - def.Minimum) / step) * step;
                    _service.SetSettingValue(def.Id, stepped);
                });
                valueLabel.text = FormatValue(def);
                UpdateDescription();
            });

            control.Add(slider);
            control.Add(valueLabel);
            return valueLabel;
        }

        if (def.Kind == ClientSettingKind.Action)
        {
            var btn = new Label("実行") { name = "action-" + def.Id, focusable = true };
            btn.AddToClassList("frost-settings__step-btn");
            btn.RegisterCallback<ClickEvent>(evt =>
            {
                _selectedIndex = rowIndex;
                ChangeDefinition(def, 1);
                evt.StopPropagation();
            });
            control.Add(btn);
            return btn;
        }

        var prevBtn = new Label("◀") { name = "prev-" + def.Id, focusable = true };
        prevBtn.AddToClassList("frost-settings__step-btn");
        prevBtn.RegisterCallback<ClickEvent>(evt =>
        {
            _selectedIndex = rowIndex;
            ChangeDefinition(def, -1);
            evt.StopPropagation();
        });

        var choiceLabel = new Label(FormatValue(def)) { name = "value-" + def.Id };
        choiceLabel.AddToClassList("frost-settings__choice-value");
        choiceLabel.RegisterCallback<ClickEvent>(evt =>
        {
            _selectedIndex = rowIndex;
            ChangeDefinition(def, 1);
            evt.StopPropagation();
        });

        var nextBtn = new Label("▶") { name = "next-" + def.Id, focusable = true };
        nextBtn.AddToClassList("frost-settings__step-btn");
        nextBtn.RegisterCallback<ClickEvent>(evt =>
        {
            _selectedIndex = rowIndex;
            ChangeDefinition(def, 1);
            evt.StopPropagation();
        });

        control.Add(prevBtn);
        control.Add(choiceLabel);
        control.Add(nextBtn);
        return choiceLabel;
    }

    private void BuildFooterActions()
    {
        if (_actionsHost == null)
            return;

        _actionsHost.Clear();
        var logout = new Button(RequestLogout) { name = "settings-logout", text = "ログアウト" };
        logout.AddToClassList("frost-settings__action-chip");
        logout.AddToClassList("frost-settings__action-text");
        _actionsHost.Add(logout);
        _actionsHost.Add(CreateActionChip("settings-defaults", "R", "初期設定", RequestRestoreDefaults, primary: false));
        _actionsHost.Add(CreateActionChip("settings-revert", "X", "戻す", RevertChangesAndContinue, primary: false));
        _actionsHost.Add(CreateActionChip("settings-save", "F", "保存", SaveUnsavedChanges, primary: true));
    }

    private static VisualElement CreateActionChip(string name, string keyLabel, string label, Action onClick, bool primary)
    {
        var chip = new VisualElement { name = name, focusable = true };
        chip.AddToClassList("frost-settings__action-chip");
        if (primary)
            chip.AddToClassList("frost-settings__action-chip--primary");

        var key = new Label(keyLabel) { pickingMode = PickingMode.Ignore };
        key.AddToClassList("frost-key");
        key.AddToClassList("frost-key--small");

        var text = new Label(label) { pickingMode = PickingMode.Ignore };
        text.AddToClassList("frost-settings__action-text");

        chip.Add(key);
        chip.Add(text);
        chip.RegisterCallback<ClickEvent>(_ => onClick?.Invoke());
        return chip;
    }

    private void UpdateRowSelectionVisuals()
    {
        if (_listHost == null)
            return;

        for (int i = 0; i < _listHost.childCount; i++)
            _listHost[i].EnableInClassList("frost-row--selected", i == _selectedIndex);
    }

    private void RefreshValueLabelsOnly()
    {
        if (_summaryLabel != null && _service != null)
        {
            string dirtyMark = _service.IsDirty ? "（未保存の変更あり）" : string.Empty;
            _summaryLabel.text = $"{CategoryLabel(Categories[_categoryIndex])}{dirtyMark}";
        }

        int count = Mathf.Min(_valueLabels.Count, _definitions.Count);
        for (int i = 0; i < count; i++)
        {
            if (_definitions[i].Kind != ClientSettingKind.Action)
                _valueLabels[i].text = FormatValue(_definitions[i]);
        }
    }

    private void UpdateDescription()
    {
        if (_descLabel == null)
            return;

        if (_definitions.Count == 0 || _selectedIndex < 0 || _selectedIndex >= _definitions.Count)
        {
            _descLabel.text = string.Empty;
            return;
        }

        ClientSettingDefinition def = _definitions[_selectedIndex];
        _descLabel.text = def.RequiresRestart
            ? $"{def.Description}（再起動後に反映）"
            : def.Description;
    }

    private string FormatValue(ClientSettingDefinition d)
    {
        if (d.Kind == ClientSettingKind.Action)
            return "実行";

        if (d.Kind == ClientSettingKind.Resolution)
            return $"{_service.Settings.ResolutionWidth} x {_service.Settings.ResolutionHeight}";

        float value = _service.GetSettingValue(d.Id);
        if (d.Kind == ClientSettingKind.Choice || d.Kind == ClientSettingKind.Toggle || d.Kind == ClientSettingKind.KeyBinding)
        {
            if (d.Choices.Count == 0)
                return value.ToString("0");
            int i = Mathf.Clamp(Mathf.RoundToInt(value), 0, d.Choices.Count - 1);
            return d.Choices[i];
        }

        return d.Format switch
        {
            ClientSettingFormat.Percent => $"{Mathf.RoundToInt(value * 100f)}%",
            ClientSettingFormat.Multiplier => $"x{value:0.0}",
            ClientSettingFormat.Degrees => $"{Mathf.RoundToInt(value)}°",
            ClientSettingFormat.Meters => $"{value:0.#}m",
            ClientSettingFormat.Megabytes => $"{Mathf.RoundToInt(value)} MB",
            ClientSettingFormat.People => $"{Mathf.RoundToInt(value)}人",
            ClientSettingFormat.Lines => $"{Mathf.RoundToInt(value)}行",
            ClientSettingFormat.Integer => Mathf.RoundToInt(value).ToString(),
            _ => value.ToString("0.0"),
        };
    }

    private static string CategoryLabel(ClientSettingCategory c) => c switch
    {
        ClientSettingCategory.Display => "表示",
        ClientSettingCategory.Graphics => "描画",
        ClientSettingCategory.Audio => "音声",
        ClientSettingCategory.Controls => "操作",
        ClientSettingCategory.KeyBindings => "キー",
        ClientSettingCategory.Camera => "カメラ",
        ClientSettingCategory.Interface => "UI",
        ClientSettingCategory.Network => "通信",
        ClientSettingCategory.Accessibility => "補助",
        _ => "システム",
    };

    private static VisualElement BuildFallbackTree()
    {
        var root = new VisualElement { name = "settings-page" };
        root.AddToClassList("frost-settings");
        root.Add(new Label { name = "settings-title" });
        root.Add(new Label { name = "settings-summary" });
        root.Add(new VisualElement { name = "settings-categories" });
        var scroll = new ScrollView { name = "settings-scroll" };
        scroll.Add(new VisualElement { name = "settings-list" });
        root.Add(scroll);
        var footer = new VisualElement { name = "settings-footer" };
        footer.Add(new Label { name = "settings-desc" });
        footer.Add(new VisualElement { name = "settings-actions" });
        root.Add(footer);
        return root;
    }
}
