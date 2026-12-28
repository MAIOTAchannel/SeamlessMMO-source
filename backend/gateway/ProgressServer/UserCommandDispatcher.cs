namespace Seamless.Progress;

/// <summary>ユーザー単位で短い要求を直列化し、DB 障害時にも待機量を固定する。</summary>
internal sealed class UserCommandDispatcher
{
    private const int MaximumTrackedUsers = 32_768;
    private const int MaximumPendingCommands = 1_024;
    private const int MaximumRunningCommands = 128;
    private const int MaximumIdleScavengePerRun = 256;
    private static readonly TimeSpan QueueTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan IdleRetirement = TimeSpan.FromSeconds(10);

    private readonly object _sync = new();
    private readonly Dictionary<string, Gate> _gates = new(StringComparer.Ordinal);
    private readonly Queue<Gate> _idleCandidates = new();
    private readonly SemaphoreSlim _running;
    private readonly AsyncLocal<Lease?> _currentLease = new();
    private readonly TimeProvider _timeProvider;
    private readonly int _maximumTrackedUsers;
    private readonly int _maximumPendingCommands;
    private readonly int _perUserPendingCapacity;
    private readonly TimeSpan _queueTimeout;
    private int _pendingCommands;

    internal UserCommandDispatcher() : this(TimeProvider.System, null) { }

    internal UserCommandDispatcher(TimeProvider timeProvider, UserCommandDispatcherOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        options ??= new UserCommandDispatcherOptions();
        Validate(options);

        _timeProvider = timeProvider;
        _maximumTrackedUsers = options.MaximumTrackedUsers;
        _maximumPendingCommands = options.MaximumPendingCommands;
        _perUserPendingCapacity = options.PerUserPendingCapacity;
        _queueTimeout = options.QueueTimeout;
        _running = new SemaphoreSlim(options.MaximumRunningCommands, options.MaximumRunningCommands);
    }

    internal async Task<T?> RunAsync<T>(string userId, string operation, Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken) where T : class
    {
        ArgumentException.ThrowIfNullOrEmpty(userId);
        ArgumentNullException.ThrowIfNull(action);
        _ = operation;

        Lease? lease = TryAcquireLease(userId);
        if (lease is null) return null;

        bool userGateAcquired = false;
        bool runningAcquired = false;
        long queueStart = Timestamp();
        try
        {
            if (!await WaitWithinQueueAsync(lease.Gate.Semaphore, queueStart, cancellationToken)) return null;
            userGateAcquired = true;

            if (!await WaitWithinQueueAsync(_running, queueStart, cancellationToken)) return null;
            runningAcquired = true;

            Lease? previous = _currentLease.Value;
            _currentLease.Value = lease;
            try
            {
                // The timeout applies only while queued. Once the action starts, it receives the caller's token unchanged.
                return await action(cancellationToken);
            }
            finally { _currentLease.Value = previous; }
        }
        finally
        {
            if (runningAcquired) _running.Release();
            if (userGateAcquired) lease.Gate.Semaphore.Release();
            ReleaseLease(lease);
        }
    }

    internal bool TryAcceptMutation(string userId, string operation)
    {
        Lease? lease = _currentLease.Value;
        if (lease is null || !lease.IsActive || !StringComparer.Ordinal.Equals(lease.UserId, userId)) return false;
        return lease.Gate.TryAcceptMutation(operation, Timestamp(), _timeProvider);
    }

    internal int TrackedGateCount
    {
        get { lock (_sync) return _gates.Count; }
    }

    private Lease? TryAcquireLease(string userId)
    {
        lock (_sync)
        {
            if (_pendingCommands >= _maximumPendingCommands) return null;
            ScavengeIdleGatesLocked(Timestamp());
            while (true)
            {
                if (!_gates.TryGetValue(userId, out Gate? gate))
                {
                    if (_gates.Count >= _maximumTrackedUsers) return null;
                    gate = new Gate(userId);
                    _gates.Add(userId, gate);
                }

                // A retired entry must never be leased again. Revalidate the exact mapping while holding the same lock.
                if (gate.Retired || !_gates.TryGetValue(userId, out Gate? current) || !ReferenceEquals(gate, current)) continue;
                if (gate.LeaseCount >= _perUserPendingCapacity) return null;

                ++_pendingCommands;
                ++gate.LeaseCount;
                return new Lease(userId, gate);
            }
        }
    }

    private async Task<bool> WaitWithinQueueAsync(SemaphoreSlim semaphore, long queueStart, CancellationToken cancellationToken)
    {
        TimeSpan elapsed = _timeProvider.GetElapsedTime(queueStart);
        TimeSpan remaining = _queueTimeout - elapsed;
        return remaining > TimeSpan.Zero && await semaphore.WaitAsync(remaining, cancellationToken);
    }

    private void ReleaseLease(Lease lease)
    {
        lock (_sync)
        {
            lease.Deactivate();
            --_pendingCommands;
            --lease.Gate.LeaseCount;
            if (lease.Gate.LeaseCount != 0) return;

            lease.Gate.IdleSinceTimestamp = Timestamp();
            if (!lease.Gate.IdleCandidateQueued)
            {
                lease.Gate.IdleCandidateQueued = true;
                _idleCandidates.Enqueue(lease.Gate);
            }
        }
    }

