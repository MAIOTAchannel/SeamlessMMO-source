using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using Xunit;

namespace GatewayServer.Tests;

/// <summary>
/// 2 台の Gateway が同じストアを使うときの revision 競合を、決定的な順序で固定する。
/// スレッドで競合を起こすと再現率に依存して退行を見逃すため、A/B が読んだ版を明示的に保持して
/// B の書き込み後に A の古い版を書かせる。
/// </summary>
public class StoreConcurrencyTests
{
    private const string PartyId = "party-shared";
    private const string GuildId = "guild-shared";
    private static readonly DateTime Now = new(2026, 9, 7, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void PartyStore_TwoGatewaysCompetingForLastSlot_StalesLoserAndRejectsRetry()
    {
        IPartyStore sharedStore = new InMemoryPartyStore();
        CreateThreeMemberParty(sharedStore);
        var gatewayA = new DeterministicPartyGateway(sharedStore);
        var gatewayB = new DeterministicPartyGateway(sharedStore);

        PartyData observedByA = gatewayA.Read(PartyId);
        PartyData observedByB = gatewayB.Read(PartyId);
        Assert.Equal(observedByA.Revision, observedByB.Revision);

        PartyWriteResult committed = gatewayB.AddMember(observedByB, "member-from-b", PartyService.MaxMembers);
        PartyWriteResult stale = gatewayA.AddMember(observedByA, "member-from-a", PartyService.MaxMembers);

        Assert.Equal(StoreWriteOutcome.Committed, committed.Outcome);
        Assert.Equal(StoreWriteOutcome.Stale, stale.Outcome);

        PartyData reloadedByA = gatewayA.Read(PartyId);
        PartyWriteResult rejected = gatewayA.AddMember(reloadedByA, "member-from-a", PartyService.MaxMembers);
        Assert.Equal(StoreWriteOutcome.Rejected, rejected.Outcome);
        Assert.Equal(PartyWriteRejection.PartyFull, rejected.Rejection);

        PartyData current = gatewayA.Read(PartyId);
        Assert.Equal(PartyService.MaxMembers, current.Members.Count);
        Assert.Contains("member-from-b", current.Members);
        Assert.DoesNotContain("member-from-a", current.Members);
    }

    [Fact]
    public void PartyStore_TwoGatewaysRemovingSameMember_StalesLoser()
    {
        IPartyStore sharedStore = new InMemoryPartyStore();
        CreateThreeMemberParty(sharedStore);
        var gatewayA = new DeterministicPartyGateway(sharedStore);
        var gatewayB = new DeterministicPartyGateway(sharedStore);

        PartyData observedByA = gatewayA.Read(PartyId);
        PartyData observedByB = gatewayB.Read(PartyId);
        Assert.Equal(observedByA.Revision, observedByB.Revision);

        PartyWriteResult committed = gatewayB.RemoveMember(observedByB, "member-3");
        PartyWriteResult stale = gatewayA.RemoveMember(observedByA, "member-3");

        Assert.Equal(StoreWriteOutcome.Committed, committed.Outcome);
        Assert.Equal(StoreWriteOutcome.Stale, stale.Outcome);
        PartyData current = gatewayA.Read(PartyId);
        Assert.Equal(new[] { "leader", "member-2" }, current.Members);
    }

    [Fact]
    public void PartyStore_TwoGatewaysTransferringLeader_StalesLoser()
    {
        IPartyStore sharedStore = new InMemoryPartyStore();
        CreateThreeMemberParty(sharedStore);
        var gatewayA = new DeterministicPartyGateway(sharedStore);
        var gatewayB = new DeterministicPartyGateway(sharedStore);

        PartyData observedByA = gatewayA.Read(PartyId);
        PartyData observedByB = gatewayB.Read(PartyId);
        Assert.Equal(observedByA.Revision, observedByB.Revision);

        PartyWriteResult committed = gatewayB.SetLeader(observedByB, "member-2");
        PartyWriteResult stale = gatewayA.SetLeader(observedByA, "member-3");

        Assert.Equal(StoreWriteOutcome.Committed, committed.Outcome);
        Assert.Equal(StoreWriteOutcome.Stale, stale.Outcome);
        Assert.Equal("member-2", gatewayA.Read(PartyId).LeaderUserId);
    }

    [Fact]
    public void GuildStore_TwoGatewaysCompetingForLastSlot_StalesLoserAndRejectsRetry()
    {
        IGuildStore sharedStore = new InMemoryGuildStore();
        CreateGuildAtCapacityMinusOne(sharedStore);
        var gatewayA = new DeterministicGuildGateway(sharedStore);
        var gatewayB = new DeterministicGuildGateway(sharedStore);

        GuildData observedByA = gatewayA.Read(GuildId);
        GuildData observedByB = gatewayB.Read(GuildId);
        Assert.Equal(observedByA.Revision, observedByB.Revision);

        GuildWriteResult committed = gatewayB.AddMember(observedByB, "member-from-b", GuildService.MaxMembers);
        GuildWriteResult stale = gatewayA.AddMember(observedByA, "member-from-a", GuildService.MaxMembers);

        Assert.Equal(StoreWriteOutcome.Committed, committed.Outcome);
        Assert.Equal(StoreWriteOutcome.Stale, stale.Outcome);

        GuildData reloadedByA = gatewayA.Read(GuildId);
        GuildWriteResult rejected = gatewayA.AddMember(reloadedByA, "member-from-a", GuildService.MaxMembers);
        Assert.Equal(StoreWriteOutcome.Rejected, rejected.Outcome);
        Assert.Equal(GuildWriteRejection.GuildFull, rejected.Rejection);

        GuildData current = gatewayA.Read(GuildId);
        Assert.Equal(GuildService.MaxMembers, current.Members.Count);
        Assert.Contains("member-from-b", current.Members);
        Assert.DoesNotContain("member-from-a", current.Members);
    }

    [Fact]
    public void GuildStore_TwoGatewaysRemovingSameMember_StalesLoser()
    {
        IGuildStore sharedStore = new InMemoryGuildStore();
        CreateGuildAtCapacityMinusOne(sharedStore);
        var gatewayA = new DeterministicGuildGateway(sharedStore);
        var gatewayB = new DeterministicGuildGateway(sharedStore);

        GuildData observedByA = gatewayA.Read(GuildId);
        GuildData observedByB = gatewayB.Read(GuildId);
        Assert.Equal(observedByA.Revision, observedByB.Revision);

        GuildWriteResult committed = gatewayB.RemoveMember(observedByB, "member-2");
        GuildWriteResult stale = gatewayA.RemoveMember(observedByA, "member-2");

        Assert.Equal(StoreWriteOutcome.Committed, committed.Outcome);
        Assert.Equal(StoreWriteOutcome.Stale, stale.Outcome);
        GuildData current = gatewayA.Read(GuildId);
        Assert.DoesNotContain("member-2", current.Members);
        Assert.Equal(GuildService.MaxMembers - 2, current.Members.Count);
    }

    [Fact]
    public void PartyService_SingleGateway_PreservesBehaviorWithoutStaleWrites()
    {
        var store = new CountingPartyStore(new InMemoryPartyStore());
        var service = new PartyService(store, CreateIdGenerator("party-single"));

        Assert.Equal(PartyCommandResult.Changed, service.Invite("leader", "member", Now, out string partyId, out bool created));
        Assert.True(created);
        Assert.Equal(PartyCommandResult.Changed, service.RespondToInvite("member", partyId, true, Now, out _, out _));
        Assert.Equal(PartyCommandResult.Changed, service.Leave("member", _ => true, out _, out bool disbanded, out _));

        Assert.True(disbanded);
        Assert.Null(service.GetPartyId("leader"));
        Assert.Null(service.GetPartyId("member"));
        Assert.Equal(0, store.StaleCount);
    }

    [Fact]
    public void GuildService_SingleGateway_PreservesBehaviorWithoutStaleWrites()
    {
        var store = new CountingGuildStore(new InMemoryGuildStore());
        var service = new GuildService(store, CreateIdGenerator("guild-single"));

        Assert.Equal(GuildCommandResult.Changed, service.Create("master", "回帰ギルド", out string guildId));
        Assert.Equal(GuildCommandResult.Changed, service.Invite("master", "member", Now, out _, out _));
        Assert.Equal(GuildCommandResult.Changed, service.RespondToInvite("member", guildId, true, Now, out _));
        Assert.Equal(GuildCommandResult.Changed, service.Leave("member", out _, out bool disbanded, out _));

        Assert.False(disbanded);
        Assert.Equal(guildId, service.GetGuildId("master"));
        Assert.Null(service.GetGuildId("member"));
        Assert.Equal(0, store.StaleCount);
    }

    [Fact]
    public void LegacyPartyReadModifyWrite_SameInterleavingSilentlyLosesCommittedMember()
    {
        IPartyStore legacyStore = new LegacyReadModifyWritePartyStore();
        CreateThreeMemberParty(legacyStore);
        var gatewayA = new DeterministicPartyGateway(legacyStore);
        var gatewayB = new DeterministicPartyGateway(legacyStore);

        PartyData observedByA = gatewayA.Read(PartyId);
        PartyData observedByB = gatewayB.Read(PartyId);
        Assert.Equal(observedByA.Revision, observedByB.Revision);

        PartyWriteResult first = gatewayB.AddMember(observedByB, "member-from-b", PartyService.MaxMembers);
        PartyWriteResult second = gatewayA.AddMember(observedByA, "member-from-a", PartyService.MaxMembers);

        Assert.Equal(StoreWriteOutcome.Committed, first.Outcome);
        Assert.Equal(StoreWriteOutcome.Committed, second.Outcome);
        PartyData current = gatewayA.Read(PartyId);
        Assert.Equal(PartyService.MaxMembers, current.Members.Count);
        Assert.Contains("member-from-a", current.Members);
        Assert.DoesNotContain("member-from-b", current.Members);
        Assert.False(legacyStore.TryGetPartyIdByUser("member-from-b", out _));
    }

    [Fact]
    public void LegacyGuildReadModifyWrite_SameInterleavingSilentlyLosesCommittedMember()
    {
        IGuildStore legacyStore = new LegacyReadModifyWriteGuildStore();
        CreateGuildAtCapacityMinusOne(legacyStore);
        var gatewayA = new DeterministicGuildGateway(legacyStore);
        var gatewayB = new DeterministicGuildGateway(legacyStore);

        GuildData observedByA = gatewayA.Read(GuildId);
        GuildData observedByB = gatewayB.Read(GuildId);
        Assert.Equal(observedByA.Revision, observedByB.Revision);

        GuildWriteResult first = gatewayB.AddMember(observedByB, "member-from-b", GuildService.MaxMembers);
        GuildWriteResult second = gatewayA.AddMember(observedByA, "member-from-a", GuildService.MaxMembers);

        Assert.Equal(StoreWriteOutcome.Committed, first.Outcome);
        Assert.Equal(StoreWriteOutcome.Committed, second.Outcome);
        GuildData current = gatewayA.Read(GuildId);
        Assert.Equal(GuildService.MaxMembers, current.Members.Count);
        Assert.Contains("member-from-a", current.Members);
        Assert.DoesNotContain("member-from-b", current.Members);
        Assert.False(legacyStore.TryGetGuildIdByUser("member-from-b", out _));
    }

    private static GatewayEntityIdGenerator CreateIdGenerator(string gatewayId)
        => new(gatewayId, Now);

    private static void CreateThreeMemberParty(IPartyStore store)
    {
        Assert.True(store.TryCreateParty(PartyId, "leader").Committed);
        AddPartyMember(store, "member-2");
        AddPartyMember(store, "member-3");
    }

    private static void AddPartyMember(IPartyStore store, string userId)
    {
        Assert.True(store.TryGetParty(PartyId, out PartyData? party));
        Assert.True(store.TryAddMember(PartyId, party!.Revision, userId, PartyService.MaxMembers).Committed);
    }

    private static void CreateGuildAtCapacityMinusOne(IGuildStore store)
    {
        Assert.True(store.TryCreateGuild(GuildId, "Shared Guild", "master").Committed);
        for (int memberNumber = 2; memberNumber < GuildService.MaxMembers; memberNumber++)
        {
            Assert.True(store.TryGetGuild(GuildId, out GuildData? guild));
            Assert.True(store.TryAddMember(
                GuildId,
                guild!.Revision,
                $"member-{memberNumber}",
                GuildService.MaxMembers).Committed);
        }
    }

    private sealed class DeterministicPartyGateway
    {
        private readonly IPartyStore _store;

        public DeterministicPartyGateway(IPartyStore store) => _store = store;

        public PartyData Read(string partyId)
        {
            Assert.True(_store.TryGetParty(partyId, out PartyData? party));
            return party!;
        }

        public PartyWriteResult AddMember(PartyData observed, string userId, int maxMembers)
            => _store.TryAddMember(observed.PartyId, observed.Revision, userId, maxMembers);

        public PartyWriteResult RemoveMember(PartyData observed, string userId)
            => _store.TryRemoveMember(observed.PartyId, observed.Revision, userId, null, 1);

        public PartyWriteResult SetLeader(PartyData observed, string userId)
            => _store.TrySetLeader(observed.PartyId, observed.Revision, userId);
    }

    private sealed class DeterministicGuildGateway
    {
        private readonly IGuildStore _store;

        public DeterministicGuildGateway(IGuildStore store) => _store = store;

        public GuildData Read(string guildId)
        {
            Assert.True(_store.TryGetGuild(guildId, out GuildData? guild));
            return guild!;
        }

        public GuildWriteResult AddMember(GuildData observed, string userId, int maxMembers)
            => _store.TryAddMember(observed.GuildId, observed.Revision, userId, maxMembers);

        public GuildWriteResult RemoveMember(GuildData observed, string userId)
            => _store.TryRemoveMember(observed.GuildId, observed.Revision, userId);
    }

    /// <summary>
    /// revision を競合判定に使わず、読んだ版の全体スナップショットを後から上書きする旧方式の偽物。
    /// この比較対象がないと、競合テストが単に現行 API の戻り値をなぞるだけでも通り、
    /// 「単位操作でなければ実データが壊れる」という退行検出力を確認できない。
    /// </summary>
    private sealed class LegacyReadModifyWritePartyStore : IPartyStore
    {
        private readonly Dictionary<string, PartyData> _parties = new(StringComparer.Ordinal);
        private readonly Dictionary<(string PartyId, long Revision), PartyData> _observed = new();
        private readonly Dictionary<string, string> _userParties = new(StringComparer.Ordinal);

        public bool TryGetParty(string partyId, [NotNullWhen(true)] out PartyData? party)
        {
            if (!_parties.TryGetValue(partyId, out PartyData? current))
            {
                party = null;
                return false;
            }

            party = Clone(current);
            _observed[(partyId, party.Revision)] = party;
            return true;
        }

        public bool TryGetPartyIdByUser(string userId, [NotNullWhen(true)] out string? partyId)
            => _userParties.TryGetValue(userId, out partyId);

        public PartyWriteResult TryCreateParty(string partyId, string leaderUserId)
        {
            if (_parties.ContainsKey(partyId))
                return PartyWriteResult.Reject(PartyWriteRejection.PartyIdInUse);

            var party = new PartyData
            {
                PartyId = partyId,
                LeaderUserId = leaderUserId,
                Members = new List<string> { leaderUserId },
                Revision = 1,
            };
            Overwrite(party);
            return PartyWriteResult.Ok(party);
        }

        public PartyWriteResult TryAddMember(string partyId, long expectedRevision, string userId, int maxMembers)
        {
            if (_userParties.ContainsKey(userId))
                return PartyWriteResult.Reject(PartyWriteRejection.UserAlreadyInParty);
            if (!_observed.TryGetValue((partyId, expectedRevision), out PartyData? staleSnapshot))
                return PartyWriteResult.Reject(PartyWriteRejection.PartyNotFound);
            if (staleSnapshot.Members.Count >= maxMembers)
                return PartyWriteResult.Reject(PartyWriteRejection.PartyFull);

            var updated = new PartyData
            {
                PartyId = staleSnapshot.PartyId,
                LeaderUserId = staleSnapshot.LeaderUserId,
                Members = staleSnapshot.Members.Append(userId).ToArray(),
                Revision = staleSnapshot.Revision + 1,
            };
            Overwrite(updated);
            return PartyWriteResult.Ok(updated);
        }

        public PartyWriteResult TryRemoveMember(string partyId, long expectedRevision, string userId, string? preferredSuccessorUserId, int disbandWhenAtMost)
            => throw new NotSupportedException("加入の旧 read-modify-write だけを再現する偽ストアです。");

        public PartyWriteResult TrySetLeader(string partyId, long expectedRevision, string newLeaderUserId)
            => throw new NotSupportedException("加入の旧 read-modify-write だけを再現する偽ストアです。");

        public PartyWriteResult TryDisband(string partyId, long expectedRevision)
            => throw new NotSupportedException("加入の旧 read-modify-write だけを再現する偽ストアです。");

        public bool TryGetInvite(string userId, out PartyInviteData invite)
        {
            invite = default;
            return false;
        }

        public bool TrySaveInvite(string userId, PartyInviteData invite, long expectedPartyRevision, DateTime nowUtc, out PartyInviteData? replacedInvite)
            => throw new NotSupportedException("加入の旧 read-modify-write だけを再現する偽ストアです。");

        public bool RemoveInvite(string userId) => false;

        public IEnumerable<KeyValuePair<string, PartyInviteData>> GetAllInvites()
            => Array.Empty<KeyValuePair<string, PartyInviteData>>();

        public bool TryDisbandAbandonedParty(string partyId, long expectedRevision, DateTime nowUtc)
            => throw new NotSupportedException("加入の旧 read-modify-write だけを再現する偽ストアです。");

        private void Overwrite(PartyData party)
        {
            foreach (string userId in _userParties
                         .Where(pair => string.Equals(pair.Value, party.PartyId, StringComparison.Ordinal))
                         .Select(pair => pair.Key)
                         .ToArray())
            {
                _userParties.Remove(userId);
            }

            _parties[party.PartyId] = party;
            foreach (string userId in party.Members)
                _userParties[userId] = party.PartyId;
        }

        private static PartyData Clone(PartyData party) => new()
        {
            PartyId = party.PartyId,
            LeaderUserId = party.LeaderUserId,
            Members = party.Members.ToArray(),
            Revision = party.Revision,
        };
    }

    /// <summary>パーティ版と同じ後書き消失をギルドでも再現する旧方式の偽物。</summary>
    private sealed class LegacyReadModifyWriteGuildStore : IGuildStore
    {
        private readonly Dictionary<string, GuildData> _guilds = new(StringComparer.Ordinal);
        private readonly Dictionary<(string GuildId, long Revision), GuildData> _observed = new();
        private readonly Dictionary<string, string> _userGuilds = new(StringComparer.Ordinal);

        public bool TryGetGuild(string guildId, [NotNullWhen(true)] out GuildData? guild)
        {
            if (!_guilds.TryGetValue(guildId, out GuildData? current))
            {
                guild = null;
                return false;
            }

            guild = Clone(current);
            _observed[(guildId, guild.Revision)] = guild;
            return true;
        }

        public bool TryGetGuildIdByUser(string userId, [NotNullWhen(true)] out string? guildId)
            => _userGuilds.TryGetValue(userId, out guildId);

        public GuildWriteResult TryCreateGuild(string guildId, string name, string masterUserId)
        {
            if (_guilds.ContainsKey(guildId))
                return GuildWriteResult.Reject(GuildWriteRejection.GuildIdInUse);

            var guild = new GuildData
            {
                GuildId = guildId,
                Name = name,
                MasterUserId = masterUserId,
                Members = new List<string> { masterUserId },
                Revision = 1,
            };
            Overwrite(guild);
            return GuildWriteResult.Ok(guild);
        }

        public GuildWriteResult TryAddMember(string guildId, long expectedRevision, string userId, int maxMembers)
        {
            if (_userGuilds.ContainsKey(userId))
                return GuildWriteResult.Reject(GuildWriteRejection.UserAlreadyInGuild);
            if (!_observed.TryGetValue((guildId, expectedRevision), out GuildData? staleSnapshot))
                return GuildWriteResult.Reject(GuildWriteRejection.GuildNotFound);
            if (staleSnapshot.Members.Count >= maxMembers)
                return GuildWriteResult.Reject(GuildWriteRejection.GuildFull);

            var updated = new GuildData
            {
                GuildId = staleSnapshot.GuildId,
                Name = staleSnapshot.Name,
                MasterUserId = staleSnapshot.MasterUserId,
                Members = staleSnapshot.Members.Append(userId).ToArray(),
                Revision = staleSnapshot.Revision + 1,
            };
            Overwrite(updated);
            return GuildWriteResult.Ok(updated);
        }

        public GuildWriteResult TryRemoveMember(string guildId, long expectedRevision, string userId)
            => throw new NotSupportedException("加入の旧 read-modify-write だけを再現する偽ストアです。");

        public bool TryGetInvite(string userId, out GuildInviteData invite)
        {
            invite = default;
            return false;
        }

        public void SaveInvite(string userId, GuildInviteData invite)
            => throw new NotSupportedException("加入の旧 read-modify-write だけを再現する偽ストアです。");

        public bool RemoveInvite(string userId) => false;

        public IEnumerable<GuildData> GetAllGuilds() => _guilds.Values.ToArray();

        public IEnumerable<KeyValuePair<string, GuildInviteData>> GetAllInvites()
            => Array.Empty<KeyValuePair<string, GuildInviteData>>();

        public void ReplaceAll(IEnumerable<GuildData> guilds)
            => throw new NotSupportedException("加入の旧 read-modify-write だけを再現する偽ストアです。");

        private void Overwrite(GuildData guild)
        {
            foreach (string userId in _userGuilds
                         .Where(pair => string.Equals(pair.Value, guild.GuildId, StringComparison.Ordinal))
                         .Select(pair => pair.Key)
                         .ToArray())
            {
                _userGuilds.Remove(userId);
            }

            _guilds[guild.GuildId] = guild;
            foreach (string userId in guild.Members)
                _userGuilds[userId] = guild.GuildId;
        }

        private static GuildData Clone(GuildData guild) => new()
        {
            GuildId = guild.GuildId,
            Name = guild.Name,
            MasterUserId = guild.MasterUserId,
            Members = guild.Members.ToArray(),
            Revision = guild.Revision,
        };
    }

    private sealed class CountingPartyStore : IPartyStore
    {
        private readonly IPartyStore _inner;

        public CountingPartyStore(IPartyStore inner) => _inner = inner;

        public int StaleCount { get; private set; }

        public bool TryGetParty(string partyId, [NotNullWhen(true)] out PartyData? party) => _inner.TryGetParty(partyId, out party);
        public bool TryGetPartyIdByUser(string userId, [NotNullWhen(true)] out string? partyId) => _inner.TryGetPartyIdByUser(userId, out partyId);
        public PartyWriteResult TryCreateParty(string partyId, string leaderUserId) => Count(_inner.TryCreateParty(partyId, leaderUserId));
        public PartyWriteResult TryAddMember(string partyId, long expectedRevision, string userId, int maxMembers) => Count(_inner.TryAddMember(partyId, expectedRevision, userId, maxMembers));
        public PartyWriteResult TryRemoveMember(string partyId, long expectedRevision, string userId, string? preferredSuccessorUserId, int disbandWhenAtMost) => Count(_inner.TryRemoveMember(partyId, expectedRevision, userId, preferredSuccessorUserId, disbandWhenAtMost));
        public PartyWriteResult TrySetLeader(string partyId, long expectedRevision, string newLeaderUserId) => Count(_inner.TrySetLeader(partyId, expectedRevision, newLeaderUserId));
        public PartyWriteResult TryDisband(string partyId, long expectedRevision) => Count(_inner.TryDisband(partyId, expectedRevision));
        public bool TryGetInvite(string userId, out PartyInviteData invite) => _inner.TryGetInvite(userId, out invite);
        public bool TrySaveInvite(string userId, PartyInviteData invite, long expectedPartyRevision, DateTime nowUtc, out PartyInviteData? replacedInvite)
            => _inner.TrySaveInvite(userId, invite, expectedPartyRevision, nowUtc, out replacedInvite);
        public bool RemoveInvite(string userId) => _inner.RemoveInvite(userId);
        public IEnumerable<KeyValuePair<string, PartyInviteData>> GetAllInvites() => _inner.GetAllInvites();
        public bool TryDisbandAbandonedParty(string partyId, long expectedRevision, DateTime nowUtc)
            => _inner.TryDisbandAbandonedParty(partyId, expectedRevision, nowUtc);

        private PartyWriteResult Count(PartyWriteResult result)
        {
            if (result.Outcome == StoreWriteOutcome.Stale)
                StaleCount++;
            return result;
        }
    }

    private sealed class CountingGuildStore : IGuildStore
    {
        private readonly IGuildStore _inner;

        public CountingGuildStore(IGuildStore inner) => _inner = inner;

        public int StaleCount { get; private set; }

        public bool TryGetGuild(string guildId, [NotNullWhen(true)] out GuildData? guild) => _inner.TryGetGuild(guildId, out guild);
        public bool TryGetGuildIdByUser(string userId, [NotNullWhen(true)] out string? guildId) => _inner.TryGetGuildIdByUser(userId, out guildId);
        public GuildWriteResult TryCreateGuild(string guildId, string name, string masterUserId) => Count(_inner.TryCreateGuild(guildId, name, masterUserId));
        public GuildWriteResult TryAddMember(string guildId, long expectedRevision, string userId, int maxMembers) => Count(_inner.TryAddMember(guildId, expectedRevision, userId, maxMembers));
        public GuildWriteResult TryRemoveMember(string guildId, long expectedRevision, string userId) => Count(_inner.TryRemoveMember(guildId, expectedRevision, userId));
        public bool TryGetInvite(string userId, out GuildInviteData invite) => _inner.TryGetInvite(userId, out invite);
        public void SaveInvite(string userId, GuildInviteData invite) => _inner.SaveInvite(userId, invite);
        public bool RemoveInvite(string userId) => _inner.RemoveInvite(userId);
        public IEnumerable<GuildData> GetAllGuilds() => _inner.GetAllGuilds();
        public IEnumerable<KeyValuePair<string, GuildInviteData>> GetAllInvites() => _inner.GetAllInvites();
        public void ReplaceAll(IEnumerable<GuildData> guilds) => _inner.ReplaceAll(guilds);

        private GuildWriteResult Count(GuildWriteResult result)
        {
            if (result.Outcome == StoreWriteOutcome.Stale)
                StaleCount++;
            return result;
        }
    }
}
