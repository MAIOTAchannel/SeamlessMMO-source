using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using UnityEngine.UIElements;

[TestFixture]
public sealed class TownServiceIntegrationTests
{
    private readonly List<GameObject> _created = new();
    private Keyboard _keyboard;
    private InputSettings _originalInputSettings;
    private InputSettings _testInputSettings;

    [TearDown]
    public void TearDown()
    {
        if (_keyboard != null && _keyboard.added)
            InputSystem.RemoveDevice(_keyboard);
        _keyboard = null;
        if (_originalInputSettings != null)
            InputSystem.settings = _originalInputSettings;
        if (_testInputSettings != null)
            UnityEngine.Object.DestroyImmediate(_testInputSettings);
        _originalInputSettings = null;
        _testInputSettings = null;

        for (int index = _created.Count - 1; index >= 0; index--)
        {
            if (_created[index] != null)
                UnityEngine.Object.DestroyImmediate(_created[index]);
        }

        _created.Clear();
        if (FrostUiRoot.Instance != null)
            UnityEngine.Object.DestroyImmediate(FrostUiRoot.Instance.gameObject);
        HudInputGate.ResetForTests();
    }

    [Test]
    public void ActiveRegistry_ExcludesInactiveAndTracksLateEnable()
    {
        int revision = TownServicePoint.RegistryRevision;
        GameObject initiallyInactive = new("InactiveTownService");
        initiallyInactive.SetActive(false);
        _created.Add(initiallyInactive);
        TownServicePoint inactivePoint = initiallyInactive.AddComponent<TownServicePoint>();

        var points = new List<TownServicePoint>();
        TownServicePoint.GetActivePoints(points);
        Assert.That(points, Has.No.Member(inactivePoint));

        initiallyInactive.SetActive(true);
        Invoke(inactivePoint, "OnEnable");
        TownServicePoint.GetActivePoints(points);
        Assert.That(points, Has.Member(inactivePoint));
        Assert.Greater(TownServicePoint.RegistryRevision, revision);

        inactivePoint.enabled = false;
        Invoke(inactivePoint, "OnDisable");
        TownServicePoint.GetActivePoints(points);
        Assert.That(points, Has.No.Member(inactivePoint));

        GameObject lateOwner = new("LateGuildService");
        _created.Add(lateOwner);
        TownServicePoint latePoint = lateOwner.AddComponent<TownServicePoint>();
        SetPrivate(latePoint, "serviceKind", TownServiceKind.Guild);
        SetPrivate(latePoint, "japaneseLabel", "ギルド受付");
        Invoke(latePoint, "OnEnable");

        TownServicePoint.GetActivePoints(points);
        Assert.That(points, Has.Member(latePoint));
        Assert.AreEqual(TownServiceKind.Guild, latePoint.ServiceKind);
        Assert.AreEqual("ギルド受付", latePoint.JapaneseLabel);
    }

    [Test]
    public void DisabledService_IsIgnoredBeforeDeferredRebuild()
    {
        GameObject player = new("ServiceTestPlayer");
        _created.Add(player);
        GameObject serviceOwner = new("DisabledService");
        _created.Add(serviceOwner);
        serviceOwner.transform.position = player.transform.position;
        TownServicePoint service = serviceOwner.AddComponent<TownServicePoint>();

        GameObject presenterOwner = new("WorldInteraction");
        _created.Add(presenterOwner);
        WorldInteractionPresenter presenter = presenterOwner.AddComponent<WorldInteractionPresenter>();
        SetPrivate(presenter, "_localPlayer", player);

        Type interactableType = typeof(WorldInteractionPresenter).GetNestedType(
            "Interactable", BindingFlags.NonPublic);
        object candidate = Activator.CreateInstance(interactableType, nonPublic: true);
        SetField(interactableType, candidate, "Transform", serviceOwner.transform);
        SetField(interactableType, candidate, "ServicePoint", service);
        ((IList)GetPrivate<object>(presenter, "_interactables")).Add(candidate);

        service.enabled = false;
        object nearest = Invoke(presenter, "FindNearestInteractable");
        Assert.IsNull(nearest, "無効化イベントの再構築を待つ同フレームでも、窓口は候補に残らない。");
    }

