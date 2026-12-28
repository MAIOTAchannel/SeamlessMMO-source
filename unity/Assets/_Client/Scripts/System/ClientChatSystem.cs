using System;
using System.Collections.Generic;
using LiteNetLib;
using LiteNetLib.Utils;
using UnityEngine;

/// <summary>チャットの経路。Gateway 側の ChatChannel と数値を一致させること。</summary>
public enum ClientChatChannel
{
    /// <summary>同じゾーンにいる全員へ。ゾーンをまたぐと届かない。</summary>
    Say = 0,
    /// <summary>所属パーティ全員へ。別ゾーンにいても届く。</summary>
    Party = 1,
    /// <summary>接続中の全員へ。</summary>
    Global = 2,
}

/// <summary>受信ログの表示種別。ChatReceived はすべての種別で発火します。</summary>
public enum ClientChatLineKind { Chat = 0, System = 1, Activity = 2 }

/// <summary>受信済みチャット 1 行。すべてサーバーから配信された値。</summary>
public sealed class ClientChatLine
{
    public ClientChatLineKind Kind;
    public ClientChatChannel Channel;
    public string SenderUserId = string.Empty;
    public string SenderDisplayName = string.Empty;
    public string Text = string.Empty;
    public string ZoneName = string.Empty;
    public bool IsSystem;
}

/// <summary>
/// チャットの受信ログを保持し、送信要求を出すクライアント側システム（ガント 58 番）。
///
/// **自分の発言もローカルには積まない**。サーバーが返してくる配信だけを唯一の情報源にすることで、
/// 表示順と内容がサーバーと必ず一致する。仕様は docs/chat-system-spec.md 第 5〜6 章に対応する。
/// </summary>
public class ClientChatSystem : MonoBehaviour, INetworkPacketHandler
{
    /// <summary>画面に残す最大行数（仕様 6 章）。</summary>
    public const int MaxLines = 30;

    private readonly List<ClientChatLine> _lines = new();

    /// <summary>受信済みチャット（古い順）。</summary>
    public IReadOnlyList<ClientChatLine> Lines => _lines;

    /// <summary>新しい行が届いたときに発火します。</summary>
    public event Action ChatReceived;

    /// <summary>
    /// シーンロード後、Client が存在し ClientChatSystem が未追加であれば Client の GameObject へ自己追加します。
    /// </summary>
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Bootstrap()
    {
        Client client = FindFirstObjectByType<Client>();
        if (client == null || client.TradeProofEnabled || client.GetComponent<ClientChatSystem>() != null)
            return;

        client.gameObject.AddComponent<ClientChatSystem>();
    }

    private void Awake() => RegisterWithNetworkManager();

    private void Start() => RegisterWithNetworkManager();

    private void RegisterWithNetworkManager()
    {
        FindFirstObjectByType<Client>()?.AddPacketHandler(this);
    }

    /// <summary>
    /// チャット配信の受信先として自身を登録します。
    /// </summary>
    /// <param name="processor">パケットを処理するプロセッサ。</param>
    public void RegisterPacketHandlers(NetPacketProcessor processor)
    {
        processor.SubscribeReusable<ChatMessagePacket>(OnChatMessage);
        processor.SubscribeReusable<ActivityLogPacket>(OnActivityLog);
    }

    private void OnChatMessage(ChatMessagePacket packet)
    {
        _lines.Add(new ClientChatLine
        {
            Kind = packet.IsSystem ? ClientChatLineKind.System : ClientChatLineKind.Chat,
            Channel = (ClientChatChannel)packet.Channel,
            SenderUserId = packet.SenderUserId,
            SenderDisplayName = packet.SenderDisplayName,
            Text = packet.Text,
            ZoneName = packet.ZoneName,
            IsSystem = packet.IsSystem,
        });

        while (_lines.Count > MaxLines)
            _lines.RemoveAt(0);

        ChatReceived?.Invoke();
    }

    private void OnActivityLog(ActivityLogPacket packet)
    {
        _lines.Add(new ClientChatLine
        {
            Kind = ClientChatLineKind.Activity,
            Channel = ClientChatChannel.Say,
            SenderUserId = string.Empty,
            SenderDisplayName = string.Empty,
            Text = (ActivityLogKind)packet.Kind == ActivityLogKind.Experience
                ? $"{packet.Label} +{packet.Amount}"
                : $"{packet.Label} ×{packet.Amount}",
            ZoneName = string.Empty,
            IsSystem = false,
        });

        while (_lines.Count > MaxLines)
            _lines.RemoveAt(0);

        ChatReceived?.Invoke();
    }

    /// <summary>
    /// チャットの送信を要求します。空文字は送りません（サーバー側でも破棄されます）。
    /// </summary>
    /// <param name="channel">送信先チャンネル。</param>
    /// <param name="text">本文。整形と長さの判定はサーバー側で行われます。</param>
    public void SendChat(ClientChatChannel channel, string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;

        Client client = FindFirstObjectByType<Client>();
        NetPeer gatewayPeer = client != null ? client.NetManager?.FirstPeer : null;
        if (client == null || gatewayPeer == null)
        {
            Debug.LogWarning("[ClientChatSystem] Gateway へ未接続のため、チャットを送れません。");
            return;
        }

        client.SendControlPacket(gatewayPeer, new ChatSendRequestPacket
        {
            Channel = (int)channel,
            Text = text,
        });
    }
}
