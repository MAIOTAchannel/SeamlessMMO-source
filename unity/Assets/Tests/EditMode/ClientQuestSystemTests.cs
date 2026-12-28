using System.Collections.Generic;
using System.Reflection;
using LiteNetLib.Utils;
using NUnit.Framework;
using UnityEngine;

/// <summary>
/// クライアント側のクエスト状態保持（ガント 46 番）と、パケットの往復変換を検証するテスト。
/// ガント 49 番「クエストの検証」の Unity 側自動化部分にあたる。
///
/// 進行の判定はサーバー側（backend/gateway/GatewayServer.Tests）で固定しているため、
/// ここでは「サーバーが送ってきた値をそのまま反映できているか」だけを見る。
/// </summary>
[TestFixture]
public class ClientQuestSystemTests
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
    }

    // -------------------------------------------------------------------------
    // 状態の反映
    // -------------------------------------------------------------------------

    [Test]
    public void QuestState_CreatesTheQuestAndSizesItsObjectiveList()
    {
        ClientQuestSystem system = CreateSystem();

        SendState(system, "q_a", ClientQuestStatus.Active, objectiveCount: 2, title: "討伐", rewardExperience: 100);

        IReadOnlyList<ClientQuestView> quests = system.GetOrderedQuests();
        Assert.AreEqual(1, quests.Count);
        Assert.AreEqual("q_a", quests[0].QuestId);
        Assert.AreEqual(ClientQuestStatus.Active, quests[0].Status);
        Assert.AreEqual("討伐", quests[0].Title);
        Assert.AreEqual(100, quests[0].RewardExperience);
        Assert.AreEqual(2, quests[0].Objectives.Count);
    }

    [Test]
    public void QuestObjectiveState_FillsTheMatchingIndex()
    {
        ClientQuestSystem system = CreateSystem();
        SendState(system, "q_a", ClientQuestStatus.Active, objectiveCount: 2);

        SendObjective(system, "q_a", index: 1, description: "ガーディアンを倒す", progress: 1, required: 3);

        ClientQuestView.Objective objective = system.GetOrderedQuests()[0].Objectives[1];
        Assert.AreEqual("ガーディアンを倒す", objective.Description);
        Assert.AreEqual(1, objective.Progress);
        Assert.AreEqual(3, objective.Required);
        Assert.IsFalse(objective.IsSatisfied);
    }

    [Test]
    public void Objective_IsSatisfiedOnlyWhenProgressReachesRequired()
    {
        ClientQuestSystem system = CreateSystem();
        SendState(system, "q_a", ClientQuestStatus.Active, objectiveCount: 1);

        SendObjective(system, "q_a", 0, "スライムを倒す", progress: 4, required: 5);
        Assert.IsFalse(system.GetOrderedQuests()[0].Objectives[0].IsSatisfied);

        SendObjective(system, "q_a", 0, "スライムを倒す", progress: 5, required: 5);
        Assert.IsTrue(system.GetOrderedQuests()[0].Objectives[0].IsSatisfied);
    }

    [Test]
    public void QuestObjectiveState_IgnoresOutOfRangeAndUnknownQuests()
    {
        ClientQuestSystem system = CreateSystem();
        SendState(system, "q_a", ClientQuestStatus.Active, objectiveCount: 1);

        Assert.DoesNotThrow(() => SendObjective(system, "q_a", index: 5, description: "x", progress: 1, required: 1));
        Assert.DoesNotThrow(() => SendObjective(system, "q_missing", index: 0, description: "x", progress: 1, required: 1));
        Assert.AreEqual(1, system.GetOrderedQuests()[0].Objectives.Count);
    }

    [Test]
    public void QuestState_ResizingShrinksTheObjectiveListWithoutLosingTheQuest()
    {
        ClientQuestSystem system = CreateSystem();
        SendState(system, "q_a", ClientQuestStatus.Active, objectiveCount: 3);

        SendState(system, "q_a", ClientQuestStatus.Completed, objectiveCount: 1);

        ClientQuestView view = system.GetOrderedQuests()[0];
        Assert.AreEqual(ClientQuestStatus.Completed, view.Status);
        Assert.AreEqual(1, view.Objectives.Count);
    }

    [Test]
    public void GetOrderedQuests_PreservesFirstDeliveryOrder()
    {
        ClientQuestSystem system = CreateSystem();
        SendState(system, "q_b", ClientQuestStatus.Available, objectiveCount: 1);
        SendState(system, "q_a", ClientQuestStatus.Available, objectiveCount: 1);
        // 既存クエストの再配信では並びが変わらないこと。
        SendState(system, "q_b", ClientQuestStatus.Active, objectiveCount: 1);

        IReadOnlyList<ClientQuestView> quests = system.GetOrderedQuests();
        Assert.AreEqual("q_b", quests[0].QuestId);
        Assert.AreEqual("q_a", quests[1].QuestId);
    }

    [Test]
    public void QuestsChanged_FiresOnStateAndObjectiveUpdates()
    {
        ClientQuestSystem system = CreateSystem();
        int changes = 0;
        system.QuestsChanged += () => changes++;

        SendState(system, "q_a", ClientQuestStatus.Active, objectiveCount: 1);
        SendObjective(system, "q_a", 0, "倒す", 1, 5);

        Assert.AreEqual(2, changes);
    }

    [Test]
    public void QuestTracker_OnlyReturnsAcceptedActiveAndCompletedQuests()
    {
        ClientQuestSystem system = CreateSystem();
        SendState(system, "available", ClientQuestStatus.Available, 0, title: "available");
        SendState(system, "active", ClientQuestStatus.Active, 0, title: "active");
        SendState(system, "completed", ClientQuestStatus.Completed, 0, title: "completed");
        SendState(system, "claimed", ClientQuestStatus.Claimed, 0, title: "claimed");

        List<FrostQuestEntryState> tracked = FrostQuestHudViewModel.BuildTracked(system.GetOrderedQuests());

        CollectionAssert.AreEqual(new[] { "active", "completed" },
            tracked.ConvertAll(entry => entry.Title));
    }

    [Test]
    public void RewardGranted_UpdatesTotalExperienceAndRaisesTheEvent()
    {
        ClientQuestSystem system = CreateSystem();
        string grantedQuestId = null;
        long grantedExperience = 0;
        system.RewardGranted += (questId, experience) =>
        {
            grantedQuestId = questId;
            grantedExperience = experience;
        };

        Invoke(system, "OnQuestRewardGranted", new QuestRewardGrantedPacket
        {
            QuestId = "q_a",
            Experience = 150,
            TotalExperience = 250,
        });

        Assert.AreEqual("q_a", grantedQuestId);
        Assert.AreEqual(150, grantedExperience);
        Assert.AreEqual(250, system.TotalExperience);
    }

    // -------------------------------------------------------------------------
    // パケットの往復変換
    // -------------------------------------------------------------------------

    [Test]
    public void QuestStatePacket_RoundTrips_AllFields()
    {
        var packet = new QuestStatePacket
        {
            QuestId = "q_border_patrol",
            Status = (int)ClientQuestStatus.Completed,
            Title = "国境巡回",
            Summary = "Zone_2 へ行き、ガーディアンを倒す。",
            ObjectiveCount = 2,
            RewardExperience = 200,
            CanAccept = false,
            CanAbandon = false,
            UnavailableReason = "準備を報告する",
            RequesterNodeId = "trail_village_requester",
            NextObjective = "守護者を倒す",
        };

        QuestStatePacket received = RoundTrip(packet);

        Assert.AreEqual(packet.QuestId, received.QuestId);
        Assert.AreEqual(packet.Status, received.Status);
        Assert.AreEqual(packet.Title, received.Title);
        Assert.AreEqual(packet.Summary, received.Summary);
        Assert.AreEqual(packet.ObjectiveCount, received.ObjectiveCount);
        Assert.AreEqual(packet.RewardExperience, received.RewardExperience);
        Assert.AreEqual(packet.CanAccept, received.CanAccept);
        Assert.AreEqual(packet.CanAbandon, received.CanAbandon);
        Assert.AreEqual(packet.UnavailableReason, received.UnavailableReason);
        Assert.AreEqual(packet.RequesterNodeId, received.RequesterNodeId);
        Assert.AreEqual(packet.NextObjective, received.NextObjective);
    }

    [Test]
    public void QuestObjectiveStatePacket_RoundTrips_AllFields()
    {
        var packet = new QuestObjectiveStatePacket
        {
            QuestId = "q_slime_hunt",
            ObjectiveIndex = 1,
            Description = "スライムを倒す",
            Progress = 3,
            Required = 5,
        };

        QuestObjectiveStatePacket received = RoundTrip(packet);

        Assert.AreEqual(packet.QuestId, received.QuestId);
        Assert.AreEqual(packet.ObjectiveIndex, received.ObjectiveIndex);
        Assert.AreEqual(packet.Description, received.Description);
        Assert.AreEqual(packet.Progress, received.Progress);
        Assert.AreEqual(packet.Required, received.Required);
    }

    [Test]
    public void QuestRequestPackets_RoundTrip_QuestId()
    {
        Assert.AreEqual("q_a", RoundTrip(new QuestAcceptRequestPacket { QuestId = "q_a" }).QuestId);
        Assert.AreEqual("q_b", RoundTrip(new QuestAbandonRequestPacket { QuestId = "q_b" }).QuestId);
        Assert.AreEqual("q_c", RoundTrip(new QuestClaimRequestPacket { QuestId = "q_c" }).QuestId);
    }

    [Test]
    public void QuestKillEventPacket_RoundTrips_AllFields()
    {
        var packet = new QuestKillEventPacket
        {
            SessionId = "session-1",
            EnemyId = "enemy_trail_guardian",
            ExperienceReward = 30,
            ZoneInstanceId = "zone-instance-1",
            EnemyEntityId = 901,
            SpawnGeneration = 4,
            GuardianPlayerSequence = 7,
            GuardianPlayerStreamId = "test-player-stream",
        };

        QuestKillEventPacket received = RoundTrip(packet);

        Assert.AreEqual(packet.SessionId, received.SessionId);
        Assert.AreEqual(packet.EnemyId, received.EnemyId);
        Assert.AreEqual(packet.ExperienceReward, received.ExperienceReward);
        Assert.AreEqual(packet.ZoneInstanceId, received.ZoneInstanceId);
        Assert.AreEqual(packet.EnemyEntityId, received.EnemyEntityId);
        Assert.AreEqual(packet.SpawnGeneration, received.SpawnGeneration);
        Assert.AreEqual(packet.GuardianPlayerSequence, received.GuardianPlayerSequence);
        Assert.AreEqual(packet.GuardianPlayerStreamId, received.GuardianPlayerStreamId);
    }

    /// <summary>
    /// クライアント側の状態列挙が、サーバー側 QuestStatus の数値と一致していることを固定します。
    /// ずれると HUD だけが誤った状態を表示するため、目視では気付きにくい。
    /// </summary>
    [Test]
    public void ClientQuestStatus_MatchesTheServerNumbering()
    {
        Assert.AreEqual(0, (int)ClientQuestStatus.Available);
        Assert.AreEqual(1, (int)ClientQuestStatus.Active);
        Assert.AreEqual(2, (int)ClientQuestStatus.Completed);
        Assert.AreEqual(3, (int)ClientQuestStatus.Claimed);
    }

    // -------------------------------------------------------------------------
    // ヘルパー
    // -------------------------------------------------------------------------

    private ClientQuestSystem CreateSystem()
    {
        var obj = new GameObject("ClientQuestSystem");
        _createdObjects.Add(obj);
        return obj.AddComponent<ClientQuestSystem>();
    }

    private static void SendState(
        ClientQuestSystem system,
        string questId,
        ClientQuestStatus status,
        int objectiveCount,
        string title = "",
        int rewardExperience = 0)
    {
        Invoke(system, "OnQuestState", new QuestStatePacket
        {
            QuestId = questId,
            Status = (int)status,
            Title = title,
            Summary = string.Empty,
            ObjectiveCount = objectiveCount,
            RewardExperience = rewardExperience,
        });
    }

    private static void SendObjective(
        ClientQuestSystem system,
        string questId,
        int index,
        string description,
        int progress,
        int required)
    {
        Invoke(system, "OnQuestObjectiveState", new QuestObjectiveStatePacket
        {
            QuestId = questId,
            ObjectiveIndex = index,
            Description = description,
            Progress = progress,
            Required = required,
        });
    }

    private static void Invoke(ClientQuestSystem system, string methodName, object packet)
    {
        MethodInfo method = typeof(ClientQuestSystem).GetMethod(
            methodName,
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(method, $"{methodName} が見つかりません。");
        method.Invoke(system, new[] { packet });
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