    private void ScavengeIdleGatesLocked(long nowTimestamp)
    {
        int candidatesToScan = Math.Min(MaximumIdleScavengePerRun, _idleCandidates.Count);
        for (int scanned = 0; scanned < candidatesToScan; ++scanned)
        {
            Gate gate = _idleCandidates.Dequeue();
            gate.IdleCandidateQueued = false;
            if (gate.Retired || gate.LeaseCount != 0) continue;
            if (_timeProvider.GetElapsedTime(gate.IdleSinceTimestamp, nowTimestamp) <= IdleRetirement)
            {
                gate.IdleCandidateQueued = true;
                _idleCandidates.Enqueue(gate);
                continue;
            }
            if (_gates.TryGetValue(gate.UserId, out Gate? current) && ReferenceEquals(current, gate))
            {
                gate.Retired = true;
                _gates.Remove(gate.UserId);
            }
        }
    }

    private long Timestamp() => _timeProvider.GetTimestamp();

    private static void Validate(UserCommandDispatcherOptions options)
    {
        if (options.MaximumTrackedUsers <= 0) throw new ArgumentOutOfRangeException(nameof(options.MaximumTrackedUsers));
        if (options.MaximumPendingCommands <= 0) throw new ArgumentOutOfRangeException(nameof(options.MaximumPendingCommands));
        if (options.MaximumRunningCommands <= 0) throw new ArgumentOutOfRangeException(nameof(options.MaximumRunningCommands));
        if (options.PerUserPendingCapacity <= 0) throw new ArgumentOutOfRangeException(nameof(options.PerUserPendingCapacity));
        if (options.QueueTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(options.QueueTimeout));
    }

    internal sealed class UserCommandDispatcherOptions
    {
        /// <summary><c>PROGRESS_QUEUE_TIMEOUT_SECONDS</c>（1〜60、未設定で既定 3 秒）。</summary>
        internal const string QueueTimeoutEnvironmentVariable = "PROGRESS_QUEUE_TIMEOUT_SECONDS";

        internal int MaximumTrackedUsers { get; init; } = UserCommandDispatcher.MaximumTrackedUsers;
        internal int MaximumPendingCommands { get; init; } = UserCommandDispatcher.MaximumPendingCommands;
        internal int MaximumRunningCommands { get; init; } = UserCommandDispatcher.MaximumRunningCommands;
        internal int PerUserPendingCapacity { get; init; } = ProgressOptions.QueueCapacity;
        internal TimeSpan QueueTimeout { get; init; } = UserCommandDispatcher.QueueTimeout;

        /// <summary>
        /// 環境変数から既定値の上書きのみを解釈します。未設定・空は既定値のまま。
        /// 不正値は <see cref="ArgumentOutOfRangeException"/>（起動時に exit 78 へ歪む）。
        /// SD カード等の低速ストレージ配備ではキュー待ち上限を引き上げるために使う。
        /// </summary>
        internal static UserCommandDispatcherOptions FromEnvironment(Func<string, string?>? read = null)
        {
            read ??= Environment.GetEnvironmentVariable;
            int? queueTimeoutSeconds = ParseOptionalSeconds(read(QueueTimeoutEnvironmentVariable), QueueTimeoutEnvironmentVariable);
            return new UserCommandDispatcherOptions
            {
                QueueTimeout = queueTimeoutSeconds is int seconds ? TimeSpan.FromSeconds(seconds) : UserCommandDispatcher.QueueTimeout,
            };
        }

        private static int? ParseOptionalSeconds(string? value, string name)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            if (!int.TryParse(value.Trim(), out int parsed) || parsed is < 1 or > 60)
                throw new ArgumentOutOfRangeException(name, $"{name} must be an integer from 1 through 60.");
            return parsed;
        }
    }

    private sealed class Lease
    {
        private int _active = 1;

        internal Lease(string userId, Gate gate) => (UserId, Gate) = (userId, gate);
        internal string UserId { get; }
        internal Gate Gate { get; }
        internal bool IsActive => Volatile.Read(ref _active) != 0;
        internal void Deactivate() => Volatile.Write(ref _active, 0);
    }

    private sealed class Gate
    {
        private readonly object _mutationSync = new();
        private readonly SlidingLimiter _limiter = new();
        private long? _lastCreateTimestamp;

        internal Gate(string userId)
        {
            UserId = userId;
            Semaphore = new SemaphoreSlim(1, 1);
        }

        internal string UserId { get; }
        internal SemaphoreSlim Semaphore { get; }
        internal int LeaseCount;
        internal bool Retired;
        internal bool IdleCandidateQueued;
        internal long IdleSinceTimestamp;

        internal bool TryAcceptMutation(string operation, long nowTimestamp, TimeProvider timeProvider)
        {
            lock (_mutationSync)
            {
                if (!_limiter.TryAcquire(nowTimestamp, timeProvider)) return false;
                if (operation != "CreateTrade") return true;
                if (_lastCreateTimestamp is long lastCreateTimestamp && timeProvider.GetElapsedTime(lastCreateTimestamp, nowTimestamp) < IdleRetirement) return false;
                _lastCreateTimestamp = nowTimestamp;
                return true;
            }
        }
    }

    private sealed class SlidingLimiter
    {
        private double _tokens = ProgressOptions.MutationBurst;
        private long? _lastTimestamp;

        internal bool TryAcquire(long nowTimestamp, TimeProvider timeProvider)
        {
            if (_lastTimestamp is long lastTimestamp)
            {
                TimeSpan elapsed = timeProvider.GetElapsedTime(lastTimestamp, nowTimestamp);
                if (elapsed > TimeSpan.Zero)
                {
                    _tokens = Math.Min(ProgressOptions.MutationBurst,
                        _tokens + elapsed.TotalSeconds * ProgressOptions.MutationPerSecond);
                }
            }
            _lastTimestamp = nowTimestamp;
            if (_tokens < 1d) return false;
            _tokens -= 1d;
            return true;
        }
    }
}
