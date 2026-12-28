using System;

namespace GatewayServer;

/// <summary>
/// Gateway が使う「差し替え可能な部品」を 1 か所で組み立てる composition root（#29-2）。
///
/// なぜ要るか: <c>PartyService</c> / <c>GuildService</c> / <c>ChatService</c> は
/// constructor で store を受け取れるのに、<c>GatewayServer</c> 本体は引数なしで new していた。
/// 注入口はあるのに本番は既定インメモリ固定という状態で、**「共有ストアへ移すとき何を差し替えれば
/// いいのか」がコード上のどこにも書かれていない**。2 台目を立てるときに、差し替え漏れは
/// 例外にならず「片方の Gateway にだけ見える状態」として静かに現れる。
/// 組み立てをここへ集めておけば、差し替え点はこのファイルの <see cref="Create"/> だけになる。
///
/// **既定の組み合わせは従来と同一**（すべてプロセス内のインメモリ実装）。
/// 単一 Gateway 構成では挙動も設定も変わらない。
/// </summary>
internal sealed partial class GatewayComposition : IDisposable
{
    private GatewayComposition(
        GatewayIdentity identity,
        GatewayEntityIdGenerator entityIds,
        ISessionDirectory sessions,
        ISessionOwnershipStore sessionOwners,
        IPlayerPresenceStore playerPresence,
        IChatRateLimitStore chatRateLimits,
        IRealtimeMessageBus realtimeBus,
        IPartyRealtimeBus partyRealtimeBus,
        IGuildRealtimeBus guildRealtimeBus,
        RedisTargetedForwardPublisher? targetedForwardPublisher,
        RedisTargetedForwardConsumer? targetedForwardConsumer,
        GatewayGhostTopologyCoordinator? ghostTopology,
        IPartyStore partyStore,
        IGuildStore guildStore,
        IGuildInviteStore guildInviteStore,
        PartyService parties,
        GuildService guilds,
        ChatService chat,
        StackExchange.Redis.ConnectionMultiplexer? redis,
        RedisRealtimeOptions realtimeOptions)
    {
        Identity = identity;
        EntityIds = entityIds;
        Sessions = sessions;
        SessionOwners = sessionOwners;
        PlayerPresence = playerPresence;
        ChatRateLimits = chatRateLimits;
        RealtimeBus = realtimeBus;
        RealtimeChat = new RealtimeChatRouter(identity.Id, realtimeBus);
        PartyRealtimeBus = partyRealtimeBus;
        PartyRealtime = new PartyRealtimeRouter(identity.Id, partyRealtimeBus);
        GuildRealtimeBus = guildRealtimeBus;
        GuildRealtime = new GuildRealtimeRouter(identity.Id, guildRealtimeBus);
        TargetedForwardPublisher = targetedForwardPublisher;
        TargetedForwardConsumer = targetedForwardConsumer;
        GhostTopology = ghostTopology;
        PartyStore = partyStore;
        GuildStore = guildStore;
        GuildInviteStore = guildInviteStore;
        Parties = parties;
        Guilds = guilds;
        Chat = chat;
        _redis = redis;
        _realtimeOptions = realtimeOptions;
    }

    private readonly StackExchange.Redis.ConnectionMultiplexer? _redis;
    private readonly RedisRealtimeOptions _realtimeOptions;

    internal RealtimeStoreKind RealtimeStoreKind => _realtimeOptions.Kind;

    /// <summary>この Gateway プロセスの ID（#29-1）。所有権レコードと ID 採番の両方が使う。</summary>
    public GatewayIdentity Identity { get; }

    /// <summary>パーティ・ギルド ID の採番器。Gateway をまたいでも衝突しない ID を配る。</summary>
    public GatewayEntityIdGenerator EntityIds { get; }

    /// <summary>
    /// SessionId → セッション。<c>NetPeer</c> を抱えるためプロセス外へは出せない索引。
    /// 共有できるのは <see cref="SessionOwners"/> のほう。
    /// </summary>
    public ISessionDirectory Sessions { get; }

    /// <summary>SessionId → 所有 Gateway / ゾーン / リース（#29-1）。共有ストアへ置ける値だけを扱う。</summary>
    public ISessionOwnershipStore SessionOwners { get; }

    /// <summary>Party 表示と後続 targeted relay が利用する、fenced された共有 presence。</summary>
    public IPlayerPresenceStore PlayerPresence { get; }

