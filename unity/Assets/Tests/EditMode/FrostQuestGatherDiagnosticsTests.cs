using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.UIElements;

[TestFixture]
public sealed class FrostQuestGatherDiagnosticsTests
{
    [Test]
    public void QuestTracker_TracksOnlyActiveAndCompletedAndBuildsDestinations()
    {
        var quests = new List<ClientQuestView>
        {
            new() { QuestId = "q_avail", Title = "未受注クエスト", Status = ClientQuestStatus.Available },
            new()
            {
                QuestId = "q_active",
                Title = "鉄鉱石を集める",
                Status = ClientQuestStatus.Active,
                NextObjective = "鉄鉱石を採取",
                Objectives =
                {
                    new() { Description = "鉄鉱石", Progress = 2, Required = 3 },
                    new() { Description = "繊維", Progress = 2, Required = 2 },
                },
            },
            new()
            {
                QuestId = "q_done",
                Title = "初回の依頼",
                Status = ClientQuestStatus.Completed,
                RequesterNodeId = AdventureWorldLayout.RequesterNodeId,
            },
            new() { QuestId = "q_claimed", Title = "完了済み", Status = ClientQuestStatus.Claimed },
        };

        List<FrostQuestEntryState> tracked = FrostQuestHudViewModel.BuildTracked(quests);
        Assert.That(tracked, Has.Count.EqualTo(2));

        Assert.That(tracked[0].Title, Is.EqualTo("鉄鉱石を集める"));
        Assert.That(tracked[0].StatusLabel, Is.EqualTo("進行中"));
        Assert.That(tracked[0].IsCompleted, Is.False);
        Assert.That(tracked[0].Objectives, Has.Count.EqualTo(2));
        Assert.That(tracked[0].Objectives[0].Satisfied, Is.False);
        Assert.That(tracked[0].Objectives[1].Satisfied, Is.True);
        Assert.That(tracked[0].MetaLines, Does.Contain("次: 鉄鉱石を採取"));
        Assert.That(tracked[0].MetaLines, Does.Contain("目的地: 草原"));

        Assert.That(tracked[1].Title, Is.EqualTo("初回の依頼"));
        Assert.That(tracked[1].StatusLabel, Is.EqualTo("達成"));
        Assert.That(tracked[1].IsCompleted, Is.True);
        Assert.That(tracked[1].MetaLines, Does.Contain("目的地: 村の依頼人"));
        Assert.That(tracked[1].MetaLines, Does.Contain("依頼人 NPC で E: 報告"));
    }

    [Test]
    public void QuestTracker_TailoringDestinationAndVisibility()
    {
        var tailoring = new ClientQuestView { Status = ClientQuestStatus.Active, NextObjective = "胴当てを装備する" };
        Assert.That(FrostQuestHudViewModel.DescribeDestination(tailoring), Is.EqualTo("村の仕立て台"));
        Assert.That(FrostQuestHudViewModel.ShouldShow(true, 1), Is.True);
        Assert.That(FrostQuestHudViewModel.ShouldShow(true, 0), Is.False);
        Assert.That(FrostQuestHudViewModel.ShouldShow(false, 2), Is.False);
    }

    [Test]
    public void GatherPrompt_FormatsActionAndFeedbackStates()
    {
        FrostGatherPromptState action = FrostGatherPromptViewModel.BuildAction("E", "薬草を採取");
        Assert.That(action.Visible, Is.True);
        Assert.That(action.ShowKey, Is.True);
        Assert.That(action.KeyLabel, Is.EqualTo("E"));
        Assert.That(action.Text, Is.EqualTo("薬草を採取"));

        FrostGatherPromptState feedback = FrostGatherPromptViewModel.BuildFeedback("採取が完了しました。");
        Assert.That(feedback.Visible, Is.True);
        Assert.That(feedback.ShowKey, Is.False);
        Assert.That(feedback.Text, Is.EqualTo("採取が完了しました。"));

        Assert.That(FrostGatherPromptViewModel.BuildAction("E", "").Visible, Is.False);
        Assert.That(FrostGatherPromptViewModel.BuildFeedback("").Visible, Is.False);
    }

    [Test]
    public void WorldInteractionPresenter_UpdatesFrostPromptOnFeedback()
    {
        var host = new GameObject("Frost gather prompt test");
        try
        {
            WorldInteractionPresenter presenter = host.AddComponent<WorldInteractionPresenter>();
            MethodInfo showFeedback = typeof(WorldInteractionPresenter).GetMethod(
                "ShowFeedback", BindingFlags.Instance | BindingFlags.NonPublic);
            showFeedback.Invoke(presenter, new object[] { "採取が完了しました。" });

            Assert.That(presenter.CurrentFrostPrompt.Visible, Is.True);
            Assert.That(presenter.CurrentFrostPrompt.ShowKey, Is.False);
            Assert.That(presenter.CurrentFrostPrompt.Text, Is.EqualTo("採取が完了しました。"));
        }
        finally
        {
            Object.DestroyImmediate(host);
        }
    }

    [Test]
    public void DiagnosticsViewModel_FormatsStates()
    {
        Assert.That(
            FrostDiagnosticsViewModel.Build(false, false, -1, 0, 0, 0f, 0),
            Is.EqualTo("接続: 未初期化\nPing: --"));

        string connected = FrostDiagnosticsViewModel.Build(true, true, 42, 2, 105, 80f, 30);
        Assert.That(connected, Does.Contain("接続: 接続中  Ping: 42 ms"));
        Assert.That(connected, Does.Contain("Zone: 2  Entity: 105"));
        Assert.That(connected, Does.Contain("受信範囲: 80 m / 30 人"));

        string unknownPing = FrostDiagnosticsViewModel.Build(true, false, -1, 0, 0, 50f, 10);
        Assert.That(unknownPing, Does.Contain("接続: 未接続  Ping: --"));
    }

    [Test]
    public void F4Layouts_LoadWithNamedElements()
    {
        Assert.That(FrostHudView.Load("FrostUI/Hud/FrostQuestHud", "quest-hud").Q("entries"), Is.Not.Null);
        VisualElement gather = FrostHudView.Load("FrostUI/Hud/FrostGatherPrompt", "gather-prompt");
        Assert.That(gather.Q<Label>("gather-key"), Is.Not.Null);
        Assert.That(gather.Q<Label>("gather-text"), Is.Not.Null);
        Assert.That(FrostHudView.Load("FrostUI/Hud/FrostDiagnostics", "diagnostics").Q<Label>("diagnostics-text"), Is.Not.Null);
    }

    [Test]
    public void Installer_InstallsF4FrostPresenters()
    {
        var host = new GameObject("Frost F4 installer test");
        try
        {
            Client client = host.AddComponent<Client>();
            ClientRuntimeFeatureInstaller.Install(client);

            Assert.That(host.GetComponent<FrostQuestHudPresenter>(), Is.Not.Null);
            Assert.That(host.GetComponent<FrostGatherPromptPresenter>(), Is.Not.Null);
            Assert.That(host.GetComponent<FrostDiagnosticsHudPresenter>(), Is.Not.Null);
        }
        finally
        {
            Object.DestroyImmediate(host);
        }
    }
}
