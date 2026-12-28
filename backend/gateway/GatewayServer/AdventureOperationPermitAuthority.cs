using System;
using System.Collections.Generic;

namespace GatewayServer
{
    /// <summary>
    /// クライアントが提示する permit を、現在の Gateway 内セッションへ照合するだけの短期台帳です。
    /// 永続 watermark は PlayerProgressCoordinator が担当し、この台帳は所有・転送・期限の fencing を担います。
    /// </summary>
    internal sealed class AdventureOperationPermitAuthority
    {
        internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(20);
        internal static readonly TimeSpan RefreshLeadTime = TimeSpan.FromMinutes(2);
        // 応答喪失時だけ旧 token の再送を許す。通常操作では旧 token は直ちに無効です。
        internal static readonly TimeSpan RefreshReplacementGrace = TimeSpan.FromSeconds(30);
        private const int MaxOutstandingPermits = 4096;
        private const int MaxRefreshAliasesPerSession = 2;

        private readonly Dictionary<string, IssuedAdventureOperationPermit> _byPermit = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _permitBySession = new(StringComparer.Ordinal);
        // old token -> replacement。session 側の LinkedList node を持つので期限・revoke の双方で O(1)。
        private readonly Dictionary<string, RefreshReplacement> _refreshReplacementByOldPermit = new(StringComparer.Ordinal);
        private readonly Dictionary<string, LinkedList<string>> _refreshAliasesBySession = new(StringComparer.Ordinal);
        // current permit は session ごとに 1 件、全体でも MaxOutstandingPermits 件で有界なので、
        // expiry heap に載せない。expired current を保持して refresh recovery が ownership/binding を
        // 再検証できるようにし、heap は superseded token の 30 秒 grace だけを掃除する。
        private readonly PriorityQueue<PermitExpiry, long> _expiryQueue = new();

        public IssuedAdventureOperationPermit Issue(GatewaySession session, long permitEpoch, DateTime nowUtc, string gatewayId)
        {
            if (!TryPrepareReplacement(session, permitEpoch, nowUtc, gatewayId,
                    out PreparedAdventureOperationPermitReplacement? prepared) || prepared == null)
                throw new InvalidOperationException("Adventure permit capacity exhausted.");
            if (!CommitReplacement(prepared, nowUtc))
                throw new InvalidOperationException("Adventure permit replacement changed before commit.");
            return prepared.Permit;
        }

        /// <summary>
        /// 転送など binding の再束縛で使う replacement の準備です。refresh 制限は適用しません。
        /// 送信成功後だけ CommitReplacement を呼ぶことで、送信失敗時に旧 permit を supersede しません。
        /// </summary>
        public bool TryPrepareReplacement(
            GatewaySession session, long permitEpoch, DateTime nowUtc, string gatewayId,
            out PreparedAdventureOperationPermitReplacement? prepared)
        {
            SweepExpired(nowUtc);
            return TryPrepareReplacementCore(session, permitEpoch, nowUtc, gatewayId, requireRefreshWindow: false, out prepared);
        }

        /// <summary>
        /// refresh request 専用です。残存期間が RefreshLeadTime を超える間は台帳を一切変えず、
        /// 同じ permit を返します。expired recovery は新規 replacement を許可します。
        /// </summary>
        public bool TryPrepareRefreshReplacement(
            GatewaySession session, long permitEpoch, DateTime nowUtc, string gatewayId,
            out PreparedAdventureOperationPermitReplacement? prepared)
        {
            SweepExpired(nowUtc);
            return TryPrepareReplacementCore(session, permitEpoch, nowUtc, gatewayId, requireRefreshWindow: true, out prepared);
        }

