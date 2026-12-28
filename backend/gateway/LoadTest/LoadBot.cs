using System.Diagnostics;
using Auth.V1;
using LiteNetLib;
using LiteNetLib.Utils;

namespace Seamless.LoadTest;

/// <summary>
/// Bot 1 体分の共有カウンタ。全 Bot が同じインスタンスへ積む。
/// </summary>
internal sealed class LoadCounters
{
    /// <summary>
    /// Auth の Login RPC 単体の所要時間。§7 の「login E2E p95 1.5秒未満」はこの値で判定する。
    /// Register は初回登録の 1 回しか発生せず、通常運用の login とは性質が違うため
    /// <see cref="RegisterLatency"/> へ分けている（計測区間の混入を避ける）。
    /// </summary>
    public SampleSet LoginLatency { get; } = new();

    /// <summary>Auth の Register RPC 単体の所要時間。参考値。SLO 判定には使わない。</summary>
    public SampleSet RegisterLatency { get; } = new();

    /// <summary>
    /// SessionHello を送ってから受理されるまでの時間。login とは別の経路（Gateway 側の
    /// セッション確立）を測っているため、§7 の login SLO とは別のしきい値で参考値として扱う。
    /// </summary>
    public SampleSet SessionLatency { get; } = new();

    /// <summary>Client → Gateway → Zone → Gateway → Client の往復時間。</summary>
    public SampleSet RelayRtt { get; } = new();

    /// <summary>
    /// 切断してから再びセッションが受理されるまでの時間（Reconnect シナリオ）。
    /// 再接続前の待機 1 秒を含むので、下限は 1000ms 付近になる。
    /// </summary>
    public SampleSet RecoveryDuration { get; } = new();

    private long _probesSent;
    private long _probesReceived;
    private long _controlSent;
    private long _loginFailures;
    private long _sessionFailures;
    private long _disconnects;
    private long _reconnectAttempts;
    private long _reconnectFailures;

    /// <summary>送った計測パケット数。</summary>
    public long ProbesSent => Interlocked.Read(ref _probesSent);

    /// <summary>折り返しが戻ってきた計測パケット数。</summary>
    public long ProbesReceived => Interlocked.Read(ref _probesReceived);

    /// <summary>送った制御パケット数。</summary>
    public long ControlSent => Interlocked.Read(ref _controlSent);

    /// <summary>Auth のログインに失敗した回数。</summary>
    public long LoginFailures => Interlocked.Read(ref _loginFailures);

    /// <summary>セッション確立に失敗した回数。</summary>
    public long SessionFailures => Interlocked.Read(ref _sessionFailures);

    /// <summary>意図しない切断の回数。</summary>
    public long Disconnects => Interlocked.Read(ref _disconnects);

    /// <summary>意図的な再接続を試みた回数（Reconnect シナリオ）。</summary>
    public long ReconnectAttempts => Interlocked.Read(ref _reconnectAttempts);

    /// <summary>再接続に失敗した回数。</summary>
    public long ReconnectFailures => Interlocked.Read(ref _reconnectFailures);

    private readonly FirstErrorState _firstErrorState = new();

    /// <summary>
    /// この段で最初に観測した失敗理由。原因調査の起点にする。
    /// 段の区切りで <see cref="ResetFirstError"/> により捨てるため、
    /// 後の段のレコードに前の段のエラーが残らない。
    /// </summary>
    public string FirstError => _firstErrorState.FirstError;

    /// <summary>失敗理由を記録します。段ごとに最初の 1 件だけ残す。</summary>
    /// <param name="message">理由。</param>
    public void RecordError(string message)
    {
        _firstErrorState.TryRecordError(message);
    }

    /// <summary>段の区切りで、記録済みの失敗理由を捨てます。</summary>
    public void ResetFirstError() => _firstErrorState.ResetFirstError();