    /// <summary>チャット連投制限の判定と枠消費（#29）。</summary>
    public IChatRateLimitStore ChatRateLimits { get; }

    /// <summary>main loop で drain する Gateway 間メッセージバス。</summary>
    public IRealtimeMessageBus RealtimeBus { get; }

    /// <summary>Global / Say の cross-Gateway 配送規則。</summary>
    public RealtimeChatRouter RealtimeChat { get; }
    public IPartyRealtimeBus PartyRealtimeBus { get; }
    public PartyRealtimeRouter PartyRealtime { get; }
    public IGuildRealtimeBus GuildRealtimeBus { get; }
    public GuildRealtimeRouter GuildRealtime { get; }
    public RedisTargetedForwardPublisher? TargetedForwardPublisher { get; }
    public RedisTargetedForwardConsumer? TargetedForwardConsumer { get; }
    public GatewayGhostTopologyCoordinator? GhostTopology { get; }

    /// <summary>パーティ編成の保存先。</summary>
    public IPartyStore PartyStore { get; }

    /// <summary>ギルドと所属の保存先。</summary>
    public IGuildStore GuildStore { get; }
    public IGuildInviteStore GuildInviteStore { get; }

    /// <summary>パーティ編成と招待。</summary>
    public PartyService Parties { get; }

    /// <summary>ギルドの所属と勧誘。</summary>
    public GuildService Guilds { get; }

    /// <summary>チャットの検証・整形・連投制限。</summary>
    public ChatService Chat { get; }

    /// <summary>
    /// 環境変数から Gateway ID を決めて、既定（すべてインメモリ）の組み合わせを作ります。
    /// </summary>
    public static GatewayComposition CreateDefault()
    {
        GatewayIdentity identity = GatewayIdentity.FromEnvironment();
        RedisRealtimeOptions options = RedisRealtimeOptions.FromEnvironment();
        return Create(identity, DateTime.UtcNow, options);
    }

    /// <summary>
    /// 既定の組み合わせを、指定の ID と起動時刻で作ります（テストから決定的に組めるようにする）。
    ///
    /// 共有ストア（Redis 等）へ移すときに差し替えるのはこのメソッドの中だけ。
    /// 未指定の環境で従来どおり動く必要があるため、**既定は必ずインメモリ実装のまま**にすること。
    /// </summary>
    /// <param name="identity">この Gateway の ID。</param>
    /// <param name="bootUtc">採番の起点になる起動時刻。</param>
    /// <returns>組み立て済みの部品一式。</returns>
    public static GatewayComposition Create(GatewayIdentity identity, DateTime bootUtc)
        => Create(identity, bootUtc, new RedisRealtimeOptions(RealtimeStoreKind.Memory, string.Empty, RedisRealtimeOptions.DefaultPrefix));