        public bool CommitReplacement(PreparedAdventureOperationPermitReplacement prepared, DateTime nowUtc)
        {
            if (prepared == null)
                return false;

            _permitBySession.TryGetValue(prepared.Permit.SessionId, out string? currentValue);
            if (!string.Equals(currentValue, prepared.PreviousPermitValue, StringComparison.Ordinal))
                return false;

            // Early refresh は staged packet を送っても台帳を変えない。同一 token を再確認するだけです。
            if (prepared.IsNoOp)
                return currentValue != null && string.Equals(currentValue, prepared.Permit.Value, StringComparison.Ordinal);

            if (currentValue != null)
                _byPermit.Remove(currentValue);
            _byPermit[prepared.Permit.Value] = prepared.Permit;
            _permitBySession[prepared.Permit.SessionId] = prepared.Permit.Value;
            if (currentValue != null)
                AddRefreshReplacement(currentValue, prepared.Permit, nowUtc.Add(RefreshReplacementGrace));
            return true;
        }

        public AdventurePermitValidation Validate(
            AdventureInteractionRequestPacket request, GatewaySession session, DateTime nowUtc, string gatewayId,
            SessionOwnershipLookup ownership, out IssuedAdventureOperationPermit? permit)
            => ValidateCore(request, session, nowUtc, gatewayId, ownership, allowExpiredPermit: false, out permit);

        public AdventurePermitValidation ValidateRefresh(
            AdventureOperationPermitRefreshRequestPacket request, GatewaySession session, DateTime nowUtc, string gatewayId,
            SessionOwnershipLookup ownership, out IssuedAdventureOperationPermit? permit)
        {
            if (request == null)
            {
                permit = null;
                return AdventurePermitValidation.Malformed;
            }

            return ValidateCore(new AdventureInteractionRequestPacket
            {
                AdventureOperationPermit = request.AdventureOperationPermit,
                SessionId = request.SessionId,
                ZoneInstanceId = request.ZoneInstanceId,
                TransferGeneration = request.TransferGeneration,
                OperationSequence = 1,
                InteractionExecutionId = Guid.Empty.ToString("N"),
            }, session, nowUtc, gatewayId, ownership, allowExpiredPermit: true, out permit);
        }

        /// <summary>session が現在有効な permit を持つか（転送先で無効化 packet を送るかの判定用）。</summary>
        public bool HasPermit(string sessionId) => !string.IsNullOrEmpty(sessionId) && _permitBySession.ContainsKey(sessionId);

        public void RevokeSession(string sessionId)
        {
            if (_permitBySession.Remove(sessionId, out string? permit))
                _byPermit.Remove(permit);

            if (!_refreshAliasesBySession.Remove(sessionId, out LinkedList<string>? aliases) || aliases == null)
                return;
            // aliases is bounded by MaxRefreshAliasesPerSession, so revoke is O(k bounded).
            foreach (string oldPermit in aliases)
                _refreshReplacementByOldPermit.Remove(oldPermit);
        }

        internal int OutstandingPermitCount => _byPermit.Count;
        internal int OutstandingRefreshAliasCount => _refreshReplacementByOldPermit.Count;
        internal int IndexedSessionCount => _permitBySession.Count + _refreshAliasesBySession.Count;
        // Tests use this only as a cost guard: a normal sweep inspects only due heap entries.
        internal long ExpiryDequeuedCount { get; private set; }

