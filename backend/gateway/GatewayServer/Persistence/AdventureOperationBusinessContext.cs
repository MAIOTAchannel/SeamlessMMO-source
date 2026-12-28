using System;
using System.Collections.Generic;
using System.Linq;

namespace GatewayServer.Persistence
{
    /// <summary>
    /// adventure operation の純粋な業務 callback に渡す、保存候補の限定編集口。
    /// watermark と終端結果台帳は公開せず、Coordinator が保存直前にだけ更新する。
    /// </summary>
    internal sealed class AdventureOperationBusinessContext
    {
        private int _trailRecoveryVersion;
        private readonly Dictionary<string, long> _cooldownsById;

        internal AdventureOperationBusinessContext(AdventureProgressStateDto state)
        {
            AdventureProgressStateDto normalized = AdventureOperationStateMachine.Normalize(state);
            _trailRecoveryVersion = normalized.TrailRecoveryVersion;
            _cooldownsById = normalized.PersonalCooldowns.ToDictionary(
                cooldown => cooldown.CooldownId,
                cooldown => cooldown.AvailableAtUnixMilliseconds,
                StringComparer.Ordinal);
        }

        /// <summary>callback が開始した時点の、または callback が更新した trail 復旧版。</summary>
        public int TrailRecoveryVersion => _trailRecoveryVersion;

        /// <summary>callback が参照できる個人CD。返す collection は変更不能。</summary>
        public IReadOnlyList<AdventureCooldownDto> PersonalCooldowns => Array.AsReadOnly(
            _cooldownsById
                .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => new AdventureCooldownDto
                {
                    CooldownId = pair.Key,
                    AvailableAtUnixMilliseconds = pair.Value,
                })
                .ToArray());

        /// <summary>trail の一回限り復旧版を更新する。</summary>
        public void SetTrailRecoveryVersion(int version)
        {
            if (version < 0 || version > AdventureOperationStateMachine.MaxTrailRecoveryVersion)
                throw new ArgumentOutOfRangeException(nameof(version));
            _trailRecoveryVersion = version;
        }

        /// <summary>個人CDを設定する。時刻は Unix milliseconds。</summary>
        public void SetPersonalCooldown(string cooldownId, long availableAtUnixMilliseconds)
        {
            if (string.IsNullOrWhiteSpace(cooldownId) ||
                cooldownId.Length > AdventureOperationStateMachine.MaxCooldownIdLength)
            {
                throw new ArgumentException("Cooldown ID is invalid.", nameof(cooldownId));
            }

            if (availableAtUnixMilliseconds < 0)
                throw new ArgumentOutOfRangeException(nameof(availableAtUnixMilliseconds));

            if (!_cooldownsById.ContainsKey(cooldownId) &&
                _cooldownsById.Count >= AdventureOperationStateMachine.MaxPersonalCooldowns)
            {
                // Normalize が黙って新規 ID を落とすと、callback は CD 設定済みと誤認して
                // operation だけ確定してしまう。上限時の新規追加は明示的に失敗させる。
                throw new InvalidOperationException("Personal cooldown limit reached.");
            }

            _cooldownsById[cooldownId] = availableAtUnixMilliseconds;
        }

        /// <summary>指定した個人CDの削除。存在しなければ false。</summary>
        public bool RemovePersonalCooldown(string cooldownId)
            => !string.IsNullOrEmpty(cooldownId) && _cooldownsById.Remove(cooldownId);

        /// <summary>個人CDの時刻を読み取る。</summary>
        public bool TryGetPersonalCooldown(string cooldownId, out long availableAtUnixMilliseconds)
            => _cooldownsById.TryGetValue(cooldownId, out availableAtUnixMilliseconds);

        internal AdventureProgressStateDto ApplyTo(AdventureProgressStateDto state)
            => AdventureOperationStateMachine.Normalize(state with
            {
                TrailRecoveryVersion = _trailRecoveryVersion,
                PersonalCooldowns = PersonalCooldowns,
            });
    }
}