    // 旧 ApplicationProbeLossRatio（実行開始からの累計比率）は §F のレビュー指摘で削除した。
    // 呼び出し元が無い dead code だった上、段ごとの SLO 判定には累計ではなく窓単位の値
    // （LoadTestMeasurement.ComputeWindowedProbeLossRatio 経由の StepResult.ApplicationProbeLossRatio）
    // を使うべきで、累計比率を公開し続けると誤って使われる余地があった。

    /// <summary>再接続の試行を 1 件数えます。</summary>
    public void CountReconnectAttempt() => Interlocked.Increment(ref _reconnectAttempts);

    /// <summary>再接続の失敗を 1 件数えます。</summary>
    public void CountReconnectFailure() => Interlocked.Increment(ref _reconnectFailures);

    /// <summary>計測パケット送信を 1 件数えます。</summary>
    public void CountProbeSent() => Interlocked.Increment(ref _probesSent);

    /// <summary>計測パケット受信を 1 件数えます。</summary>
    public void CountProbeReceived() => Interlocked.Increment(ref _probesReceived);

    /// <summary>制御パケット送信を 1 件数えます。</summary>
    public void CountControlSent() => Interlocked.Increment(ref _controlSent);

    /// <summary>ログイン失敗を 1 件数えます。</summary>
    public void CountLoginFailure() => Interlocked.Increment(ref _loginFailures);

    /// <summary>セッション確立失敗を 1 件数えます。</summary>
    public void CountSessionFailure() => Interlocked.Increment(ref _sessionFailures);

    /// <summary>切断を 1 件数えます。</summary>
    public void CountDisconnect() => Interlocked.Increment(ref _disconnects);

    /// <summary>
    /// 段の区切りで login / session の遅延サンプルだけを捨てます。累計カウンタは残す。
    /// 増員（<c>AddBotsAsync</c>）の前に呼ぶ。増員中にしか発生しない login / session の
    /// サンプルを消してしまわないよう、relay RTT のリセットとは別のタイミングにしている。
    /// </summary>
    public void ResetLoginAndSessionLatencies()
    {
        LoginLatency.Reset();
        RegisterLatency.Reset();
        SessionLatency.Reset();
    }

    /// <summary>
    /// 段の区切りで relay RTT のサンプルだけを捨てます。増員（<c>AddBotsAsync</c>）の完了後、
    /// かつ観測開始前に呼ぶこと。増員の前に呼ぶと、増員処理中に旧 Bot が出したサンプルが
    /// 次の段の観測窓へ混入してしまう。
    /// </summary>
    public void ResetRelayRtt() => RelayRtt.Reset();

    /// <summary>計測パケットの送信を止めます。集計前の drain 中、in-flight を loss に数えないために使う。</summary>
    public void PauseProbeSending() => _probeSendingPaused = true;

    /// <summary>計測パケットの送信を再開します。</summary>
    public void ResumeProbeSending() => _probeSendingPaused = false;

    /// <summary>計測パケットの送信が止められているか。</summary>
    public bool IsProbeSendingPaused => _probeSendingPaused;

    private volatile bool _probeSendingPaused;
}

/// <summary>
/// Unity クライアントの代役 1 体。
///
/// 実際のクライアントと違い描画も補間もしないため、ここで測れるのはサーバー側の
/// 応答性能だけである。クライアント側のフレーム処理（3.5 の指摘）は対象外。
/// </summary>
internal sealed class LoadBot : IDisposable
{
    /// <summary>GatewayServer.NetChannels と同じ値。</summary>
    private const byte GameplayChannel = 0;
    private const byte ControlChannel = 1;
    private const byte MovementSnapshotChannel = 2;
    private const byte ChannelCount = 3;

    private static readonly string[] SkillIds = { "skill_slash", "skill_guard", "skill_dash" };

    /// <summary>全 Bot 共通のパスワード。Auth の最低文字数を満たす必要がある。</summary>
    private const string Password = "loadtest-password";

    private readonly LoadTestCluster _cluster;
    private readonly LoadCounters _counters;
    private readonly int _index;