        private bool TryPrepareReplacementCore(
            GatewaySession session, long permitEpoch, DateTime nowUtc, string gatewayId, bool requireRefreshWindow,
            out PreparedAdventureOperationPermitReplacement? prepared)
        {
            _permitBySession.TryGetValue(session.SessionId, out string? previousValue);
            if (previousValue != null && _byPermit.TryGetValue(previousValue, out IssuedAdventureOperationPermit? current) &&
                requireRefreshWindow && current.ExpiresAtUtc > nowUtc && current.ExpiresAtUtc - nowUtc > RefreshLeadTime)
            {
                prepared = new PreparedAdventureOperationPermitReplacement(previousValue, current, IsNoOp: true);
                return true;
            }

            // current は session revoke でのみ除去する。期限 sweep が active を減らして recovery の
            // 根拠を失うことはないので、新規 session だけ MaxOutstandingPermits を予約する。
            if (previousValue == null && _byPermit.Count >= MaxOutstandingPermits)
            {
                SweepExpired(nowUtc);
                if (_byPermit.Count >= MaxOutstandingPermits)
                {
                    prepared = null;
                    return false;
                }
            }

            var permit = new IssuedAdventureOperationPermit(
                Guid.NewGuid().ToString("N"), permitEpoch, nowUtc.Add(Lifetime), session.UserId, session.SessionId,
                session.CurrentZoneId, session.CurrentZoneManagerId, session.CurrentTransferSequence, gatewayId,
                session.OwnershipFencingToken);
            prepared = new PreparedAdventureOperationPermitReplacement(previousValue, permit);
            return true;
        }

        private AdventurePermitValidation ValidateCore(
            AdventureInteractionRequestPacket request, GatewaySession session, DateTime nowUtc, string gatewayId,
            SessionOwnershipLookup ownership, bool allowExpiredPermit, out IssuedAdventureOperationPermit? permit)
        {
            permit = null;
            if (request == null || string.IsNullOrWhiteSpace(request.AdventureOperationPermit) ||
                request.OperationSequence <= 0 || request.OperationSequence > int.MaxValue ||
                !Guid.TryParseExact(request.InteractionExecutionId, "N", out _))
                return AdventurePermitValidation.Malformed;

            if (!_byPermit.TryGetValue(request.AdventureOperationPermit, out IssuedAdventureOperationPermit? found))
            {
                if (!allowExpiredPermit ||
                    !_refreshReplacementByOldPermit.TryGetValue(request.AdventureOperationPermit, out RefreshReplacement? replacement) ||
                    replacement.ExpiresAtUtc <= nowUtc)
                {
                    RemoveRefreshReplacement(request.AdventureOperationPermit);
                    return AdventurePermitValidation.UnknownOrSuperseded;
                }
                found = replacement.Permit;
            }
            if (!allowExpiredPermit && found.ExpiresAtUtc <= nowUtc)
                return AdventurePermitValidation.Expired;
            if (ownership.Status != SessionOwnershipStatus.OwnedBySelf || ownership.Ownership.IsLeaseExpired(nowUtc) ||
                !string.Equals(ownership.Ownership.SessionId, session.SessionId, StringComparison.Ordinal) ||
                !string.Equals(ownership.Ownership.GatewayId, gatewayId, StringComparison.Ordinal) ||
                ownership.Ownership.ZoneId != session.CurrentZoneId ||
                ownership.Ownership.FencingToken != found.OwnershipFencingToken ||
                ownership.Ownership.FencingToken != session.OwnershipFencingToken ||
                !string.Equals(found.GatewayId, gatewayId, StringComparison.Ordinal))
                return AdventurePermitValidation.OwnershipLost;
            if (!string.Equals(found.UserId, session.UserId, StringComparison.Ordinal) ||
                !string.Equals(found.SessionId, session.SessionId, StringComparison.Ordinal) || found.ZoneId != session.CurrentZoneId ||
                !string.Equals(found.ZoneInstanceId, session.CurrentZoneManagerId, StringComparison.Ordinal) ||
                found.TransferGeneration != session.CurrentTransferSequence ||
                !string.Equals(request.SessionId, session.SessionId, StringComparison.Ordinal) ||
                !string.Equals(request.ZoneInstanceId, session.CurrentZoneManagerId, StringComparison.Ordinal) ||
                request.TransferGeneration != session.CurrentTransferSequence)
                return AdventurePermitValidation.BindingMismatch;

            permit = found;
            return AdventurePermitValidation.Valid;
        }

