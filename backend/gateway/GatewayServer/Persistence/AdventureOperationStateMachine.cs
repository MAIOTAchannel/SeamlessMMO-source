using System;
using System.Collections.Generic;
using System.Linq;

namespace GatewayServer.Persistence
{
    /// <summary>
    /// ユーザー個別の adventure operation を、保存前に判定し保存確定後にだけ進める純粋状態機械。
    ///
    /// 呼び出し側は <see cref="Evaluate"/> が <see cref="AdventureOperationDecisionKind.Execute"/>
    /// を返した場合だけ業務処理を行い、その成功または確定的な業務失敗を
    /// <see cref="RecordTerminal"/> で得た State と同じ snapshot に入れて CAS 保存する。
    /// 保存に失敗した場合は返された State を採用せず、保存済み State から再評価するため、同じ
    /// sequence は再試行可能である。I/O、時計、Gateway ownership、Zone の撃破 sequence は扱わない。
    /// </summary>
    internal static class AdventureOperationStateMachine
    {
        public const int MaxPermitWatermarks = 16;
        public const int MaxRecentOperationResults = 64;
        public const int MaxPersonalCooldowns = 64;
        public const int MaxTrailRecoveryVersion = 1_000;
        public const long MaxPermitEpoch = int.MaxValue;
        public const long MaxOperationSequence = int.MaxValue;
        public const int MaxFingerprintLength = 128;
        public const int MaxResultCodeLength = 64;
        public const int MaxResultMessageLength = 512;
        public const int MaxCooldownIdLength = 64;

        /// <summary>保存済み状態を安全な上限へ正規化する。旧 JSON の既定値もそのまま受け入れる。</summary>
        public static AdventureProgressStateDto Normalize(AdventureProgressStateDto? state)
        {
            state ??= new AdventureProgressStateDto();

            AdventureCooldownDto[] cooldowns = (state.PersonalCooldowns ?? Array.Empty<AdventureCooldownDto>())
                .Where(IsValidCooldown)
                .GroupBy(cooldown => cooldown.CooldownId, StringComparer.Ordinal)
                .Select(group => group.OrderByDescending(item => item.AvailableAtUnixMilliseconds).First())
                .OrderBy(cooldown => cooldown.CooldownId, StringComparer.Ordinal)
                .Take(MaxPersonalCooldowns)
                .ToArray();

            AdventurePermitWatermarkDto[] watermarks = (state.PermitWatermarks ?? Array.Empty<AdventurePermitWatermarkDto>())
                .Where(IsValidWatermark)
                .GroupBy(watermark => watermark.PermitEpoch)
                .Select(group => group.OrderByDescending(item => item.LastTerminalSequence).First())
                .OrderByDescending(watermark => watermark.PermitEpoch)
                .Take(MaxPermitWatermarks)
                .OrderBy(watermark => watermark.PermitEpoch)
                .ToArray();

            // 復元した JSON を無制限にメモリへ持ち込ませない。watermark は台帳とは別なので、
            // 古い台帳を捨てても sequence の再適用は許可されない。
            AdventureOperationResultDto[] results = (state.RecentOperationResults ?? Array.Empty<AdventureOperationResultDto>())
                .Select(NormalizeStoredResult)
                .Where(result => result != null)
                .Select(result => result!)
                .GroupBy(result => (result.PermitEpoch, result.Sequence))
                // 同一 epoch/sequence の破損・競合入力は、JSON 配列の並び順に依存させない。
                // fingerprint だけでなく終端結果の全フィールドで固定順に 1 件を選ぶ。
                .Select(group => group
                    .OrderBy(result => result.Fingerprint, StringComparer.Ordinal)
                    .ThenBy(result => result.Succeeded)
                    .ThenBy(result => result.ResultCode, StringComparer.Ordinal)
                    .ThenBy(result => result.Message, StringComparer.Ordinal)
                    .First())
                .OrderByDescending(result => result.PermitEpoch)
                .ThenByDescending(result => result.Sequence)
                .Take(MaxRecentOperationResults)
                .OrderBy(result => result.PermitEpoch)
                .ThenBy(result => result.Sequence)
                .ToArray();

            return new AdventureProgressStateDto
            {
                TrailRecoveryVersion = Math.Clamp(state.TrailRecoveryVersion, 0, MaxTrailRecoveryVersion),
                PersonalCooldowns = Array.AsReadOnly(cooldowns),
                PermitWatermarks = Array.AsReadOnly(watermarks),
                RecentOperationResults = Array.AsReadOnly(results),
            };
        }

