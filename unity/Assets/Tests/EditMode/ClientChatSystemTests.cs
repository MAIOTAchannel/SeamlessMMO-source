using System.Collections.Generic;
using System.Reflection;
using LiteNetLib.Utils;
using NUnit.Framework;
using UnityEngine;

/// <summary>
/// クライアント側のチャットログ保持（ガント 58 番）とパケット往復を検証するテスト。
/// 整形・連投制限・宛先の判定はサーバー側（backend/gateway/GatewayServer.Tests/ChatServiceTests.cs）で固定している。
/// </summary>
[TestFixture]
public class ClientChatSystemTests
{
    private readonly List<GameObject> _createdObjects = new();

    [SetUp]
    public void SetUp() => HudInputGate.IsComposingText = false;

    [TearDown]
    public void TearDown()
    {
        HudInputGate.IsComposingText = false;

        foreach (GameObject obj in _createdObjects)
        {
            if (obj != null)
                Object.DestroyImmediate(obj);
        }

        _createdObjects.Clear();
    }

    [Test]
    public void ChatMessage_IsAppendedWithAllFields()
    {
        ClientChatSystem system = CreateSystem();

        Send(system, ClientChatChannel.Say, "a", "こんにちは", "Zone_Default", isSystem: false);

        Assert.AreEqual(1, system.Lines.Count);
        ClientChatLine line = system.Lines[0];
        Assert.AreEqual(ClientChatChannel.Say, line.Channel);
        Assert.AreEqual(ClientChatLineKind.Chat, line.Kind);
        Assert.AreEqual("a", line.SenderUserId);
        Assert.AreEqual("Alice", line.SenderDisplayName);
        Assert.AreEqual("こんにちは", line.Text);
        Assert.AreEqual("Zone_Default", line.ZoneName);
        Assert.IsFalse(line.IsSystem);
    }

    [Test]
    public void SystemMessages_AreFlaggedAndKeepNoSender()
    {
        ClientChatSystem system = CreateSystem();

        Send(system, ClientChatChannel.Party, string.Empty, "パーティに所属していません。", "Zone_2", isSystem: true);

        Assert.IsTrue(system.Lines[0].IsSystem);
        Assert.AreEqual(ClientChatLineKind.System, system.Lines[0].Kind);
        Assert.AreEqual(string.Empty, system.Lines[0].SenderUserId);
    }

    [Test]
    public void Log_KeepsOnlyTheMostRecentLines()
    {
        ClientChatSystem system = CreateSystem();

        for (int i = 0; i < ClientChatSystem.MaxLines + 5; i++)
            Send(system, ClientChatChannel.Global, "a", $"m{i}", "Zone_Default", false);

        Assert.AreEqual(ClientChatSystem.MaxLines, system.Lines.Count);
        // 一番古い 5 件が押し出され、最新が末尾に残る。
        Assert.AreEqual("m5", system.Lines[0].Text);
        Assert.AreEqual($"m{ClientChatSystem.MaxLines + 4}", system.Lines[^1].Text);
    }

    [Test]
    public void ChatReceived_FiresForEveryMessage()
    {
        ClientChatSystem system = CreateSystem();
        int received = 0;
        system.ChatReceived += () => received++;

        Send(system, ClientChatChannel.Say, "a", "1", "Zone_Default", false);
        Send(system, ClientChatChannel.Say, "b", "2", "Zone_Default", false);

        Assert.AreEqual(2, received);
    }

    /// <summary>
    /// 自分の発言をローカルへ積まないことを確認します。表示順と内容をサーバー配信に
    /// 一本化するための決まりで、破ると自分にだけ二重表示される。
    /// </summary>
    [Test]
    public void SendChat_DoesNotAppendLocally()
    {
        ClientChatSystem system = CreateSystem();

        // Gateway 未接続でも例外を投げず、ログにも積まない。
        Assert.DoesNotThrow(() => system.SendChat(ClientChatChannel.Say, "hello"));

        Assert.AreEqual(0, system.Lines.Count);
    }

    [Test]
    public void SendChat_IgnoresBlankText()
    {
        ClientChatSystem system = CreateSystem();

        Assert.DoesNotThrow(() => system.SendChat(ClientChatChannel.Say, "   "));
        Assert.AreEqual(0, system.Lines.Count);
    }