    // 実 ZoneServer を相手にするとき、移動入力の宛先になる自分の EntityId。
    // ゾーンが Spawn 通知（IsOwner=true）で教えてくるまで分からない。
    private int _ownedEntityId;
    private readonly NetPacketProcessor _gameplayProcessor = new();
    private readonly NetworkPackets.Movement.MoveInputPacket _moveInput = new();
    private readonly string _username;
    private readonly NetManager _net;
    private readonly NetPacketProcessor _processor = new();
    private readonly NetDataWriter _writer = new();
    private readonly Random _random;
    // 受信ポンプは Bot ごとに持たない。600 体で 1,200 本の 1ms タイマーになり、
    // ハーネス自身が測定対象より重くなっていた。駆動は LoadBotTicker が 1 本で行う。
    private LoadScenario _scenario;
    private TimeSpan _sendInterval = Timeout.InfiniteTimeSpan;
    private bool _sendsRealMovement;
    private bool _recoverFromUnexpectedDisconnect;
    private LoadBotSchedule? _schedule;
    private DateTime _sendingStartsAt = DateTime.MaxValue;
    private CancellationToken _runCancellation;

    /// <summary>
    /// 再接続や復帰など、1 ティックで終わらない処理を走らせている間は 1。
    /// 共有ループの中で待つと、その間ほかの Bot の受信まで止まる。
    /// </summary>
    private int _asyncOperationInFlight;

    private volatile NetPeer? _gatewayPeer;
    private volatile string _sessionId = string.Empty;
    private volatile int _sessionRejected;
    private volatile bool _running;

    /// <summary>
    /// Bot を作ります。まだ接続はしません。
    /// </summary>
    /// <param name="cluster">接続先クラスタ。</param>
    /// <param name="counters">集計先。</param>
    /// <param name="index">Bot 番号。ユーザー名の一意性に使う。</param>
    /// <param name="runId">実行ごとの識別子。過去の実行と衝突させないため。</param>
    public LoadBot(LoadTestCluster cluster, LoadCounters counters, int index, string runId)
    {
        _cluster = cluster;
        _counters = counters;
        _index = index;
        _username = $"bot-{runId}-{index:D5}";
        _random = new Random(index * 7919);

        var listener = new EventBasedNetListener();
        _net = new NetManager(listener) { ChannelsCount = ChannelCount, UpdateTime = 1 };

        _processor.SubscribeReusable<SessionAcceptedPacket, NetPeer>((packet, _) => _sessionId = packet.SessionId);

        // 実ゾーンは参加したクライアントへ Spawn 通知を送る。自分のものだけ EntityId を控える。
        _gameplayProcessor.SubscribeReusable<NetworkPackets.Entity.SpawnEntityPacket>(packet =>
        {
            if (!packet.IsOwner)
                return;

            Volatile.Write(ref _ownedEntityId, packet.EntityId);

            // 興味管理はクライアントが希望を送って初めて動く。送らないと
            // RefreshInterestForSession が即 return し、他プレイヤーも NPC もゴーストも
            // 1 件も可視にならないまま人数だけ増える。値は Unity クライアントの既定に合わせる
            // （ゾーン側で 50m / 30 人へ丸められる）。
            SendInterestSettings(packet.EntityId);
        });
        _processor.SubscribeReusable<SessionRejectedPacket, NetPeer>((packet, _) =>
        {
            _counters.RecordError($"session rejected: {packet.Reason}");
            _sessionRejected = 1;
        });

        listener.PeerConnectedEvent += peer => _gatewayPeer = peer;
        listener.PeerDisconnectedEvent += (_, _) =>
        {
            _gatewayPeer = null;
            if (_running)
                _counters.CountDisconnect();
        };
        listener.NetworkReceiveEvent += (fromPeer, reader, channel, _) =>
        {
            try
            {
                if (channel == ControlChannel)
                {
                    _processor.ReadAllPackets(reader, fromPeer);
                }
                else if (channel == GameplayChannel)
                {
                    // 代役相手なら LoadProbe の折り返し、実ゾーン相手なら Unity のパケットが来る。
                    // 前者は marker で判別できるので、それ以外を Unity 側の形式として読む。
                    byte[] gameplay = reader.GetRemainingBytes();
                    if (gameplay.Length > 0 && gameplay[0] != LoadProbe.Marker)
                    {
                        try
                        {
                            _gameplayProcessor.ReadAllPackets(new NetDataReader(gameplay));
                        }
                        catch (Exception)
                        {
                            // 写しを持っていないパケット型は読めない。無視してよい。
                        }
                    }
                }
                else if (channel == MovementSnapshotChannel)
                {
                    byte[] payload = reader.GetRemainingBytes();
                    if (LoadProbe.TryReadTimestamp(payload, out long sentAt))
                    {
                        _counters.RelayRtt.Add(Stopwatch.GetElapsedTime(sentAt).TotalMilliseconds);
                        _counters.CountProbeReceived();
                    }
                }
            }
            catch (Exception)
            {
                // 解釈できないパケットは捨てる。
            }
            finally
            {
                reader.Recycle();
            }
        };

        _net.Start();
    }