        /// <summary>
        /// operation の実行可否または保存済み終端結果の再送可否を返す。
        /// このメソッド自体は状態を前進させない。
        /// </summary>
        public static AdventureOperationEvaluation Evaluate(
            AdventureProgressStateDto? state,
            AdventureOperationRequest request)
        {
            AdventureProgressStateDto normalized = Normalize(state);
            if (!IsValidRequest(request))
                return new AdventureOperationEvaluation(AdventureOperationDecisionKind.InvalidRequest, normalized, null);

            AdventurePermitWatermarkDto? highestWatermark = normalized.PermitWatermarks
                .OrderByDescending(watermark => watermark.PermitEpoch)
                .FirstOrDefault();
            if (highestWatermark != null && request.PermitEpoch < highestWatermark.PermitEpoch)
                return new AdventureOperationEvaluation(AdventureOperationDecisionKind.StalePermitEpoch, normalized, null);

            AdventurePermitWatermarkDto? watermark = normalized.PermitWatermarks
                .SingleOrDefault(candidate => candidate.PermitEpoch == request.PermitEpoch);
            long lastSequence = watermark?.LastTerminalSequence ?? 0;
            if (request.Sequence > lastSequence + 1L)
                return new AdventureOperationEvaluation(AdventureOperationDecisionKind.SequenceGap, normalized, null);

            if (request.Sequence == lastSequence + 1L)
                return new AdventureOperationEvaluation(AdventureOperationDecisionKind.Execute, normalized, null);

            AdventureOperationResultDto? stored = normalized.RecentOperationResults
                .SingleOrDefault(result =>
                    result.PermitEpoch == request.PermitEpoch && result.Sequence == request.Sequence);
            if (stored == null)
            {
                // 台帳が既に切り詰められていても watermark 以下は決して実行へ戻さない。
                return new AdventureOperationEvaluation(AdventureOperationDecisionKind.StaleOrExpiredSequence, normalized, null);
            }

            if (!string.Equals(stored.Fingerprint, request.Fingerprint, StringComparison.Ordinal))
                return new AdventureOperationEvaluation(AdventureOperationDecisionKind.FingerprintMismatch, normalized, null);

            return new AdventureOperationEvaluation(
                AdventureOperationDecisionKind.ReplayTerminalResult,
                normalized,
                ToTerminalResult(stored));
        }

        /// <summary>
        /// 実行済み operation の終端結果を保存用 state へ記録する。
        /// 確定的な業務失敗（例えば所持品満杯）も <paramref name="terminalResult"/> として記録できる。
        /// 一方、保存失敗・CAS 競合などの再試行可能な失敗ではこのメソッドを呼ばない。
        /// </summary>
        public static AdventureOperationTransition RecordTerminal(
            AdventureProgressStateDto? state,
            AdventureOperationRequest request,
            AdventureOperationTerminalResult terminalResult)
        {
            AdventureOperationEvaluation evaluation = Evaluate(state, request);
            if (evaluation.Kind != AdventureOperationDecisionKind.Execute)
                return new AdventureOperationTransition(evaluation.Kind, evaluation.State, evaluation.TerminalResult);

            AdventureOperationTerminalResult? normalizedTerminalResult = NormalizeTerminalResult(terminalResult);
            if (!IsValidTerminalResult(normalizedTerminalResult))
            {
                return new AdventureOperationTransition(
                    AdventureOperationDecisionKind.InvalidTerminalResult,
                    evaluation.State,
                    null);
            }

            AdventureOperationResultDto entry = new()
            {
                PermitEpoch = request.PermitEpoch,
                Sequence = request.Sequence,
                Fingerprint = request.Fingerprint,
                Succeeded = normalizedTerminalResult!.Succeeded,
                ResultCode = normalizedTerminalResult.ResultCode,
                Message = normalizedTerminalResult.Message,
            };

            List<AdventurePermitWatermarkDto> watermarks = evaluation.State.PermitWatermarks
                .Where(watermark => watermark.PermitEpoch != request.PermitEpoch)
                .Append(new AdventurePermitWatermarkDto
                {
                    PermitEpoch = request.PermitEpoch,
                    LastTerminalSequence = request.Sequence,
                })
                .OrderByDescending(watermark => watermark.PermitEpoch)
                .Take(MaxPermitWatermarks)
                .OrderBy(watermark => watermark.PermitEpoch)
                .ToList();

            List<AdventureOperationResultDto> results = evaluation.State.RecentOperationResults
                .Where(result => result.PermitEpoch != request.PermitEpoch || result.Sequence != request.Sequence)
                .Append(entry)
                .OrderByDescending(result => result.PermitEpoch)
                .ThenByDescending(result => result.Sequence)
                .Take(MaxRecentOperationResults)
                .OrderBy(result => result.PermitEpoch)
                .ThenBy(result => result.Sequence)
                .ToList();

            AdventureProgressStateDto next = Normalize(evaluation.State with
            {
                PermitWatermarks = watermarks,
                RecentOperationResults = results,
            });
            return new AdventureOperationTransition(
                AdventureOperationDecisionKind.RecordedTerminalResult,
                next,
                normalizedTerminalResult);
        }

