using GatewayServer;
using GatewayServer.Persistence;

namespace GatewayServerTests;

/// <summary>
/// パーティ・ギルドの分散 ID 採番と composition root（#29-2）を固定するテスト。
///
/// ここで守っているのは 2 点:
///   1. 2 台以上の Gateway が同じ ID を採番しない（共有ストアを差した瞬間に
///      片方のパーティ／ギルドが上書きで静かに消えるのを防ぐ）。
///   2. **既に永続化されている guild-N がそのまま読める・使える**
///      （形式を変えたときに既存データのギルドが行方不明になるのを防ぐ）。
/// </summary>
public class DistributedEntityIdTests
{
    private static readonly DateTime Boot = new(2026, 9, 7, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Now = new(2026, 9, 7, 12, 30, 0, DateTimeKind.Utc);

    private static string ZoneOf(string userId) => "Zone_Default";

    private static bool AllOnline(string userId) => true;

    private static (VitalsSnapshot Vitals, CharacterClass Class) VitalsOf(string userId)
        => (new VitalsSnapshot(40, 100, 20, 50), CharacterClass.Adventurer);

    private static GatewayIdentity IdentityOf(string gatewayId)
        => GatewayIdentity.FromEnvironment(
            name => name == GatewayIdentity.GatewayIdVariable ? gatewayId : null,
            machineName: null);

    // -------------------------------------------------------------------------
    // 採番器そのもの
    // -------------------------------------------------------------------------

    [Fact]
    public void Next_EmbedsTheMintingGatewaySoTheIdStaysReadable()
    {
        var ids = new GatewayEntityIdGenerator("gateway-0", Boot);

        string first = ids.Next(GatewayEntityIdGenerator.PartyKind);

        // 不透明な GUID にしなかったのは、ログと障害調査で「どの Gateway が採番したか」を
        // 目で追えるようにするため。この読みやすさが要件なのでテストで固定する。
        Assert.StartsWith("party-gateway-0-", first, StringComparison.Ordinal);
        Assert.EndsWith("-1", first, StringComparison.Ordinal);
        Assert.DoesNotContain(' ', first);
    }

    [Fact]
    public void Next_TwoGatewaysNeverMintTheSameId()
    {
        var left = new GatewayEntityIdGenerator("gateway-0", Boot);
        var right = new GatewayEntityIdGenerator("gateway-1", Boot);

        var minted = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < 200; i++)
        {
            // 同じ起動時刻・同じ回数でも衝突しないこと。以前の party-N / guild-N はここで必ず衝突した。
            Assert.True(minted.Add(left.Next(GatewayEntityIdGenerator.PartyKind)));
            Assert.True(minted.Add(right.Next(GatewayEntityIdGenerator.PartyKind)));
            Assert.True(minted.Add(left.Next(GatewayEntityIdGenerator.GuildKind)));
            Assert.True(minted.Add(right.Next(GatewayEntityIdGenerator.GuildKind)));
        }

        Assert.Equal(800, minted.Count);
    }

    [Fact]
    public void Next_TheSameGatewayRestartedLaterDoesNotReuseIds()
    {
        var before = new GatewayEntityIdGenerator("gateway-0", Boot);
        var after = new GatewayEntityIdGenerator("gateway-0", Boot.AddSeconds(90));

        Assert.NotEqual(
            before.Next(GatewayEntityIdGenerator.GuildKind),
            after.Next(GatewayEntityIdGenerator.GuildKind));
    }

    [Fact]
    public void ObserveExistingId_MovesTheSequencePastIdsThisPrefixAlreadyMinted()
    {
        // 同じ秒のうちに再起動すると起動スタンプまで一致する。読み込んだ ID を通さないと
        // 連番 1 から振り直し、保存済みの実体を上書きしてしまう。
        var restarted = new GatewayEntityIdGenerator("gateway-0", Boot);
        string collidingId = restarted.PrefixFor(GatewayEntityIdGenerator.GuildKind) + "7";

        restarted.ObserveExistingId(GatewayEntityIdGenerator.GuildKind, collidingId);

        Assert.Equal(
            restarted.PrefixFor(GatewayEntityIdGenerator.GuildKind) + "8",
            restarted.Next(GatewayEntityIdGenerator.GuildKind));
    }

