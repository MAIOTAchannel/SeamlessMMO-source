using System;
using System.Collections.Generic;
using System.Threading;

namespace GatewayServer
{
    /// <summary>
    /// 保留中のスキル実行情報。
    /// </summary>
    internal readonly record struct PendingSkillExecution(
        string SkillId,
        long ExecutionId,
        DateTime RequestedUtc);

    /// <summary>
    /// スキル実行要求の連打防止・保留管理、およびゾーンサーバーからの実行結果照合・クールダウン確定を管理します。
    /// </summary>
    internal sealed class SkillExecutionCoordinator
    {
        private static readonly TimeSpan SkillExecutionTimeout = TimeSpan.FromSeconds(3.0);

        private readonly SkillService _skillService;
        private readonly Dictionary<string, PendingSkillExecution> _pendingBySession = new(StringComparer.Ordinal);
        // A drain is an admission fence, not a request to discard an in-flight correlation.
        // It remains until the transfer coordinator explicitly aborts or retires this source.
        private readonly HashSet<string> _drainingSessions = new(StringComparer.Ordinal);
        private readonly object _lock = new();
        private long _nextExecutionId;
        internal Action? BeforeFinalTransferAdmissionCheckForTest { get; set; }
        internal Action? BeforeSuccessfulCooldownCommitForTest { get; set; }

        public SkillExecutionCoordinator(SkillService skillService)
        {
            _skillService = skillService ?? throw new ArgumentNullException(nameof(skillService));
        }

        /// <summary>
        /// スキル実行の開始判定を行います。
        /// 連打防止・スキル存在・CanUse判定を行い、合格した場合は一意な ExecutionId を発行して保留状態に登録します。
        /// </summary>
        public bool TryStartExecution(
            string sessionId,
            string userId,
            string skillId,
            int userLevel,
            DateTime nowUtc,
            out long executionId,
            out SkillDefinition definition,
            out string rejectReason)
        {
            executionId = 0;
            definition = default!;
            rejectReason = string.Empty;

            lock (_lock)
            {
                if (_drainingSessions.Contains(sessionId))
                {
                    rejectReason = "TransferDraining";
                    return false;
                }
            }

            if (!_skillService.TryGetDefinition(skillId, out definition))
            {
                rejectReason = "UnknownSkill";
                return false;
            }

            // 連打防止: 応答待ちのスキル実行が存在し、タイムアウト（3秒）前であれば追加要求を拒否する
            lock (_lock)
            {
                if (_pendingBySession.TryGetValue(sessionId, out PendingSkillExecution pending))
                {
                    if (nowUtc - pending.RequestedUtc <= SkillExecutionTimeout)
                    {
                        rejectReason = "ExecutionInFlight";
                        return false;
                    }

                    // タイムアウト済みの古い保留は破棄して続行
                    _pendingBySession.Remove(sessionId);
                }
            }

            // クールダウンはまだ開始せず、使用可能かどうかの事前判定を行う
            SkillCommandResult result = _skillService.CanUse(userId, skillId, userLevel, nowUtc);
            if (result != SkillCommandResult.Changed)
            {
                rejectReason = result.ToString();
                return false;
            }

            executionId = Interlocked.Increment(ref _nextExecutionId);

            BeforeFinalTransferAdmissionCheckForTest?.Invoke();
            lock (_lock)
            {
                if (_drainingSessions.Contains(sessionId))
                {
                    executionId = 0;
                    rejectReason = "TransferDraining";
                    return false;
                }
                if (_pendingBySession.TryGetValue(sessionId, out PendingSkillExecution pending))
                {
                    if (nowUtc - pending.RequestedUtc <= SkillExecutionTimeout)
                    {
                        executionId = 0;
                        rejectReason = "ExecutionInFlight";
                        return false;
                    }
                    _pendingBySession.Remove(sessionId);
                }
                _pendingBySession[sessionId] = new PendingSkillExecution(definition.Id, executionId, nowUtc);
            }

            return true;
        }

        /// <summary>
        /// ゾーンサーバーから届いたスキル効果の実行結果を照合します。
        /// 未要求・ExecutionId不一致・SkillId不一致・タイムアウトはすべて false で拒否・破棄します。
        /// 整合していれば保留を消費し、成功時（Success=true）のみクールダウンを確定します。
        /// </summary>
        public bool TryProcessResult(
            string sessionId,
            string userId,
            int userLevel,
            ExecuteSkillResultPacket packet,
            DateTime nowUtc,
            out SkillCommandResult? useResult)
        {
            useResult = null;
            if (packet == null)
                return false;

            PendingSkillExecution pending;
            lock (_lock)
            {
                if (!_pendingBySession.TryGetValue(sessionId, out pending))
                    return false;

                // 未要求・別 ExecutionId の応答は破棄
                if (pending.ExecutionId != packet.ExecutionId)
                    return false;

                // スキル ID 照合
                if (!string.Equals(pending.SkillId, packet.SkillId, StringComparison.Ordinal))
                    return false;

                // タイムアウト判定
                if (nowUtc - pending.RequestedUtc > SkillExecutionTimeout)
                {
                    _pendingBySession.Remove(sessionId);
                    return false;
                }

                // Keep the correlation visible to transfer drain until a successful result has
                // committed its authoritative cooldown under the same lock.
                if (packet.Success)
                {
                    BeforeSuccessfulCooldownCommitForTest?.Invoke();
                    useResult = _skillService.Use(userId, packet.SkillId, userLevel, nowUtc);
                }
                _pendingBySession.Remove(sessionId);
            }

            return true;
        }

        /// <summary>
        /// セッション切断時に保留中のスキル実行をクリーンアップします。
        /// </summary>
        public void RemoveSession(string sessionId)
        {
            lock (_lock)
            {
                _pendingBySession.Remove(sessionId);
                _drainingSessions.Remove(sessionId);
            }
        }

        /// <summary>
        /// Closes new admission for this source session. Existing pending work remains owned by
        /// this coordinator and can only finish through its normal result path or the existing
        /// three-second timeout.
        /// </summary>
        public bool TryBeginTransferDrain(string sessionId, DateTime nowUtc, out bool complete)
        {
            complete = false;
            if (string.IsNullOrEmpty(sessionId)) return false;
            lock (_lock)
            {
                _drainingSessions.Add(sessionId);
                if (_pendingBySession.TryGetValue(sessionId, out PendingSkillExecution pending))
                {
                    if (nowUtc - pending.RequestedUtc <= SkillExecutionTimeout) return true;
                    // This is the same terminal timeout that TryProcessResult observes. It is
                    // intentionally not a drain shortcut.
                    _pendingBySession.Remove(sessionId);
                }
                complete = true;
                return true;
            }
        }

        /// <summary>Only an exact transfer abort may reopen the source admission fence.</summary>
        public void AbortTransferDrain(string sessionId)
        {
            lock (_lock) _drainingSessions.Remove(sessionId);
        }

        public bool IsTransferDrainingForTest(string sessionId)
        {
            lock (_lock) return _drainingSessions.Contains(sessionId);
        }

        public void RegisterPendingForTest(string sessionId, string skillId, long executionId, DateTime requestedUtc)
        {
            lock (_lock)
            {
                _pendingBySession[sessionId] = new PendingSkillExecution(skillId, executionId, requestedUtc);
            }
        }

        public bool HasPendingForTest(string sessionId)
        {
            lock (_lock)
            {
                return _pendingBySession.ContainsKey(sessionId);
            }
        }

        public void ClearPendingForTest()
        {
            lock (_lock)
            {
                _pendingBySession.Clear();
            }
        }
    }
}