    [Test]
    public void ServicePrompt_UsesServiceLabelInsteadOfGatheringText()
    {
        Type interactableType = typeof(WorldInteractionPresenter).GetNestedType(
            "Interactable", BindingFlags.NonPublic);
        Type kindType = typeof(WorldInteractionPresenter).GetNestedType(
            "InteractionKind", BindingFlags.NonPublic);
        MethodInfo describe = typeof(WorldInteractionPresenter).GetMethod(
            "DescribeInteraction", BindingFlags.Static | BindingFlags.NonPublic);

        AssertServicePrompt(interactableType, kindType, describe, "Quest", "依頼掲示板", null);
        AssertServicePrompt(interactableType, kindType, describe, "Guild", "ギルド受付", null);

        GameObject serviceOwner = new("MerchantService");
        _created.Add(serviceOwner);
        TownServicePoint service = serviceOwner.AddComponent<TownServicePoint>();
        AssertServicePrompt(interactableType, kindType, describe, "Shop", "布商人", service);
        AssertServicePrompt(interactableType, kindType, describe, "Crafting", "荷車修理", service);
    }

    [Test]
    public void WorldOpen_SuppressesSameFrameE_ButNextFrameReachesPage()
    {
        // EditMode でもゲーム用の入力更新を実行する。プロジェクト設定は複製して保護する。
        _originalInputSettings = InputSystem.settings;
        _testInputSettings = UnityEngine.Object.Instantiate(_originalInputSettings);
        InputSystem.settings = _testInputSettings;
        _testInputSettings.SetInternalFeatureFlag("RUN_PLAYER_UPDATES_IN_EDIT_MODE", true);
        GameObject owner = new("FrostMenuShell");
        _created.Add(owner);
        TargetPage target = owner.AddComponent<TargetPage>();
        FrostMenuShellPresenter menu = owner.AddComponent<FrostMenuShellPresenter>();

        Assert.IsTrue(menu.TryOpenPage("quest"));
        Assert.AreEqual(1, target.Opened, "閉じた menu を対象ページで開くと OnOpened は一度だけ。");
        int openedTab = menu.SelectedTabIndex;

        _keyboard = InputSystem.AddDevice<Keyboard>();
        Press(Key.E);
        Assert.AreSame(_keyboard, Keyboard.current, "入力を送った仮想 keyboard が current になる。");
        Assert.IsTrue(_keyboard.eKey.wasPressedThisFrame, "QueueStateEvent の E を page 処理直前に観測する。");
        Invoke(menu, "Update");
        Assert.AreEqual(openedTab, menu.SelectedTabIndex, "窓口を開いた同じ E でタブ切替しない。");
        Assert.AreEqual(0, target.Actions, "窓口を開いた同じフレームの入力はページへ渡さない。");

        ReleaseAll();
        SetPrivate(menu, "_suppressInputFrame", int.MinValue);
        Press(Key.F);
        Assert.AreSame(_keyboard, Keyboard.current, "次の F も同じ keyboard から届く。");
        Assert.IsTrue(_keyboard.fKey.wasPressedThisFrame, "次フレーム相当の F 入力を直接観測する。");
        Invoke(menu, "Update");
        Assert.AreEqual(1, target.Actions, "次の入力フレームの操作キーは表示済みページへ届く。");
    }

    [Test]
    public void QuestEvents_RedrawStatusesAndRowSelection_ThenUnsubscribes()
    {
        ClientQuestSystem system = CreateQuestSystem();
        FrostQuestPage page = CreateQuestPage(out VisualElement root);
        page.OnOpened();
        Invoke(page, "Bind", system);

        VisualElement listHost = root.Q<VisualElement>("page-list");
        Label detailLabel = root.Q<Label>("page-detail-text");

        SendQuest(system, "quest-a", ClientQuestStatus.Available, "依頼A");
        Assert.That(listHost.Q<VisualElement>("quest-row-0").Q<Label>(className: "frost-char__skill-state").text, Does.Contain("未受注"));

        SendQuest(system, "quest-a", ClientQuestStatus.Active, "依頼A");
        Assert.That(listHost.Q<VisualElement>("quest-row-0").Q<Label>(className: "frost-char__skill-state").text, Does.Contain("進行中"));

        SendQuest(system, "quest-a", ClientQuestStatus.Completed, "依頼A");
        Assert.That(listHost.Q<VisualElement>("quest-row-0").Q<Label>(className: "frost-char__skill-state").text, Does.Contain("達成"));

        SendQuest(system, "quest-a", ClientQuestStatus.Claimed, "依頼A");
        Assert.That(listHost.Q<VisualElement>("quest-row-0").Q<Label>(className: "frost-char__skill-state").text, Does.Contain("報酬受取済"));

        SendQuest(system, "quest-b", ClientQuestStatus.Available, "依頼B");
        VisualElement secondRow = listHost.Q<VisualElement>("quest-row-1");
        Assert.IsInstanceOf<Action>(secondRow.userData);
        ((Action)secondRow.userData).Invoke();
        Assert.That(detailLabel.text, Does.Contain("依頼B"), "行クリック後に選択詳細をただちに再描画する。");

        Invoke(page, "OnDestroy");
        string beforeLateUpdate = listHost.Q<VisualElement>("quest-row-0").Q<Label>(className: "frost-char__skill-name").text;
        SendQuest(system, "quest-a", ClientQuestStatus.Active, "後続更新");
        Assert.AreEqual(beforeLateUpdate, listHost.Q<VisualElement>("quest-row-0").Q<Label>(className: "frost-char__skill-name").text,
            "破棄済みページは後続の QuestsChanged で再描画しない。");
    }

