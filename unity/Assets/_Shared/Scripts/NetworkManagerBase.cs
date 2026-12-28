// NetworkManagerBase.cs
using LiteNetLib;
using LiteNetLib.Utils;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

/// <summary>
/// ネットワーク通信の基盤となる抽象クラス。サーバー側およびクライアント側の共通処理を提供します。
/// </summary>
public abstract class NetworkManagerBase : MonoBehaviour
{
    public const byte GameplayChannel = 0;
    public const byte ControlChannel = 1;
    public const byte MovementSnapshotChannel = 2;
    public const byte ZoneEventChannel = 3;
    public const byte ChannelCount = 3;
    public const byte ZoneServerChannelCount = 4;

    private static readonly MethodInfo WritePacketGenericMethod =
        typeof(NetworkManagerBase).GetMethod(
            nameof(WritePacketGeneric),
            BindingFlags.Instance | BindingFlags.NonPublic);

    // パケットオブジェクトの型ごとに最適化された書き込みメソッドをキャッシュする辞書
    private readonly Dictionary<System.Type, MethodInfo> writePacketMethods = new();
    private readonly List<INetworkPacketHandler> pendingHandlers = new();
    private readonly HashSet<INetworkPacketHandler> registeredHandlers = new();
    protected EventBasedNetListener listener;
    protected NetManager netManager;
    protected NetDataWriter writer;
    protected NetPacketProcessor processor;
    protected NetDataWriter zoneEventWriter;
    protected NetPacketProcessor zoneEventProcessor;
    private ulong zoneEventInboundHash;
    private ulong zoneEventOtherHash;

    /// <summary>
    /// オブジェクトの初期化処理。LiteNetLibの基本コンポーネントを準備する。
    /// </summary>
    // Null means statistics or network manager is unavailable, never a fabricated zero.
    public NetStatistics AuditNetworkStatistics => netManager != null && netManager.EnableStatistics ? netManager.Statistics : null;
    public int? AuditConnectedPeerCount => netManager?.ConnectedPeersCount;
    public virtual int? AuditPlayerCount => null;

    protected virtual void Awake()
    {
        listener = new EventBasedNetListener();
        netManager = new NetManager(listener);
        writer = new NetDataWriter();
        processor = new NetPacketProcessor();

        listener.NetworkReceiveEvent += (fromPeer, dataReader, channel, deliveryMethod) =>
        {
            if (channel == ZoneEventChannel)
            {
                if (deliveryMethod != DeliveryMethod.ReliableOrdered || zoneEventProcessor == null)
                    throw new System.InvalidOperationException("Channel-3 is not configured for this manager.");
                zoneEventProcessor.ReadAllPackets(dataReader, fromPeer);
                return;
            }
            if (IsZoneEventWirePacket(dataReader))
                return;
            processor.ReadAllPackets(dataReader, fromPeer);
        };

        // 子クラスでイベントハンドラを登録するためのメソッドを呼ぶ
        RegisterEvents();
    }

    /// <summary>
    /// コンポーネントの開始処理を行います。保留中のパケットハンドラーを登録します。
    /// </summary>
    protected virtual void Start()
    {
        RegisterPendingPacketHandlers();
    }

    /// <summary>
    /// 毎フレームの更新処理。ネットワークイベントのポーリングを行います。
    /// </summary>
    protected virtual void Update()
    {
        netManager?.PollEvents();
    }

    /// <summary>
    /// オブジェクト破棄時の処理。ネットワークマネージャーを停止します。
    /// </summary>
    protected virtual void OnDestroy()
    {
        netManager?.Stop();
    }

    /// <summary>
    /// 新しいパケットハンドラーを追加。準備ができていない場合は保留リストに追加。
    /// </summary>
    /// <param name="handler">追加するパケットハンドラー</param>
    public void AddPacketHandler(INetworkPacketHandler handler)
    {
        if (handler == null)
        {
            return;
        }

        if (processor == null)
        {
            pendingHandlers.Add(handler);
            return;
        }

        RegisterPacketHandler(handler);
    }

