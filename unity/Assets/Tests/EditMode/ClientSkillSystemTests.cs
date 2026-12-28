using System.Collections.Generic;
using System.Reflection;
using LiteNetLib.Utils;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.UIElements;

/// <summary>
/// クライアント側のスキル状態保持と、パケットの往復変換を検証するテスト。
///
/// 解放判定とクールダウンのルールはサーバー側（backend/gateway/GatewayServer.Tests）で固定しているため、
/// ここでは「サーバーが送ってきた値をそのまま反映できているか」と、
/// 表示用のクールダウン減算だけを見る。
/// </summary>
[TestFixture]
public class ClientSkillSystemTests
{
    private readonly List<GameObject> _createdObjects = new();

    [TearDown]
    public void TearDown()
    {
        foreach (GameObject obj in _createdObjects)
        {
            if (obj != null)
                Object.DestroyImmediate(obj);
        }

        _createdObjects.Clear();
        if (FrostUiRoot.Instance != null)
            Object.DestroyImmediate(FrostUiRoot.Instance.gameObject);
    }

    // -------------------------------------------------------------------------
    // 状態の反映
    // -------------------------------------------------------------------------

    [Test]
    public void SkillState_CreatesTheSkillAndCopiesEveryField()
    {
        ClientSkillSystem system = CreateSystem();

        SendState(system, "skill_heal", "治癒", "傷を癒やす。", requiredLevel: 3, cooldown: 30f, unlocked: true, remaining: 12f);

        IReadOnlyList<ClientSkillView> skills = system.GetOrderedSkills();
        Assert.AreEqual(1, skills.Count);
        Assert.AreEqual("skill_heal", skills[0].SkillId);
        Assert.AreEqual("治癒", skills[0].Name);
        Assert.AreEqual("傷を癒やす。", skills[0].Description);
        Assert.AreEqual(3, skills[0].RequiredLevel);
        Assert.AreEqual(30f, skills[0].CooldownSeconds);
        Assert.IsTrue(skills[0].IsUnlocked);
        Assert.AreEqual(12f, skills[0].ServerRemainingCooldownSeconds);
    }

    [Test]
    public void GetOrderedSkills_PreservesFirstDeliveryOrder()
    {
        ClientSkillSystem system = CreateSystem();
        SendState(system, "b", "B", "", 1, 5f, true, 0f);
        SendState(system, "a", "A", "", 1, 5f, true, 0f);
        // 既存スキルの再配信では並びが変わらないこと。
        SendState(system, "b", "B", "", 1, 5f, true, 3f);

        IReadOnlyList<ClientSkillView> skills = system.GetOrderedSkills();
        Assert.AreEqual("b", skills[0].SkillId);
        Assert.AreEqual("a", skills[1].SkillId);
        Assert.AreEqual(3f, skills[0].ServerRemainingCooldownSeconds);
    }

    [Test]
    public void SkillState_ReflectsUnlockingWhenTheLevelRises()
    {
        ClientSkillSystem system = CreateSystem();
        SendState(system, "skill_dash", "疾走", "", 5, 15f, unlocked: false, remaining: 0f);
        Assert.IsFalse(system.GetOrderedSkills()[0].IsUnlocked);

        // レベルアップ後、サーバーが全スキルを配り直す想定。
        SendState(system, "skill_dash", "疾走", "", 5, 15f, unlocked: true, remaining: 0f);

        Assert.IsTrue(system.GetOrderedSkills()[0].IsUnlocked);
        Assert.AreEqual(1, system.GetOrderedSkills().Count, "同じ ID は重複して増えない。");
    }

    [Test]
    public void SkillsChanged_FiresOnEachStateUpdate()
    {
        ClientSkillSystem system = CreateSystem();
        int changes = 0;
        system.SkillsChanged += () => changes++;

        SendState(system, "a", "A", "", 1, 5f, true, 0f);
        SendState(system, "b", "B", "", 2, 5f, false, 0f);

        Assert.AreEqual(2, changes);
    }

    // -------------------------------------------------------------------------
    // 表示用クールダウン
    // -------------------------------------------------------------------------

    [Test]
    public void ComputeRemainingCooldown_SubtractsElapsedAndNeverGoesNegative()
    {
        Assert.AreEqual(5f, ClientSkillSystem.ComputeRemainingCooldown(5f, 0f));
        Assert.AreEqual(3f, ClientSkillSystem.ComputeRemainingCooldown(5f, 2f));
        Assert.AreEqual(0f, ClientSkillSystem.ComputeRemainingCooldown(5f, 5f));
        Assert.AreEqual(0f, ClientSkillSystem.ComputeRemainingCooldown(5f, 99f));
    }