    [Fact]
    public void ObserveExistingId_IgnoresIdsMintedElsewhereAndNeverRewindsTheSequence()
    {
        var ids = new GatewayEntityIdGenerator("gateway-0", Boot);
        Assert.Equal(ids.PrefixFor(GatewayEntityIdGenerator.GuildKind) + "1",
            ids.Next(GatewayEntityIdGenerator.GuildKind));

        ids.ObserveExistingId(GatewayEntityIdGenerator.GuildKind, "guild-42");            // 旧形式
        ids.ObserveExistingId(GatewayEntityIdGenerator.GuildKind, "guild-gateway-1-x-99"); // 他 Gateway
        ids.ObserveExistingId(GatewayEntityIdGenerator.GuildKind, null);
        // 巻き戻しを許すと、ロールバック後に一度払い出した ID をもう一度払い出すことになる。
        ids.ObserveExistingId(GatewayEntityIdGenerator.GuildKind,
            ids.PrefixFor(GatewayEntityIdGenerator.GuildKind) + "0");

        Assert.Equal(ids.PrefixFor(GatewayEntityIdGenerator.GuildKind) + "2",
            ids.Next(GatewayEntityIdGenerator.GuildKind));
    }

    // -------------------------------------------------------------------------
    // Party / Guild をまたいだ衝突
    // -------------------------------------------------------------------------

    [Fact]
    public void PartyIds_DoNotCollideAcrossGateways()
    {
        var left = new PartyService(new InMemoryPartyStore(), new GatewayEntityIdGenerator("gateway-0", Boot));
        var right = new PartyService(new InMemoryPartyStore(), new GatewayEntityIdGenerator("gateway-1", Boot));

        Assert.Equal(PartyCommandResult.Changed, left.Invite("a", "b", Now, out string leftId, out _));
        Assert.Equal(PartyCommandResult.Changed, right.Invite("c", "d", Now, out string rightId, out _));

        Assert.NotEqual(leftId, rightId);
        Assert.Contains("gateway-0", leftId, StringComparison.Ordinal);
        Assert.Contains("gateway-1", rightId, StringComparison.Ordinal);
        Assert.NotNull(left.GetSnapshot(leftId, ZoneOf, AllOnline, VitalsOf));
    }