    /// <summary>
    /// 保留中のすべてのパケットハンドラーをプロセッサに一括登録。
    /// </summary>
    private void RegisterPendingPacketHandlers()
    {
        for (int i = 0; i < pendingHandlers.Count; i++)
        {
            RegisterPacketHandler(pendingHandlers[i]);
        }

        pendingHandlers.Clear();
    }

    /// <summary>
    /// パケットハンドラーを登録。
    /// </summary>
    /// <param name="handler">登録するパケットハンドラー</param>
    private void RegisterPacketHandler(INetworkPacketHandler handler)
    {
        if (registeredHandlers.Add(handler))
        {
            handler.RegisterPacketHandlers(processor);
            if (handler is Object handlerObject)
            {
                Debug.Log($"{GetType().Name} registered packet handler: {handlerObject.name} ({handler.GetType().Name})");
            }
            else
            {
                Debug.Log($"{GetType().Name} registered packet handler: {handler.GetType().Name}");
            }
        }
    }

    /// <summary>
    /// ServerとClientで異なるイベント処理を実装するための抽象メソッド。
    /// </summary>
    protected abstract void RegisterEvents();



    /// <summary>
    /// 外部からネットワークリスナーにアクセスするためのプロパティ。
    /// </summary>
    public EventBasedNetListener NetListener => listener;

    /// <summary>
    /// 外部からネットワークマネージャーにアクセスするためのプロパティ。
    /// </summary>
    public NetManager NetManager => netManager;

    /// <summary>
    /// 外部からパケットプロセッサにアクセスするためのプロパティ。
    /// </summary>
    public NetPacketProcessor Processor => processor;

    protected void ConfigureZoneEventProcessor(NetPacketProcessor value, ulong inboundHash, ulong otherHash)
    {
        zoneEventProcessor = value ?? throw new System.ArgumentNullException(nameof(value));
        if (inboundHash == 0 || otherHash == 0 || inboundHash == otherHash)
            throw new System.ArgumentOutOfRangeException(nameof(inboundHash));
        zoneEventInboundHash = inboundHash;
        zoneEventOtherHash = otherHash;
        zoneEventWriter = new NetDataWriter();
    }

    protected bool TrySendZoneEventPacket<T>(NetPeer peer, T packet) where T : class, new()
    {
        if (peer == null || packet == null || zoneEventProcessor == null || zoneEventWriter == null)
            return false;
        zoneEventWriter.Reset();
        zoneEventProcessor.Write(zoneEventWriter, packet);
        if (zoneEventWriter.Length > Seamless.Networking.BoundedEventChannelCapacity.MaximumSerializedBytes)
            return false;
        peer.Send(zoneEventWriter, ZoneEventChannel, DeliveryMethod.ReliableOrdered);
        return true;
    }

    private bool IsZoneEventWirePacket(NetDataReader reader)
    {
        if (reader == null || reader.AvailableBytes < sizeof(ulong)) return false;
        ulong hash = reader.PeekULong();
        return hash == zoneEventInboundHash || hash == zoneEventOtherHash;
    }

    /// <summary>
    /// 型付き制御パケットをチャンネル 1 (Control) で ReliableOrdered 送信します。
    /// </summary>
    /// <typeparam name="T">パケット型</typeparam>
    /// <param name="peer">送信先 peer</param>
    /// <param name="packet">送信するパケット</param>
    public void SendControlPacket<T>(NetPeer peer, T packet) where T : class, new()
    {
        writer.Reset();
        processor.Write(writer, packet);
        peer.Send(writer, ControlChannel, DeliveryMethod.ReliableOrdered);
    }