    /// <summary>セッションが確立できているか。</summary>
    public bool IsConnected => _gatewayPeer != null && _sessionId.Length > 0;

    /// <summary>
    /// Auth へ登録・ログインし、Gateway とセッションを確立します。
    /// </summary>
    /// <param name="cancellation">中断トークン。</param>
    /// <param name="register">
    /// アカウントを登録してからログインする場合は <c>true</c>。再接続では <c>false</c> を渡すこと。
    /// 既に登録済みのユーザー名で Register を呼ぶと、Auth 側は重複を「失敗」として
    /// レート制限に数える。実測では Reconnect シナリオが 20 回ほどでレート制限に達し、
    /// 以降のログインが全滅した（それを「Gateway が捌けなくなった」と読み違える）。
    /// 加えて重複判定の前に PBKDF2 が走るため、login の所要時間そのものも歪む。
    /// </param>
    /// <returns>確立できたら <c>true</c>。</returns>
    public async Task<bool> ConnectAsync(CancellationToken cancellation, bool register = true)
    {
        string authToken;
        string userId;
        try
        {
            AuthService.AuthServiceClient auth = _cluster.AuthClient;

            // Register は Bot 1 体につき初回の 1 回だけ。login SLO の対象ではないため、
            // 計測区間を分けて login の測定に混ぜない。
            if (register)
            {
                long registerStart = Stopwatch.GetTimestamp();
                RegisterReply registerReply = await auth.RegisterAsync(
                    new RegisterRequest { Username = _username, Password = Password },
                    cancellationToken: cancellation);
                _counters.RegisterLatency.Add(Stopwatch.GetElapsedTime(registerStart).TotalMilliseconds);

                if (!registerReply.Success)
                    _counters.RecordError($"register: {registerReply.Error}");
            }

            // §7 の「login E2E p95 1.5秒未満」はこの区間（Login RPC のみ）で判定する。
            long loginStart = Stopwatch.GetTimestamp();
            LoginReply login = await auth.LoginAsync(
                new LoginRequest { Username = _username, Password = Password },
                cancellationToken: cancellation);

            if (!login.Success)
            {
                // §E のレビュー指摘: ここで LoginLatency へ記録せず return する意図を明記する。
                // 失敗の主因は Auth のレート制限で、正常系よりずっと速く（バリデーションだけで）
                // 返ってくることが多い。これを成功時の分布に混ぜると p95 が実態より良く見えてしまうため、
                // 意図的に「成功したログインの所要時間」だけを LoginLatency に残している。
                // 失敗の発生自体は LoginFailures（§B で段ごとの増分として SLO 判定に使う）で追える。
                _counters.RecordError($"login: {login.Error}");
                _counters.CountLoginFailure();
                return false;
            }

            _counters.LoginLatency.Add(Stopwatch.GetElapsedTime(loginStart).TotalMilliseconds);
            authToken = login.AuthToken;
            userId = login.UserId;
        }
        catch (Exception ex)
        {
            _counters.RecordError($"auth: {ex.GetType().Name}: {ex.Message}");
            _counters.CountLoginFailure();
            return false;
        }

        long sessionStart = Stopwatch.GetTimestamp();
        _net.Connect("127.0.0.1", _cluster.GatewayUdpPort, _cluster.ConnectionKey);

        if (!await WaitAsync(() => _gatewayPeer != null, TimeSpan.FromSeconds(10), cancellation))
        {
            _counters.CountSessionFailure();
            return false;
        }

        Send(new SessionHelloPacket
        {
            UserId = userId,
            AuthToken = authToken,
            InitialZoneId = 1,
            InitialZoneName = _cluster.ZoneNameForBot(_index),
        });

        if (!await WaitAsync(
                () => _sessionId.Length > 0 || _sessionRejected == 1,
                TimeSpan.FromSeconds(20),
                cancellation)
            || _sessionId.Length == 0)
        {
            _counters.CountSessionFailure();
            return false;
        }

        _counters.SessionLatency.Add(Stopwatch.GetElapsedTime(sessionStart).TotalMilliseconds);
        _running = true;
        return true;
    }