    /// <summary>
    /// realtime store も含めて組み立てます。Redis は接続と pub/sub 購読をこの時点で完了させるため、
    /// listen 開始後に「実は共有されていなかった」と分かる構成を作りません。
    /// </summary>
    internal static GatewayComposition Create(GatewayIdentity identity, DateTime bootUtc, RedisRealtimeOptions realtimeOptions,
        Func<IGuildInviteStore, IGuildInviteStore>? guildInviteStoreWrapperForTesting = null)
    {
        if (identity is null) throw new ArgumentNullException(nameof(identity));
        if (realtimeOptions is null) throw new ArgumentNullException(nameof(realtimeOptions));

        var entityIds = new GatewayEntityIdGenerator(identity.Id, bootUtc);
        ISessionOwnershipStore sessionOwners;
        IPlayerPresenceStore playerPresence;
        IChatRateLimitStore chatRateLimits;
        IRealtimeMessageBus realtimeBus;
        IPartyRealtimeBus partyRealtimeBus;
        IGuildRealtimeBus guildRealtimeBus;
        IGuildInviteStore guildInviteStore;
        RedisTargetedForwardPublisher? targetedForwardPublisher = null;
        RedisTargetedForwardConsumer? targetedForwardConsumer = null;
        GatewayGhostTopologyCoordinator? ghostTopology = null;
        StackExchange.Redis.ConnectionMultiplexer? redis = null;
        if (realtimeOptions.Kind == RealtimeStoreKind.Redis)
        {
            // 接続不備を memory へ黙って落とすと、2 台構成のつもりで片方だけに状態が残る。
            // そのため起動前に Ping まで確認し、接続文字列は例外やログへ含めない。
            try
            {
                var configuration = StackExchange.Redis.ConfigurationOptions.Parse(realtimeOptions.ConnectionString);
                configuration.AbortOnConnectFail = true;
                redis = StackExchange.Redis.ConnectionMultiplexer.Connect(configuration);
                redis.GetDatabase().Ping();
            }
            catch (Exception ex)
            {
                redis?.Dispose();
                throw new InvalidOperationException("Redis realtime store could not connect during startup.", ex);
            }

            sessionOwners = new RedisSessionOwnershipStore(redis, realtimeOptions.Prefix);
            playerPresence = new RedisPlayerPresenceStore(redis, realtimeOptions.Prefix);
            chatRateLimits = new RedisChatRateLimitStore(redis, realtimeOptions.Prefix);
            realtimeBus = new RedisRealtimeMessageBus(redis, realtimeOptions.Prefix);
            partyRealtimeBus = new RedisPartyRealtimeBus(redis, realtimeOptions.Prefix);
            guildRealtimeBus = new RedisGuildRealtimeBus(redis, realtimeOptions.Prefix);
            guildInviteStore = new RedisGuildInviteStore(redis, realtimeOptions.Prefix);
            targetedForwardPublisher = new RedisTargetedForwardPublisher(redis, realtimeOptions.Prefix);
            targetedForwardConsumer = new RedisTargetedForwardConsumer(
                redis, realtimeOptions.Prefix, identity.Id,
                identity.Id + "-" + Guid.NewGuid().ToString("N"));
            ghostTopology = new GatewayGhostTopologyCoordinator(
                new RedisGhostTopology(redis, realtimeOptions.Prefix),
                new RedisGatewayZoneEpochStore(redis, realtimeOptions.Prefix),
                identity.Id);
        }
        else
        {
            sessionOwners = new InMemorySessionOwnershipStore();
            playerPresence = new InMemoryPlayerPresenceStore(sessionOwners);
            chatRateLimits = new InMemoryChatRateLimitStore();
            realtimeBus = new NullRealtimeMessageBus();
            partyRealtimeBus = new NullPartyRealtimeBus();
            guildRealtimeBus = new NullGuildRealtimeBus();
            guildInviteStore = new InMemoryGuildInviteStore();
        }
        // Redis 構成では party 本体・所属索引・招待も同じ外部ストアに置く。チャットだけ
        // Redis で party はローカル、という混在は Gateway を跨いだ承諾で必ず破綻する。
        IPartyStore partyStore = realtimeOptions.Kind == RealtimeStoreKind.Redis
            ? new RedisPartyStore(redis!, realtimeOptions.Prefix)
            : new InMemoryPartyStore();
        if (guildInviteStoreWrapperForTesting is not null)
            guildInviteStore = guildInviteStoreWrapperForTesting(guildInviteStore) ?? throw new InvalidOperationException("Guild invite store wrapper returned null.");
        var guildStore = new InMemoryGuildStore();

        return new GatewayComposition(
            identity,
            entityIds,
            new InMemorySessionDirectory(),
            sessionOwners,
            playerPresence,
            chatRateLimits,
            realtimeBus,
            partyRealtimeBus,
            guildRealtimeBus,
            targetedForwardPublisher,
            targetedForwardConsumer,
            ghostTopology,
            partyStore,
            guildStore,
            guildInviteStore,
            new PartyService(partyStore, entityIds),
            new GuildService(guildStore, entityIds, guildInviteStore),
            new ChatService(chatRateLimits),
            redis,
            realtimeOptions);
    }

    /// <summary>秘密情報を含まない、起動ログ用の一行要約を返します。</summary>
    public string DescribeForLog()
        => $"{Identity.DescribeForLog()}, {EntityIds.DescribeForLog()}, {_realtimeOptions.DescribeForLog()}";

    public void Dispose()
    {
        // subscriber を先に外す。接続を先に閉じると終了競合中の callback が例外を投げ、
        // shutdown が「正常終了なのに失敗」と見えることがある。
        try
        {
            try { GhostTopology?.Dispose(); }
            finally
            {
                try { RealtimeBus.Dispose(); }
                finally
                {
                    try { PartyRealtimeBus.Dispose(); }
                    finally { GuildRealtimeBus.Dispose(); }
                }
            }
        }
        finally
        {
            // Unsubscribe 例外でもこの composition が所有する multiplexer を残さない。
            _redis?.Dispose();
        }
    }
}