    /// <summary>movement snapshot のラッパーを専用チャンネルで Sequenced（非信頼・最新値優先）送信します。</summary>
    public void SendMovementSnapshotPacket<T>(NetPeer peer, T packet) where T : class, new()
    {
        if (peer == null)
            return;

        writer.Reset();
        processor.Write(writer, packet);
        peer.Send(writer, MovementSnapshotChannel, DeliveryMethod.Sequenced);
    }

    /// <summary>
    /// 指定されたピアに対して、パケットオブジェクトを送信。
    /// </summary>
    /// <remarks>
    /// 送信時に型が分かっている呼び出しは、<see cref="SendObject{T}(NetPeer, T, DeliveryMethod)"/> の方へ
    /// 解決される（同じ引数型なら非ジェネリックが優先されるため、静的型が <c>object</c> の
    /// 呼び出しだけがこちらへ来る）。こちらは型がキューを経由するなどして実行時にしか
    /// 分からない場合の経路で、1 回の送信ごとに <c>MethodInfo.Invoke</c> と
    /// <c>object[]</c> の割り当てが発生する。
    /// </remarks>
    /// <param name="peer">送信先のネットワークピア</param>
    /// <param name="packet">送信するパケットオブジェクト</param>
    /// <param name="method">送信の信頼性メソッド（DeliveryMethod）</param>
    public void SendObject(NetPeer peer, object packet, DeliveryMethod method)
    {
        if (peer == null)
        {
            return;
        }

        writer.Reset();
        WritePacket(packet);
        peer.Send(writer, method);
    }

    /// <summary>
    /// 型が分かっているパケットを、reflection を通さずに送信します。
    /// </summary>
    /// <remarks>
    /// 移動入力は入力が変化している間 最大 30Hz で送られる。非ジェネリック版は 1 送信ごとに
    /// <c>MethodInfo.Invoke</c> と引数用の <c>object[]</c> を作るため、この頻度では
    /// GC 圧と invoke のオーバーヘッドが積み上がる（docs/performance-cost-investigation_20260901.md 3.5）。
    /// 呼び出し側の変更は不要で、静的型が具体型なら自動的にこちらが選ばれる。
    /// </remarks>
    /// <typeparam name="T">パケット型</typeparam>
    /// <param name="peer">送信先のネットワークピア</param>
    /// <param name="packet">送信するパケット</param>
    /// <param name="method">送信の信頼性メソッド（DeliveryMethod）</param>
    public void SendObject<T>(NetPeer peer, T packet, DeliveryMethod method) where T : class, new()
    {
        if (peer == null)
        {
            return;
        }

        writer.Reset();
        processor.Write(writer, packet);
        peer.Send(writer, method);
    }

    /// <summary>
    /// パケットオブジェクトをシリアライズして内部バッファ（NetDataWriter）に書き込みます。
    /// </summary>
    /// <param name="packet">シリアライズするパケットオブジェクト</param>
    private void WritePacket(object packet)
    {
        System.Type packetType = packet.GetType();
        if (!writePacketMethods.TryGetValue(packetType, out MethodInfo writeMethod))
        {
            writeMethod = WritePacketGenericMethod.MakeGenericMethod(packetType);
            writePacketMethods.Add(packetType, writeMethod);
        }

        writeMethod.Invoke(this, new[] { packet });
    }

    /// <summary>
    /// パケット書き込みのジェネリック実装メソッド。WritePacketで呼び出され、パケットの型ごとに最適化された書き込み処理を実行する。
    /// </summary>
    /// <typeparam name="T">パケットの型</typeparam>
    /// <param name="packet">書き込むパケット</param>
    private void WritePacketGeneric<T>(T packet) where T : class, new()
    {
        processor.Write(writer, packet);
    }
}

public interface INetworkPacketHandler
{
    /// <summary>
    /// ネットワークマネージャーが保持する共通プロセッサへ、実装ごとの受信パケット型とコールバックを接続します。
    /// </summary>
    /// <param name="processor">パケットを処理するプロセッサ。</param>
    void RegisterPacketHandlers(NetPacketProcessor processor);
}