    /// <summary>
    /// クライアント側の列挙が、サーバー側 ChatChannel の数値と一致していることを固定します。
    /// ずれると別チャンネルとして配信され、目視では原因が分かりにくい。
    /// </summary>
    [Test]
    public void ClientChatChannel_MatchesTheServerNumbering()
    {
        Assert.AreEqual(0, (int)ClientChatChannel.Say);
        Assert.AreEqual(1, (int)ClientChatChannel.Party);
        Assert.AreEqual(2, (int)ClientChatChannel.Global);
    }

    [Test]
    public void HudInputGate_DefaultsToNotComposing()
    {
        Assert.IsFalse(HudInputGate.IsComposingText);
    }

    [Test]
    public void ChatPackets_RoundTrip_AllFields()
    {
        ChatSendRequestPacket request = RoundTrip(new ChatSendRequestPacket
        {
            Channel = (int)ClientChatChannel.Party,
            Text = "集合しよう",
        });
        Assert.AreEqual((int)ClientChatChannel.Party, request.Channel);
        Assert.AreEqual("集合しよう", request.Text);

        ChatMessagePacket message = RoundTrip(new ChatMessagePacket
        {
            Channel = (int)ClientChatChannel.Say,
            SenderUserId = "a",
            SenderDisplayName = "Alice",
            Text = "やあ",
            ZoneName = "Zone_2",
            IsSystem = true,
        });
        Assert.AreEqual((int)ClientChatChannel.Say, message.Channel);
        Assert.AreEqual("a", message.SenderUserId);
        Assert.AreEqual("Alice", message.SenderDisplayName);
        Assert.AreEqual("やあ", message.Text);
        Assert.AreEqual("Zone_2", message.ZoneName);
        Assert.IsTrue(message.IsSystem);
    }

    [Test]
    public void ActivityLog_IsConvertedToAnActivityLineAndRaisesChatReceived()
    {
        ClientChatSystem system = CreateSystem();
        int received = 0;
        system.ChatReceived += () => received++;

        SendActivity(system, new ActivityLogPacket
        {
            Kind = (int)ActivityLogKind.Item,
            Label = "スライムゼリー",
            ItemName = "スライムゼリー",
            Amount = 2,
        });

        ClientChatLine line = system.Lines[0];
        Assert.AreEqual(ClientChatLineKind.Activity, line.Kind);
        Assert.AreEqual("スライムゼリー ×2", line.Text);
        Assert.AreEqual(1, received);
    }

    [Test]
    public void ActivityLogPacket_RoundTrips_AllFields()
    {
        ActivityLogPacket packet = RoundTrip(new ActivityLogPacket
        {
            Kind = (int)ActivityLogKind.Experience,
            Label = "経験値",
            ItemName = string.Empty,
            Amount = 125,
        });

        Assert.AreEqual((int)ActivityLogKind.Experience, packet.Kind);
        Assert.AreEqual("経験値", packet.Label);
        Assert.AreEqual(string.Empty, packet.ItemName);
        Assert.AreEqual(125, packet.Amount);
    }

    // -------------------------------------------------------------------------
    // ヘルパー
    // -------------------------------------------------------------------------

    private ClientChatSystem CreateSystem()
    {
        var obj = new GameObject("ClientChatSystem");
        _createdObjects.Add(obj);
        return obj.AddComponent<ClientChatSystem>();
    }

    private static void Send(
        ClientChatSystem system,
        ClientChatChannel channel,
        string senderUserId,
        string text,
        string zoneName,
        bool isSystem)
    {
        MethodInfo method = typeof(ClientChatSystem).GetMethod(
            "OnChatMessage",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(method);

        method.Invoke(system, new object[]
        {
            new ChatMessagePacket
            {
                Channel = (int)channel,
            SenderUserId = senderUserId,
            SenderDisplayName = senderUserId == "a" ? "Alice" : string.Empty,
                Text = text,
                ZoneName = zoneName,
                IsSystem = isSystem,
            },
        });
    }

    private static void SendActivity(ClientChatSystem system, ActivityLogPacket packet)
    {
        MethodInfo method = typeof(ClientChatSystem).GetMethod(
            "OnActivityLog",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(method);
        method.Invoke(system, new object[] { packet });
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