    /// <summary>
    /// シナリオに従って負荷をかけ続けます。
    /// </summary>
    /// <param name="scenario">シナリオ。</param>
    /// <param name="inputHz">
    /// ゲームプレイ送信 Hz。1 未満も指定でき（例: 0.2 なら 5 秒に 1 回）、0 なら送りません。
    /// </param>
    /// <param name="cancellation">中断トークン。</param>
    /// <returns>中断されるまで走る Task。</returns>
    /// <param name="sendsRealMovement">
    /// 実 ZoneServer 相手のとき <c>true</c>。折り返し用の LoadProbe ではなく、
    /// Unity のクライアントと同じ移動入力を送ります。
    /// </param>
    public void StartRun(
        LoadScenario scenario,
        double inputHz,
        CancellationToken cancellation,
        bool recoverFromUnexpectedDisconnect = false,
        bool sendsRealMovement = false)
    {
        // 送信間隔は共有 tick の刻み（1ms）とは別物。以前は 1 つにまとめていたため、
        // `Math.Max(1, inputHz)` で 1Hz 未満を握り潰していた（低レートの計測ができなかった）。
        _scenario = scenario;
        _sendsRealMovement = sendsRealMovement;
        _recoverFromUnexpectedDisconnect = recoverFromUnexpectedDisconnect;
        _runCancellation = cancellation;
        _sendInterval = inputHz > 0
            ? TimeSpan.FromSeconds(1.0 / inputHz)
            : Timeout.InfiniteTimeSpan;

        // セッション受理の直後は Gateway ⇄ Zone の経路がまだ張られておらず、
        // 送っても捨てられる（GatewayServer.cs の "No gameplay route"）。
        // これを loss に数えると測定値が実態より悪くなるため、少し待ってから送り始める。
        DateTime startsAt = DateTime.UtcNow + TimeSpan.FromSeconds(1);
        _sendingStartsAt = startsAt;

        // 再接続の時刻は Bot ごとにばらす。全 Bot が同じ間隔で始めると 30 秒ごとに
        // 全員が同時にログインし直すことになり、Reconnect シナリオが LoginBurst と
        // 同じ「同時ログインの山」を測ってしまう（実測で login p95 が 1.7 秒まで伸びた）。
        // 同時ログインの負荷は LoginBurst で測る。ここで見たいのは復旧の成否と所要時間。
        _schedule = new LoadBotSchedule(startsAt, _sendInterval, NextReconnectDelay());
    }

    /// <summary>再接続までの間隔を Bot ごとにばらして返します。</summary>
    /// <returns>15〜45 秒の間隔。</returns>
    private TimeSpan NextReconnectDelay()
        => TimeSpan.FromSeconds(15 + _random.NextDouble() * 30);