    private ClientQuestSystem CreateQuestSystem()
    {
        GameObject owner = new("QuestSystem");
        _created.Add(owner);
        return owner.AddComponent<ClientQuestSystem>();
    }

    private FrostQuestPage CreateQuestPage(out VisualElement root)
    {
        GameObject pageOwner = new("FrostQuestPage");
        _created.Add(pageOwner);
        FrostQuestPage page = pageOwner.AddComponent<FrostQuestPage>();
        root = page.BuildView();
        return page;
    }

    private void Press(Key key)
    {
        InputSystem.QueueStateEvent(_keyboard, new KeyboardState(key));
        InputSystem.Update();
    }

    private void ReleaseAll()
    {
        InputSystem.QueueStateEvent(_keyboard, new KeyboardState());
        InputSystem.Update();
    }

    private static void SendQuest(ClientQuestSystem system, string questId, ClientQuestStatus status, string title)
    {
        Invoke(system, "OnQuestState", new QuestStatePacket
        {
            QuestId = questId,
            Status = (int)status,
            Title = title,
            Summary = title + " の概要",
            ObjectiveCount = 0,
            CanAccept = true,
            CanAbandon = true,
        });
    }

    private static void AssertServicePrompt(Type interactableType, Type kindType, MethodInfo describe,
        string kindName, string label, TownServicePoint servicePoint)
    {
        object interaction = Activator.CreateInstance(interactableType, nonPublic: true);
        SetField(interactableType, interaction, "Kind", Enum.Parse(kindType, kindName));
        SetField(interactableType, interaction, "Label", label);
        SetField(interactableType, interaction, "ServicePoint", servicePoint);

        string description = (string)describe.Invoke(null, new[] { interaction });
        Assert.AreEqual(label, description);
        Assert.That(description, Does.Not.Contain("採取"));
    }

    private static void SetPrivate(object target, string fieldName, object value)
        => target.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(target, value);

    private static T GetPrivate<T>(object target, string fieldName)
        => (T)target.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(target);

    private static void SetField(Type type, object target, string fieldName, object value)
        => type.GetField(fieldName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).SetValue(target, value);

    private static object Invoke(object target, string methodName, params object[] arguments)
    {
        MethodInfo method = target.GetType().GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(method, methodName);
        return method.Invoke(target, arguments);
    }

    private sealed class TargetPage : MonoBehaviour, IFrostMenuPage
    {
        public int Opened { get; private set; }
        public int Actions { get; private set; }

        public string PageId => "quest";
        public string TabTitle => FrostText.MenuTabTitles[2];
        public FrostAvatarCameraMode AvatarCameraMode => FrostAvatarCameraMode.Hidden;
        public string KeyHint => string.Empty;
        public bool HasUnsavedChanges => false;

        public VisualElement BuildView() => new VisualElement();
        public VisualElement BuildLeftOverlay() => null;
        public void OnOpened() => Opened++;
        public void OnClosed() { }
        public void Refresh() { }
        public void DiscardUnsavedChanges() { }

        public bool HandleInput(Keyboard keyboard)
        {
            if (keyboard.fKey.wasPressedThisFrame)
            {
                Actions++;
                return true;
            }

            return false;
        }
    }
}

