using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.UIElements;

[TestFixture]
public sealed class FrostChatHudTests
{
    [TestCase(0, ClientChatLineKind.Chat, true)]
    [TestCase(0, ClientChatLineKind.System, true)]
    [TestCase(0, ClientChatLineKind.Activity, true)]
    [TestCase(1, ClientChatLineKind.Chat, true)]
    [TestCase(1, ClientChatLineKind.System, true)]
    [TestCase(1, ClientChatLineKind.Activity, false)]
    [TestCase(2, ClientChatLineKind.Chat, false)]
    [TestCase(2, ClientChatLineKind.System, false)]
    [TestCase(2, ClientChatLineKind.Activity, true)]
    public void ShouldDisplayLine_FiltersByKind(int filterIndex, ClientChatLineKind kind, bool expected)
        => Assert.That(FrostChatViewModel.ShouldDisplayLine(kind, filterIndex), Is.EqualTo(expected));

    [Test]
    public void FilterNavigation_NormalizesAndCycles()
    {
        Assert.That(FrostChatViewModel.NormalizeFilterIndex(-2f), Is.EqualTo(0));
        Assert.That(FrostChatViewModel.NormalizeFilterIndex(9f), Is.EqualTo(2));
        Assert.That(FrostChatViewModel.NextFilterIndex(0), Is.EqualTo(1));
        Assert.That(FrostChatViewModel.NextFilterIndex(1), Is.EqualTo(2));
        Assert.That(FrostChatViewModel.NextFilterIndex(2), Is.EqualTo(0));
        Assert.That(FrostChatViewModel.FormatFilterLabel(0), Is.EqualTo("表示: すべて"));
        Assert.That(FrostChatViewModel.FormatFilterLabel(1), Is.EqualTo("表示: チャット"));
        Assert.That(FrostChatViewModel.FormatFilterLabel(2), Is.EqualTo("表示: ログ"));
    }

    [Test]
    public void BuildLine_FormatsChannelsZoneSystemAndActivity()
    {
        FrostChatLineState say = FrostChatViewModel.BuildLine(new ClientChatLine
        {
            Kind = ClientChatLineKind.Chat,
            Channel = ClientChatChannel.Say,
            SenderDisplayName = "miota",
            ZoneName = "始まりの町",
            Text = "こんにちは",
        });
        Assert.That(say.Tone, Is.EqualTo(FrostChatLineTone.Say));
        Assert.That(say.Prefix, Is.EqualTo("[周囲] miota@始まりの町: "));
        Assert.That(say.Body, Is.EqualTo("こんにちは"));

        FrostChatLineState party = FrostChatViewModel.BuildLine(new ClientChatLine
        {
            Kind = ClientChatLineKind.Chat,
            Channel = ClientChatChannel.Party,
            SenderDisplayName = "",
            Text = "行くよ",
        });
        Assert.That(party.Tone, Is.EqualTo(FrostChatLineTone.Party));
        Assert.That(party.Prefix, Is.EqualTo("[パーティ] 冒険者: "));

        FrostChatLineState global = FrostChatViewModel.BuildLine(new ClientChatLine
        {
            Kind = ClientChatLineKind.Chat,
            Channel = ClientChatChannel.Global,
            SenderDisplayName = "sora",
            Text = "募集",
        });
        Assert.That(global.Tone, Is.EqualTo(FrostChatLineTone.Global));
        Assert.That(global.Prefix, Is.EqualTo("[全体] sora: "));

        FrostChatLineState system = FrostChatViewModel.BuildLine(new ClientChatLine
        {
            Kind = ClientChatLineKind.System,
            Text = "接続しました",
        });
        Assert.That(system.Tone, Is.EqualTo(FrostChatLineTone.System));
        Assert.That(system.Prefix, Is.EqualTo("[システム] "));

        FrostChatLineState activity = FrostChatViewModel.BuildLine(new ClientChatLine
        {
            Kind = ClientChatLineKind.Activity,
            Text = "薬草 ×1",
        });
        Assert.That(activity.Tone, Is.EqualTo(FrostChatLineTone.Activity));
        Assert.That(activity.Prefix, Is.EqualTo("[ログ] "));
    }