    /// <summary>
    /// 共有ループから 1 ティックぶん進めます。**ここで待たないこと。**
    /// 待つと、その間ほかの全 Bot の受信が止まります。
    /// </summary>
    /// <param name="now">このティックの時刻。全 Bot で同じ値を使います。</param>
    public void Tick(DateTime now)
    {
        // 受信は送信の期限と関係なく毎ティック回す。折り返しの検出が遅れると
        // RTT の測定値がそのぶん水増しされる。
        _net.PollEvents();

        LoadBotSchedule? schedule = _schedule;
        if (schedule == null || _runCancellation.IsCancellationRequested)
            return;

        // 走り出しの猶予中は受信だけ。
        if (now < _sendingStartsAt)
            return;

        // 長い処理の最中は期限を進めない。終わってから改めて判断する。
        if (Volatile.Read(ref _asyncOperationInFlight) != 0)
            return;

        // 観測窓の境界を静めている間（pause → settle → drain）に再接続すると、
        // その間の切断・再ログインが窓の loss と RTT へ混ざる。paused の間は先送りする。
        if (_scenario == LoadScenario.Reconnect
            && !_counters.IsProbeSendingPaused
            && schedule.TryTakeReconnect(now, NextReconnectDelay()))
        {
            StartBackground(ReconnectAsync);
            return;
        }

        // 障害注入つきの実行では、意図しない切断からの復帰そのものが測定対象になる。
        // 通常実行では復帰させない（切断は SLO 違反として残すべきで、
        // 自動で入り直すと「落ちたが戻った」が「何も起きなかった」に見えてしまう）。
        // 全 Bot が同時に落ちるので、Auth へ同時ログインが殺到しないよう待ち時間はばらす。
        if (_recoverFromUnexpectedDisconnect && !IsConnected && _running)
        {
            _running = false;
            StartBackground(async cancellation =>
            {
                await Task.Delay(
                    TimeSpan.FromSeconds(0.5 + _random.NextDouble() * 2.0),
                    cancellation);
                await RecoverAsync(cancellation);
            });
            return;
        }

        if (_counters.IsProbeSendingPaused)
        {
            // 止めている間に溜まった期限をそのまま再開すると、窓の頭に山が出る。
            schedule.SkipMissedSends(now);
            return;
        }

        if (!IsConnected || _scenario == LoadScenario.Idle || _scenario == LoadScenario.LoginBurst)
            return;

        if (schedule.TryTakeSend(now))
        {
            if (_sendsRealMovement)
                SendMoveInput();
            else
                SendProbe();
        }

        if (_scenario == LoadScenario.Combat && schedule.TryTakeControl(now, TimeSpan.FromSeconds(5)))
            SendCombatControl();
        else if (_scenario == LoadScenario.HeavyState && schedule.TryTakeControl(now, TimeSpan.FromSeconds(3)))
            SendHeavyStateControl();
    }

    /// <summary>1 ティックで終わらない処理を、共有ループを止めずに走らせます。</summary>
    /// <param name="operation">走らせる処理。</param>
    private void StartBackground(Func<CancellationToken, Task> operation)
    {
        if (Interlocked.CompareExchange(ref _asyncOperationInFlight, 1, 0) != 0)
            return;

        CancellationToken cancellation = _runCancellation;
        _ = Task.Run(async () =>
        {
            try
            {
                await operation(cancellation);
            }
            catch (OperationCanceledException)
            {
                // 停止時の中断。測定結果に影響しない。
            }
            catch (Exception ex)
            {
                _counters.RecordError($"background operation failed: {ex.GetType().Name}");
            }
            finally
            {
                Volatile.Write(ref _asyncOperationInFlight, 0);
            }
        }, CancellationToken.None);
    }

    /// <summary>共有ループが握り潰した例外を、この Bot の失敗として記録します。</summary>
    /// <param name="exception">発生した例外。</param>
    public void RecordTickFailure(Exception exception)
        => _counters.RecordError($"tick failed: {exception.GetType().Name}: {exception.Message}");

    public void Dispose()
    {
        _running = false;
        _schedule = null;
        _net.Stop();
    }