    [Fact]
    public void GuildIds_DoNotCollideAcrossGateways()
    {
        var left = new GuildService(new InMemoryGuildStore(), new GatewayEntityIdGenerator("gateway-0", Boot));
        var right = new GuildService(new InMemoryGuildStore(), new GatewayEntityIdGenerator("gateway-1", Boot));

        Assert.Equal(GuildCommandResult.Changed, left.Create("a", "左の団", out string leftId));
        Assert.Equal(GuildCommandResult.Changed, right.Create("b", "右の団", out string rightId));

        Assert.NotEqual(leftId, rightId);
        Assert.StartsWith("guild-gateway-0-", leftId, StringComparison.Ordinal);
        Assert.StartsWith("guild-gateway-1-", rightId, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // 後方互換: 永続化済みの guild-N
    // -------------------------------------------------------------------------

    private static GuildRegistrySnapshot LegacyRegistry() => new()
    {
        Guilds = new[]
        {
            new GuildDto
            {
                GuildId = "guild-1",
                Name = "旧世代の団",
                MasterUserId = "master",
                MemberUserIds = new[] { "master", "member" },
            },
            new GuildDto
            {
                GuildId = "guild-2",
                Name = "もうひとつの旧団",
                MasterUserId = "solo",
                MemberUserIds = new[] { "solo" },
            },
        },
    };

    [Fact]
    public void ImportState_KeepsPersistedLegacyIdsExactlyAsStored()
    {
        var service = new GuildService(new InMemoryGuildStore(), new GatewayEntityIdGenerator("gateway-0", Boot));

        service.ImportState(LegacyRegistry());

        // ID を新形式へ書き換えると、その ID を握っているクライアント・ログ・他 Gateway から
        // 同じギルドが別物に見える。保存済みは 1 文字も変えない。
        Assert.Equal("guild-1", service.GetGuildId("master"));
        Assert.Equal("guild-1", service.GetGuildId("member"));
        Assert.Equal("guild-2", service.GetGuildId("solo"));

        GuildSnapshot? snapshot = service.GetSnapshot("guild-1", ZoneOf, AllOnline);
        Assert.NotNull(snapshot);
        Assert.Equal("旧世代の団", snapshot!.Name);
        Assert.Equal(2, snapshot.Members.Count);
    }

    [Fact]
    public void ImportState_LegacyGuildsStillAcceptCommandsAfterTheIdFormatChanged()
    {
        var service = new GuildService(new InMemoryGuildStore(), new GatewayEntityIdGenerator("gateway-0", Boot));
        service.ImportState(LegacyRegistry());

        // 旧 ID を引数に取る経路（勧誘応答・脱退）が動き続けること。
        Assert.Equal(GuildCommandResult.Changed, service.Invite("master", "recruit", Now, out string invitedId, out _));
        Assert.Equal("guild-1", invitedId);
        Assert.Equal(GuildCommandResult.Changed, service.RespondToInvite("recruit", "guild-1", accept: true, Now, out _));
        Assert.Equal("guild-1", service.GetGuildId("recruit"));

        Assert.Equal(GuildCommandResult.Changed, service.Leave("member", out string leftId, out _, out _));
        Assert.Equal("guild-1", leftId);
    }

    [Fact]
    public void ExportState_RoundTripsLegacyIdsUnchanged()
    {
        var service = new GuildService(new InMemoryGuildStore(), new GatewayEntityIdGenerator("gateway-0", Boot));
        service.ImportState(LegacyRegistry());

        GuildRegistrySnapshot exported = service.ExportState();

        // 保存 → 読み込み → 保存で ID が変質すると、次の起動で「所属はあるのに実体が無い」になる。
        Assert.Equal(new[] { "guild-1", "guild-2" }, exported.Guilds.Select(g => g.GuildId).ToArray());
    }

    [Fact]
    public void Create_AfterImportingLegacyIdsMintsTheNewFormatWithoutColliding()
    {
        var service = new GuildService(new InMemoryGuildStore(), new GatewayEntityIdGenerator("gateway-0", Boot));
        service.ImportState(LegacyRegistry());

        Assert.Equal(GuildCommandResult.Changed, service.Create("newcomer", "新しい団", out string createdId));

        Assert.StartsWith("guild-gateway-0-", createdId, StringComparison.Ordinal);
        Assert.NotEqual("guild-1", createdId);
        Assert.NotEqual("guild-2", createdId);
        Assert.NotNull(service.GetSnapshot("guild-1", ZoneOf, AllOnline));
        Assert.NotNull(service.GetSnapshot(createdId, ZoneOf, AllOnline));
    }

    [Fact]
    public void ImportState_RestartWithinTheSameSecondDoesNotOverwriteAStoredGuild()
    {
        // 起動スタンプが秒単位なので、同じ秒に落ちて上がると採番の接頭辞まで一致する。
        // ImportState が読み込んだ ID を採番器へ通していないと、ここで既存ギルドを上書きする。
        var before = new GuildService(new InMemoryGuildStore(), new GatewayEntityIdGenerator("gateway-0", Boot));
        Assert.Equal(GuildCommandResult.Changed, before.Create("founder", "設立時の団", out string storedId));
        GuildRegistrySnapshot saved = before.ExportState();

        var after = new GuildService(new InMemoryGuildStore(), new GatewayEntityIdGenerator("gateway-0", Boot));
        after.ImportState(saved);
        Assert.Equal(GuildCommandResult.Changed, after.Create("newcomer", "再起動後の団", out string freshId));

        Assert.NotEqual(storedId, freshId);
        Assert.Equal("設立時の団", after.GetSnapshot(storedId, ZoneOf, AllOnline)!.Name);
        Assert.Equal("再起動後の団", after.GetSnapshot(freshId, ZoneOf, AllOnline)!.Name);
    }

    [Fact]
    public void ImportState_CalledTwiceDoesNotHandOutAnIdItAlreadyMinted()
    {
        // ImportState は保存競合のロールバックでも呼ばれる（PlayerProgressCoordinator）。
        // そこで連番が巻き戻ると、払い出し済みの ID をもう一度払い出す。
        var service = new GuildService(new InMemoryGuildStore(), new GatewayEntityIdGenerator("gateway-0", Boot));
        Assert.Equal(GuildCommandResult.Changed, service.Create("founder", "先の団", out string firstId));
        GuildRegistrySnapshot saved = service.ExportState();

        service.ImportState(saved);
        service.ImportState(saved);
        Assert.Equal(GuildCommandResult.Changed, service.Create("later", "後の団", out string secondId));

        Assert.NotEqual(firstId, secondId);
    }

    // -------------------------------------------------------------------------
    // composition root
    // -------------------------------------------------------------------------

    [Fact]
    public void Create_BuildsTheSameInMemoryCombinationAsBefore()
    {
        GatewayComposition composition = GatewayComposition.Create(IdentityOf("gateway-0"), Boot);

        // 既定は従来どおり全部プロセス内。ここが変わると単一 Gateway 構成の挙動が変わる。
        Assert.IsType<InMemorySessionDirectory>(composition.Sessions);
        Assert.IsType<InMemorySessionOwnershipStore>(composition.SessionOwners);
        Assert.IsType<InMemoryChatRateLimitStore>(composition.ChatRateLimits);
        Assert.IsType<InMemoryPartyStore>(composition.PartyStore);
        Assert.IsType<InMemoryGuildStore>(composition.GuildStore);
        Assert.IsType<InMemoryGuildInviteStore>(composition.GuildInviteStore);
        Assert.IsType<NullGuildRealtimeBus>(composition.GuildRealtimeBus);
        Assert.Null(composition.TargetedForwardPublisher);
        Assert.Null(composition.TargetedForwardConsumer);
        Assert.NotNull(composition.Parties);
        Assert.NotNull(composition.Guilds);
        Assert.NotNull(composition.Chat);
    }

    [Fact]
    public void Create_GivesPartyAndGuildTheGatewaysOwnIdentity()
    {
        GatewayComposition composition = GatewayComposition.Create(IdentityOf("Gateway-A"), Boot);

        Assert.Equal(GuildCommandResult.Changed, composition.Guilds.Create("a", "団", out string guildId));
        Assert.Equal(PartyCommandResult.Changed, composition.Parties.Invite("b", "c", Now, out string partyId, out _));

        // GatewayIdentity は小文字へ正規化する（大小文字違いで 1 台が 2 台に見えるのを防ぐため）。
        // 採番もその正規化後の ID を使わないと、同じ Gateway が 2 つの ID 空間を持つ。
        Assert.Equal("gateway-a", composition.Identity.Id);
        Assert.StartsWith("guild-gateway-a-", guildId, StringComparison.Ordinal);
        Assert.StartsWith("party-gateway-a-", partyId, StringComparison.Ordinal);
    }

    [Fact]
    public void Create_ChatKeepsTheExistingRateLimitBehaviour()
    {
        GatewayComposition composition = GatewayComposition.Create(IdentityOf("gateway-0"), Boot);

        for (int i = 0; i < ChatService.MaxMessagesPerWindow; i++)
        {
            Assert.Equal(
                ChatSendResult.Accepted,
                composition.Chat.TrySend("a", ChatChannel.Global, "やあ", hasParty: false, Now, out _));
        }

        // 連投制限のストアを外から渡す形にしても、既定の判定は従来どおり。
        Assert.Equal(
            ChatSendResult.RateLimited,
            composition.Chat.TrySend("a", ChatChannel.Global, "やあ", hasParty: false, Now, out _));
    }

    [Fact]
    public void MintedIds_StayShortEnoughForThePacketsThatCarryThem()
    {
        // PartyStatePacket / GuildStatePacket などが ID を文字列で運ぶ。パケット定義は変更禁止で、
        // 長さの上限は無い（LiteNetLib の可変長文字列）が、メンバー 1 名ごとに載るので
        // 際限なく伸ばさない。GatewayIdentity 側で 64 文字に切ってあることの確認も兼ねる。
        string longName = new('x', 200);
        GatewayComposition composition = GatewayComposition.Create(IdentityOf(longName), Boot);

        Assert.Equal(GuildCommandResult.Changed, composition.Guilds.Create("a", "団", out string guildId));

        Assert.True(guildId.Length <= GatewayIdentity.MaxIdLength + 32, guildId);
        Assert.All(guildId, c => Assert.InRange(c, ' ', '~'));
    }
}