        private void AddRefreshReplacement(string oldPermit, IssuedAdventureOperationPermit replacementPermit, DateTime expiresAtUtc)
        {
            RemoveRefreshReplacement(oldPermit);
            if (!_refreshAliasesBySession.TryGetValue(replacementPermit.SessionId, out LinkedList<string>? aliases))
            {
                aliases = new LinkedList<string>();
                _refreshAliasesBySession.Add(replacementPermit.SessionId, aliases);
            }

            LinkedListNode<string> node = aliases.AddLast(oldPermit);
            _refreshReplacementByOldPermit.Add(oldPermit,
                new RefreshReplacement(replacementPermit, expiresAtUtc, replacementPermit.SessionId, node));
            EnqueueExpiry(PermitExpiryKind.RefreshAlias, oldPermit, expiresAtUtc);
            while (aliases.Count > MaxRefreshAliasesPerSession)
                RemoveRefreshReplacement(aliases.First!.Value);
        }

        private void RemoveRefreshReplacement(string oldPermit)
        {
            if (!_refreshReplacementByOldPermit.Remove(oldPermit, out RefreshReplacement? replacement) || replacement == null)
                return;
            if (_refreshAliasesBySession.TryGetValue(replacement.SessionId, out LinkedList<string>? aliases) && aliases != null)
            {
                aliases.Remove(replacement.SessionNode);
                if (aliases.Count == 0)
                    _refreshAliasesBySession.Remove(replacement.SessionId);
            }
        }

        private void EnqueueExpiry(PermitExpiryKind kind, string value, DateTime expiresAtUtc)
            => _expiryQueue.Enqueue(new PermitExpiry(kind, value, expiresAtUtc), expiresAtUtc.Ticks);

        private void SweepExpired(DateTime nowUtc)
        {
            while (_expiryQueue.TryPeek(out PermitExpiry expiry, out long ticks) && ticks <= nowUtc.Ticks)
            {
                _expiryQueue.Dequeue();
                ExpiryDequeuedCount++;
                if (_refreshReplacementByOldPermit.TryGetValue(expiry.Value, out RefreshReplacement? replacement) &&
                    replacement.ExpiresAtUtc == expiry.ExpiresAtUtc)
                {
                    RemoveRefreshReplacement(expiry.Value);
                }
            }
        }

        private enum PermitExpiryKind { RefreshAlias }
        private readonly record struct PermitExpiry(PermitExpiryKind Kind, string Value, DateTime ExpiresAtUtc);
    }

    internal sealed record PreparedAdventureOperationPermitReplacement(
        string? PreviousPermitValue, IssuedAdventureOperationPermit Permit, bool IsNoOp = false);

    internal sealed class RefreshReplacement
    {
        public RefreshReplacement(IssuedAdventureOperationPermit permit, DateTime expiresAtUtc, string sessionId,
            LinkedListNode<string> sessionNode)
        {
            Permit = permit;
            ExpiresAtUtc = expiresAtUtc;
            SessionId = sessionId;
            SessionNode = sessionNode;
        }

        public IssuedAdventureOperationPermit Permit { get; }
        public DateTime ExpiresAtUtc { get; }
        public string SessionId { get; }
        public LinkedListNode<string> SessionNode { get; }
    }

    internal sealed record IssuedAdventureOperationPermit(
        string Value, long Epoch, DateTime ExpiresAtUtc, string UserId, string SessionId, int ZoneId,
        string ZoneInstanceId, int TransferGeneration, string GatewayId, long OwnershipFencingToken);

    internal enum AdventurePermitValidation { Valid, Malformed, UnknownOrSuperseded, Expired, BindingMismatch, OwnershipLost }

    /// <summary>permit の所有権照会は例外時に許可へ倒さないための小さい fail-closed 境界です。</summary>
    internal static class AdventurePermitOwnershipLookup
    {
        public static bool TryLookup(Func<SessionOwnershipLookup> lookup, out SessionOwnershipLookup ownership)
        {
            try
            {
                ownership = lookup();
                return true;
            }
            catch
            {
                ownership = SessionOwnershipLookup.NotFound;
                return false;
            }
        }
    }
}