    /// <summary>
    /// 実 ZoneServer へ本物の移動入力を送ります。代役は LoadProbe を折り返しますが、
    /// 実ゾーンはそれを知らないので、Unity のクライアントと同じ
    /// <c>MoveInputPacket</c> を同じチャンネル・同じ配送方法で送る必要があります。
    ///
    /// EntityId はゾーンが Spawn 通知で教えてくるまで 0 のままで、その間は送りません
    /// （ServerMovementSystem は EntityId で対象を引くため、0 では捨てられる）。
    /// </summary>
    private void SendMoveInput()
    {
        NetPeer? peer = _gatewayPeer;
        int entityId = Volatile.Read(ref _ownedEntityId);
        if (peer == null || entityId == 0)
            return;

        // 円を描くように動かす。同じ方向へ進み続けると全 Bot が壁際に張り付いて
        // 衝突判定が現実の分布から外れる。
        double angle = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency + _index;
        _moveInput.EntityId = entityId;
        _moveInput.InputX = (float)Math.Cos(angle);
        _moveInput.InputY = (float)Math.Sin(angle);
        _moveInput.IsJumping = false;
        _moveInput.IsSprinting = false;

        _writer.Reset();
        _gameplayProcessor.Write(_writer, _moveInput);
        peer.Send(_writer, GameplayChannel, DeliveryMethod.Unreliable);
        _counters.CountProbeSent();
    }

    /// <summary>
    /// 可視範囲の希望をゾーンへ伝えます。参加直後に 1 度だけ送ればよく、以後はゾーンが
    /// この設定で毎フレーム興味集合を計算します。
    /// </summary>
    /// <param name="entityId">自分の EntityId。</param>
    private void SendInterestSettings(int entityId)
    {
        NetPeer? peer = _gatewayPeer;
        if (peer == null)
            return;

        _writer.Reset();
        _gameplayProcessor.Write(_writer, new NetworkPackets.Entity.PlayerInterestSettingsPacket
        {
            EntityId = entityId,
            VisibilityDistance = 100f,
            MaxOtherPlayers = 32,
        });

        // ゾーン側は制御系と同じく信頼配送で受ける想定。落とすと以後ずっと興味が働かない。
        peer.Send(_writer, GameplayChannel, DeliveryMethod.ReliableOrdered);
    }

    /// <summary>計測用パケットを 1 件送ります。</summary>
    private void SendProbe()
    {
        NetPeer? peer = _gatewayPeer;
        if (peer == null)
            return;

        _writer.Reset();
        LoadProbe.Write(_writer, _sessionId, Stopwatch.GetTimestamp());
        peer.Send(_writer, MovementSnapshotChannel, DeliveryMethod.Sequenced);
        _counters.CountProbeSent();
    }

    /// <summary>
    /// 戦闘シナリオで制御チャンネルへ負荷をかけます。
    /// スキル使用は進行データの保存経路（3.1 の同期 SQLite 保存）を通る可能性が高い。
    /// </summary>
    private void SendCombatControl()
    {
        if (_gatewayPeer == null)
            return;

        Send(new SkillUseRequestPacket { SkillId = SkillIds[_random.Next(SkillIds.Length)] });
        Send(new ChatSendRequestPacket { Channel = 0, Text = "load-test" });
        _counters.CountControlSent();
        _counters.CountControlSent();
    }

    /// <summary>
    /// 大インベントリおよびギルド操作を含む高負荷ステート変更パケットを送信します（#21 対応）。
    /// </summary>
    private void SendHeavyStateControl()
    {
        if (_gatewayPeer == null)
            return;

        Send(new InventoryUseRequestPacket { SlotIndex = (short)_random.Next(0, 50) });
        _counters.CountControlSent();

        Send(new GuildCandidateRequestPacket());
        _counters.CountControlSent();

        Send(new ChatSendRequestPacket { Channel = 0, Text = $"heavy-state-{_sessionId}" });
        _counters.CountControlSent();

        Send(new SkillUseRequestPacket { SkillId = SkillIds[_random.Next(SkillIds.Length)] });
        _counters.CountControlSent();
    }