    [Test]
    public void ComputeRemainingCooldown_IgnoresNegativeElapsedTime()
    {
        // 受信直後に時刻が巻き戻ったように見えても、残り秒が増えたりしない。
        Assert.AreEqual(5f, ClientSkillSystem.ComputeRemainingCooldown(5f, -3f));
    }

    [Test]
    public void GetDisplayRemainingCooldown_ReturnsZeroForNull()
    {
        ClientSkillSystem system = CreateSystem();

        Assert.AreEqual(0f, system.GetDisplayRemainingCooldown(null));
    }

    // -------------------------------------------------------------------------
    // スキルバーのスロット割り当て
    // -------------------------------------------------------------------------

    /// <summary>6枠の先頭と末尾が、対応する数字キー表示になる。</summary>
    [Test]
    public void DescribeSlotKey_MapsTheSixVisibleSlots()
    {
        Assert.AreEqual(6, FrostSkillBarViewModel.SlotCount);
        Assert.AreEqual("1", FrostSkillBarViewModel.FormatKeyLabel("Digit1"));
        Assert.AreEqual("6", FrostSkillBarViewModel.FormatKeyLabel("Digit6"));
    }

    [Test]
    public void BuildUi_CreatesSlotsWithConfiguredSize()
    {
        var presenterObject = new GameObject("FrostSkillBarHudPresenter");
        _createdObjects.Add(presenterObject);
        FrostSkillBarHudPresenter presenter = presenterObject.AddComponent<FrostSkillBarHudPresenter>();

        MethodInfo startMethod = typeof(FrostSkillBarHudPresenter).GetMethod(
            "Start",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(startMethod, "Start が見つかりません。");
        startMethod.Invoke(presenter, null);

        VisualElement skillBar = FrostUiRoot.Instance.GetLayer(FrostUiRoot.Layer.Hud).Q<VisualElement>("skill-bar");
        Assert.IsNotNull(skillBar, "スキルバーのルートが作られていません。");
        Assert.AreEqual(FrostSkillBarViewModel.SlotCount, skillBar.childCount);
        Assert.IsInstanceOf<FrostSkillOrb>(skillBar[0]);
    }

    // -------------------------------------------------------------------------
    // パケットの往復変換
    // -------------------------------------------------------------------------

    [Test]
    public void SkillStatePacket_RoundTrips_AllFields()
    {
        var packet = new SkillStatePacket
        {
            SkillId = "skill_power_strike",
            Name = "強撃",
            Description = "渾身の一撃を叩き込む。",
            RequiredLevel = 1,
            CooldownSeconds = 5f,
            IsUnlocked = true,
            RemainingCooldownSeconds = 2.5f,
        };

        SkillStatePacket received = RoundTrip(packet);

        Assert.AreEqual(packet.SkillId, received.SkillId);
        Assert.AreEqual(packet.Name, received.Name);
        Assert.AreEqual(packet.Description, received.Description);
        Assert.AreEqual(packet.RequiredLevel, received.RequiredLevel);
        Assert.AreEqual(packet.CooldownSeconds, received.CooldownSeconds);
        Assert.AreEqual(packet.IsUnlocked, received.IsUnlocked);
        Assert.AreEqual(packet.RemainingCooldownSeconds, received.RemainingCooldownSeconds);
    }

    [Test]
    public void SkillUseRequestPacket_RoundTrips_SkillId()
    {
        Assert.AreEqual("skill_heal", RoundTrip(new SkillUseRequestPacket { SkillId = "skill_heal" }).SkillId);
    }

    // -------------------------------------------------------------------------
    // ヘルパー
    // -------------------------------------------------------------------------

    private ClientSkillSystem CreateSystem()
    {
        var obj = new GameObject("ClientSkillSystem");
        _createdObjects.Add(obj);
        return obj.AddComponent<ClientSkillSystem>();
    }

    private static void SendState(
        ClientSkillSystem system,
        string skillId,
        string name,
        string description,
        int requiredLevel,
        float cooldown,
        bool unlocked,
        float remaining)
    {
        MethodInfo method = typeof(ClientSkillSystem).GetMethod(
            "OnSkillState",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(method, "OnSkillState が見つかりません。");

        method.Invoke(system, new object[]
        {
            new SkillStatePacket
            {
                SkillId = skillId,
                Name = name,
                Description = description,
                RequiredLevel = requiredLevel,
                CooldownSeconds = cooldown,
                IsUnlocked = unlocked,
                RemainingCooldownSeconds = remaining,
            },
        });
    }

    private static T RoundTrip<T>(T packet) where T : class, new()
    {
        var processor = new NetPacketProcessor();
        var writer = new NetDataWriter();

        processor.Write(writer, packet);

        var reader = new NetDataReader(writer.Data, 0, writer.Length);
        T received = null;

        processor.SubscribeReusable<T>(h => { received = h; });
        processor.ReadAllPackets(reader);

        Assert.IsNotNull(received);
        return received;
    }
}