    [Test]
    public void LatestZoneName_ReturnsMostRecentSayZone()
    {
        var lines = new List<ClientChatLine>
        {
            new() { Kind = ClientChatLineKind.Chat, Channel = ClientChatChannel.Say, ZoneName = "草原" },
            new() { Kind = ClientChatLineKind.Activity, Text = "EXP +10" },
            new() { Kind = ClientChatLineKind.Chat, Channel = ClientChatChannel.Say, ZoneName = "始まりの町" },
            new() { Kind = ClientChatLineKind.Chat, Channel = ClientChatChannel.Global, ZoneName = "別ゾーン" },
        };
        Assert.That(FrostChatViewModel.LatestZoneName(lines), Is.EqualTo("始まりの町"));
    }

    [Test]
    public void ComposeBuffer_HandlesTextBackspaceLimitsChannelsAndImeGuard()
    {
        var buffer = new FrostChatComposeBuffer();
        Assert.That(buffer.Channel, Is.EqualTo(ClientChatChannel.Say));

        buffer.CycleChannel();
        Assert.That(buffer.Channel, Is.EqualTo(ClientChatChannel.Party));
        buffer.CycleChannel();
        Assert.That(buffer.Channel, Is.EqualTo(ClientChatChannel.Global));
        buffer.CycleChannel();
        Assert.That(buffer.Channel, Is.EqualTo(ClientChatChannel.Say));

        buffer.AppendChar('あ');
        buffer.AppendChar('\n');
        buffer.SetComposition("い");
        Assert.That(buffer.HasComposition, Is.True);
        Assert.That(buffer.BuildDisplayText(), Is.EqualTo("あ<u>い</u>|"));
        Assert.That(buffer.ConsumeCommandKeysThisUpdate(hasCommandKey: true), Is.True);

        // 変換確定のフレームでは Enter を送信にせず、次のフレームの Enter から送信できる。
        buffer.SetComposition(string.Empty);
        Assert.That(buffer.ConsumeCommandKeysThisUpdate(hasCommandKey: true), Is.True);
        Assert.That(buffer.ConsumeCommandKeysThisUpdate(hasCommandKey: true), Is.False);

        Assert.That(buffer.Backspace(), Is.True);
        Assert.That(buffer.CommittedText, Is.Empty);
        Assert.That(buffer.Backspace(), Is.False);

        for (int i = 0; i < FrostChatComposeBuffer.MaxLength + 10; i++)
            buffer.AppendChar('a');
        Assert.That(buffer.CommittedText.Length, Is.EqualTo(FrostChatComposeBuffer.MaxLength));
    }

    [Test]
    public void ChatLayout_LoadsWithNamedElements()
    {
        VisualElement view = FrostHudView.Load("FrostUI/Hud/FrostChat", "chat");
        Assert.That(view, Is.Not.Null);
        Assert.That(view.Q<Label>("tab-say"), Is.Not.Null);
        Assert.That(view.Q<Label>("tab-party"), Is.Not.Null);
        Assert.That(view.Q<Label>("tab-global"), Is.Not.Null);
        Assert.That(view.Q<Label>("filter"), Is.Not.Null);
        Assert.That(view.Q("lines"), Is.Not.Null);
        Assert.That(view.Q("compose"), Is.Not.Null);
    }

    [Test]
    public void Installer_InstallsFrostChatHudPresenter()
    {
        var frostHost = new GameObject("Frost chat installer test");
        try
        {
            Client client = frostHost.AddComponent<Client>();
            ClientRuntimeFeatureInstaller.Install(client);
            Assert.That(frostHost.GetComponent<FrostChatHudPresenter>(), Is.Not.Null);
        }
        finally
        {
            Object.DestroyImmediate(frostHost);
        }
    }
}