    /// <summary>
    /// いったん切断してから同じ資格情報で入り直します。
    /// 切断から再受理までを計測し、成否を数えます（§7 の disconnect / recovery 成功率）。
    /// </summary>
    /// <param name="cancellation">中断トークン。</param>
    /// <returns>完了を表す Task。</returns>
    private async Task ReconnectAsync(CancellationToken cancellation)
    {
        // 意図した切断なので _running を先に落とす。落とさないと切断ハンドラが
        // 「意図しない切断」として数えてしまう。
        _counters.CountReconnectAttempt();

        Disconnect();

        try
        {
            await Task.Delay(TimeSpan.FromSeconds(1), cancellation);
        }
        catch (TaskCanceledException)
        {
            return;
        }

        // 計測はここから。ハーネスが意図的に置いている 1 秒の待ちは系の性能ではないので含めない。
        // 障害復帰（RecoverAsync）側も待ちを計測外にしてあり、両方が同じ意味の数になる。
        // 以前はこちらだけ待ちを含んでいて、同じ RecoveryDuration に 1 秒ずれた 2 種類の値が
        // 混ざっていた（シナリオによってどちらが入るかが変わる）。
        long startTimestamp = Stopwatch.GetTimestamp();

        // 再接続では登録し直さない（上の register パラメータの説明を参照）。
        if (await ConnectAsync(cancellation, register: false))
        {
            _counters.RecoveryDuration.Add(Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds);
        }
        else
        {
            _counters.CountReconnectFailure();
        }
    }

    /// <summary>
    /// 予期しない切断のあと、同じ資格情報で入り直します。
    /// 切断そのものは既に <see cref="LoadCounters.Disconnects"/> に数えられているため、
    /// ここでは復帰の成否と所要時間だけを記録します。
    /// </summary>
    /// <param name="cancellation">中断トークン。</param>
    /// <returns>完了を表す Task。</returns>
    private async Task RecoverAsync(CancellationToken cancellation)
    {
        long startTimestamp = Stopwatch.GetTimestamp();
        _counters.CountReconnectAttempt();

        _net.DisconnectAll();
        _gatewayPeer = null;
        _sessionId = string.Empty;
        _sessionRejected = 0;

        // 復帰でも Register は打たない。登録済みユーザー名の重複は Auth のレート制限に積まれ、
        // 全 Bot が一斉に復帰する障害試験では即座に上限へ達する。
        if (await ConnectAsync(cancellation, register: false))
            _counters.RecoveryDuration.Add(Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds);
        else
            _counters.CountReconnectFailure();
    }

    /// <summary>
    /// 意図的に切断します。切断カウンタは増やしません（意図しない切断と区別するため）。
    /// </summary>
    public void Disconnect()
    {
        _running = false;
        _net.DisconnectAll();
        _gatewayPeer = null;
        _sessionId = string.Empty;
        _sessionRejected = 0;
    }

    /// <summary>制御チャンネルへパケットを送ります。</summary>
    /// <typeparam name="T">パケット型。</typeparam>
    /// <param name="packet">送るパケット。</param>
    private void Send<T>(T packet) where T : class, new()
    {
        NetPeer? peer = _gatewayPeer;
        if (peer == null)
            return;

        _writer.Reset();
        _processor.Write(_writer, packet);
        peer.Send(_writer, ControlChannel, DeliveryMethod.ReliableOrdered);
    }

    /// <summary>
    /// 条件が満たされるまで待ちます。待っている間も受信を回す。
    /// </summary>
    /// <param name="condition">判定式。</param>
    /// <param name="timeout">上限時間。</param>
    /// <param name="cancellation">中断トークン。</param>
    /// <returns>満たされたら <c>true</c>。</returns>
    private async Task<bool> WaitAsync(Func<bool> condition, TimeSpan timeout, CancellationToken cancellation)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline && !cancellation.IsCancellationRequested)
        {
            if (condition())
                return true;

            try
            {
                await Task.Delay(10, cancellation);
            }
            catch (TaskCanceledException)
            {
                return false;
            }
        }

        return condition();
    }
}