        private static bool IsValidRequest(AdventureOperationRequest request)
            => request.PermitEpoch is > 0 and <= MaxPermitEpoch
               && request.Sequence is > 0 and <= MaxOperationSequence
               && !string.IsNullOrWhiteSpace(request.Fingerprint)
               && request.Fingerprint.Length <= MaxFingerprintLength;

        private static bool IsValidCooldown(AdventureCooldownDto cooldown)
            => cooldown != null
               && !string.IsNullOrWhiteSpace(cooldown.CooldownId)
               && cooldown.CooldownId.Length <= MaxCooldownIdLength
               && cooldown.AvailableAtUnixMilliseconds >= 0;

        private static bool IsValidWatermark(AdventurePermitWatermarkDto watermark)
            => watermark != null
               && watermark.PermitEpoch is > 0 and <= MaxPermitEpoch
               && watermark.LastTerminalSequence is > 0 and <= MaxOperationSequence;

        private static AdventureOperationResultDto? NormalizeStoredResult(AdventureOperationResultDto? result)
        {
            if (result == null)
                return null;

            AdventureOperationResultDto normalized = result with { Message = result.Message ?? string.Empty };
            return IsValidStoredResult(normalized) ? normalized : null;
        }

        private static bool IsValidStoredResult(AdventureOperationResultDto result)
            => result != null
               && result.PermitEpoch is > 0 and <= MaxPermitEpoch
               && result.Sequence is > 0 and <= MaxOperationSequence
               && !string.IsNullOrWhiteSpace(result.Fingerprint)
               && result.Fingerprint.Length <= MaxFingerprintLength
               && IsValidTerminalResult(ToTerminalResult(result));

        private static AdventureOperationTerminalResult? NormalizeTerminalResult(AdventureOperationTerminalResult? result)
            => result == null ? null : result with { Message = result.Message ?? string.Empty };

        private static bool IsValidTerminalResult(AdventureOperationTerminalResult? result)
            => result != null
               && !string.IsNullOrWhiteSpace(result.ResultCode)
               && result.ResultCode.Length <= MaxResultCodeLength
               && result.Message.Length <= MaxResultMessageLength;

        private static AdventureOperationTerminalResult ToTerminalResult(AdventureOperationResultDto result)
            => new(result.Succeeded, result.ResultCode, result.Message ?? string.Empty);
    }

    /// <summary>Gateway が permit に結び付けて渡す、ユーザー個別の操作識別子。</summary>
    internal sealed record AdventureOperationRequest(long PermitEpoch, long Sequence, string Fingerprint);

    /// <summary>保存され再送可能な操作の終端応答。</summary>
    internal sealed record AdventureOperationTerminalResult(bool Succeeded, string ResultCode, string Message = "");

    internal enum AdventureOperationDecisionKind
    {
        InvalidRequest,
        StalePermitEpoch,
        SequenceGap,
        StaleOrExpiredSequence,
        FingerprintMismatch,
        Execute,
        ReplayTerminalResult,
        InvalidTerminalResult,
        RecordedTerminalResult,
    }

    /// <summary><see cref="AdventureOperationStateMachine.Evaluate"/> の純粋な判定結果。</summary>
    internal sealed record AdventureOperationEvaluation(
        AdventureOperationDecisionKind Kind,
        AdventureProgressStateDto State,
        AdventureOperationTerminalResult? TerminalResult);

    /// <summary><see cref="AdventureOperationStateMachine.RecordTerminal"/> の保存候補。</summary>
    internal sealed record AdventureOperationTransition(
        AdventureOperationDecisionKind Kind,
        AdventureProgressStateDto State,
        AdventureOperationTerminalResult? TerminalResult);
}
