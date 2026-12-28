using GatewayServer;
using System.IO;

namespace GatewayServerTests;

/// <summary>
/// Gateway 側のスキルカタログと戦闘統合（攻撃力・10スキル定義・パラメータ検証）のテスト。
/// </summary>
public class SkillCombatIntegrationTests
{
    private static readonly string SkillsJsonPath = Path.Combine(
        AppDomain.CurrentDomain.BaseDirectory,
        "skills.json");

    [Fact]
    public void SkillsJson_ContainsAllTenSkills_WithValidCombatMetadata()
    {
        // GatewayServer プロジェクト内の本番 skills.json を検証
        // BaseDirectory または相対パスで探索
        string path = File.Exists(SkillsJsonPath)
            ? SkillsJsonPath
            : Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", "..", "GatewayServer", "skills.json"));

        Assert.True(File.Exists(path), $"skills.json not found at {path}");
        string json = File.ReadAllText(path);

        Assert.True(SkillCatalog.TryParse(json, out SkillCatalog catalog, out string error), error);
        Assert.Equal(10, catalog.Skills.Count);

        var expectedSkills = new Dictionary<string, (SkillEffectKind EffectKind, int RequiredLevel)>
        {
            ["skill_power_strike"] = (SkillEffectKind.PowerStrike, 1),
            ["skill_guard"] = (SkillEffectKind.Guard, 1),
            ["skill_heal"] = (SkillEffectKind.Heal, 1),
            ["skill_cleave"] = (SkillEffectKind.Cleave, 2),
            ["skill_berserk"] = (SkillEffectKind.Berserk, 4),
            ["skill_counter"] = (SkillEffectKind.Counter, 3),
            ["skill_barrier"] = (SkillEffectKind.Barrier, 5),
            ["skill_regeneration"] = (SkillEffectKind.Regeneration, 2),
            ["skill_purify"] = (SkillEffectKind.Purify, 4),
            ["skill_dash"] = (SkillEffectKind.Dash, 3),
        };

        foreach (var (id, expected) in expectedSkills)
        {
            Assert.True(catalog.TryGet(id, out SkillDefinition def), $"Skill '{id}' not found in catalog");
            Assert.Equal(expected.EffectKind, def.EffectKind);
            Assert.Equal(expected.RequiredLevel, def.RequiredLevel);
            Assert.True(def.CooldownSeconds > 0, $"Skill '{id}' cooldown must be positive");

            // 各スキル固有のパラメータが妥当か検証
            switch (def.EffectKind)
            {
                case SkillEffectKind.PowerStrike:
                    Assert.True(def.PowerMultiplier > 1.0f);
                    Assert.True(def.Range > 0f);
                    Assert.True(def.HalfAngleDeg > 0f);
                    break;
                case SkillEffectKind.Guard:
                    Assert.True(def.DurationSeconds > 0f);
                    Assert.True(def.ValuePercent > 0);
                    break;
                case SkillEffectKind.Heal:
                    Assert.True(def.ValuePercent > 0);
                    break;
                case SkillEffectKind.Cleave:
                    Assert.True(def.PowerMultiplier >= 1.0f);
                    Assert.True(def.Range > 0f);
                    Assert.True(def.HalfAngleDeg >= 45f);
                    break;
                case SkillEffectKind.Berserk:
                    Assert.True(def.DurationSeconds > 0f);
                    Assert.True(def.ValuePercent > 0);
                    break;
                case SkillEffectKind.Counter:
                    Assert.True(def.DurationSeconds > 0f);
                    break;
                case SkillEffectKind.Barrier:
                    Assert.True(def.DurationSeconds > 0f);
                    Assert.True(def.ValuePercent > 0);
                    break;
                case SkillEffectKind.Regeneration:
                    Assert.True(def.DurationSeconds > 0f);
                    Assert.True(def.ValuePercent > 0);
                    break;
                case SkillEffectKind.Purify:
                    Assert.True(def.ValuePercent >= 0);
                    break;
                case SkillEffectKind.Dash:
                    Assert.True(def.Distance > 0f);
                    break;
            }
        }
    }

    [Fact]
    public void StatusService_AttackGrowth_FollowsFormula()
    {
        var service = new StatusService();

        // Level 1: 10 + (1-1)*2 = 10, MaxHP = 100 + (1-1)*20 = 100
        StatusSnapshot s1 = service.GetSnapshot("user1");
        Assert.Equal(1, s1.Level);
        Assert.Equal(10, s1.Attack);
        Assert.Equal(100, s1.MaxHealth);

        // Level 5: 10 + (5-1)*2 = 18, MaxHP = 100 + (5-1)*20 = 180
        service.GrantExperience("user1", 100000);
        StatusSnapshot s5 = service.GetSnapshot("user1");
        Assert.True(s5.Level >= 5);
        Assert.Equal(10 + (s5.Level - 1) * 2, s5.Attack);
        Assert.Equal(100 + (s5.Level - 1) * 20, s5.MaxHealth);
    }

    [Fact]
    public void ClientJoinPacket_IncludesAttack()
    {
        var packet = new ClientJoinPacket
        {
            SessionId = "s1",
            UserId = "u1",
            CurrentHealth = 80,
            MaxHealth = 120,
            Attack = 14,
        };

        Assert.Equal(14, packet.Attack);
        Assert.Equal(120, packet.MaxHealth);
        Assert.Equal(80, packet.CurrentHealth);
    }

    [Fact]
    public void PlayerCombatStatsUpdatePacket_CarriesUpdatedStats()
    {
        var packet = new PlayerCombatStatsUpdatePacket
        {
            SessionId = "s1",
            MaxHealth = 160,
            Attack = 22,
        };

        Assert.Equal("s1", packet.SessionId);
        Assert.Equal(160, packet.MaxHealth);
        Assert.Equal(22, packet.Attack);
    }

    [Fact]
    public void ExecuteSkillPacket_CarriesAllCombatParameters()
    {
        var packet = new ExecuteSkillPacket
        {
            SessionId = "s1",
            SkillId = "strike",
            ExecutionId = 999,
            EffectKind = (int)SkillEffectKind.PowerStrike,
            Attack = 18,
            MaxHealth = 140,
            PowerMultiplier = 1.8f,
            DurationSec = 0f,
            Range = 3.0f,
            HalfAngleDeg = 35.0f,
            ValuePercent = 0,
            Distance = 0f,
        };

        Assert.Equal("s1", packet.SessionId);
        Assert.Equal("strike", packet.SkillId);
        Assert.Equal(999, packet.ExecutionId);
        Assert.Equal((int)SkillEffectKind.PowerStrike, packet.EffectKind);
        Assert.Equal(18, packet.Attack);
        Assert.Equal(140, packet.MaxHealth);
        Assert.Equal(1.8f, packet.PowerMultiplier);
        Assert.Equal(3.0f, packet.Range);
        Assert.Equal(35.0f, packet.HalfAngleDeg);
    }

    [Fact]
    public void SkillService_CanUse_DoesNotTriggerCooldown()
    {
        string path = File.Exists(SkillsJsonPath)
            ? SkillsJsonPath
            : Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", "..", "GatewayServer", "skills.json"));
        string json = File.ReadAllText(path);
        Assert.True(SkillCatalog.TryParse(json, out SkillCatalog catalog, out _));
        var service = new SkillService(catalog);
        DateTime now = DateTime.UtcNow;

        // CanUse は使用可能かをチェックするが、クールダウンは開始しない
        SkillCommandResult canUseResult = service.CanUse("u1", "skill_power_strike", level: 1, now);
        Assert.Equal(SkillCommandResult.Changed, canUseResult);

        // クールダウンが始まっていないため、直後にもう一度 CanUse を呼んでも Changed が返る
        SkillCommandResult canUseAgain = service.CanUse("u1", "skill_power_strike", level: 1, now);
        Assert.Equal(SkillCommandResult.Changed, canUseAgain);

        // 実際に Use を呼んで初めてクールダウンが始まる
        SkillCommandResult useResult = service.Use("u1", "skill_power_strike", level: 1, now);
        Assert.Equal(SkillCommandResult.Changed, useResult);

        // Use 後は CanUse も OnCooldown を返す
        SkillCommandResult canUseAfter = service.CanUse("u1", "skill_power_strike", level: 1, now.AddSeconds(1));
        Assert.Equal(SkillCommandResult.OnCooldown, canUseAfter);
    }

    [Fact]
    public void ExecuteSkillResultPacket_CarriesResultStatus()
    {
        var packet = new ExecuteSkillResultPacket
        {
            SessionId = "session-1",
            SkillId = "skill_guard",
            ExecutionId = 12345,
            Success = true,
            Reason = string.Empty,
        };

        Assert.Equal("session-1", packet.SessionId);
        Assert.Equal("skill_guard", packet.SkillId);
        Assert.Equal(12345, packet.ExecutionId);
        Assert.True(packet.Success);
        Assert.Empty(packet.Reason);
    }

    private static SkillService CreateTestSkillService()
    {
        string path = File.Exists(SkillsJsonPath)
            ? SkillsJsonPath
            : Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", "..", "GatewayServer", "skills.json"));
        string json = File.ReadAllText(path);
        Assert.True(SkillCatalog.TryParse(json, out SkillCatalog catalog, out _));
        return new SkillService(catalog);
    }

    [Fact]
    public void TryProcessResult_Success_StartsCooldownAndConsumesPending()
    {
        var skillService = CreateTestSkillService();
        var coordinator = new SkillExecutionCoordinator(skillService);

        string sessionId = "session_test_success";
        string userId = "user_test_success";
        string skillId = "skill_power_strike";
        long executionId = 1001;
        DateTime nowUtc = DateTime.UtcNow;

        // 保留中のスキル実行を登録
        coordinator.RegisterPendingForTest(sessionId, skillId, executionId, nowUtc);
        Assert.True(coordinator.HasPendingForTest(sessionId));

        // Zone から成功応答を受信
        var packet = new ExecuteSkillResultPacket
        {
            SessionId = sessionId,
            SkillId = skillId,
            ExecutionId = executionId,
            Success = true,
        };

        bool processed = coordinator.TryProcessResult(
            sessionId, userId, userLevel: 1, packet, nowUtc, out SkillCommandResult? useResult);

        Assert.True(processed);
        Assert.Equal(SkillCommandResult.Changed, useResult);
        // 保留要求は消費される
        Assert.False(coordinator.HasPendingForTest(sessionId));
        // スキルはクールダウンに入る
        Assert.Equal(SkillCommandResult.OnCooldown, skillService.CanUse(userId, skillId, level: 1, nowUtc.AddSeconds(0.5)));
    }

    [Fact]
    public void TryProcessResult_Rejection_DoesNotStartCooldownAndConsumesPending()
    {
        var skillService = CreateTestSkillService();
        var coordinator = new SkillExecutionCoordinator(skillService);

        string sessionId = "session_test_reject";
        string userId = "user_test_reject";
        string skillId = "skill_guard";
        long executionId = 1002;
        DateTime nowUtc = DateTime.UtcNow;

        coordinator.RegisterPendingForTest(sessionId, skillId, executionId, nowUtc);

        // Zone から拒否応答を受信（例: 死亡中、prewarmなど）
        var packet = new ExecuteSkillResultPacket
        {
            SessionId = sessionId,
            SkillId = skillId,
            ExecutionId = executionId,
            Success = false,
            Reason = "Dead",
        };

        bool processed = coordinator.TryProcessResult(
            sessionId, userId, userLevel: 1, packet, nowUtc, out SkillCommandResult? useResult);

        Assert.True(processed);
        Assert.Null(useResult);
        // 保留要求は消費される（解放される）
        Assert.False(coordinator.HasPendingForTest(sessionId));
        // クールダウンは開始せず、即座に再使用可能
        Assert.Equal(SkillCommandResult.Changed, skillService.CanUse(userId, skillId, level: 1, nowUtc));
    }

    [Fact]
    public void TryProcessResult_UnrequestedExecutionId_IsDropped()
    {
        var skillService = CreateTestSkillService();
        var coordinator = new SkillExecutionCoordinator(skillService);

        string sessionId = "session_test_unreq";
        string userId = "user_test_unreq";
        DateTime nowUtc = DateTime.UtcNow;

        // 保留が存在しないセッションからの応答は破棄
        var packet = new ExecuteSkillResultPacket
        {
            SessionId = sessionId,
            SkillId = "skill_power_strike",
            ExecutionId = 9999,
            Success = true,
        };

        bool processed = coordinator.TryProcessResult(
            sessionId, userId, userLevel: 1, packet, nowUtc, out SkillCommandResult? useResult);

        Assert.False(processed);
        Assert.Null(useResult);
    }

    [Fact]
    public void TryProcessResult_DuplicateResult_IsDropped()
    {
        var skillService = CreateTestSkillService();
        var coordinator = new SkillExecutionCoordinator(skillService);

        string sessionId = "session_test_dup";
        string userId = "user_test_dup";
        string skillId = "skill_power_strike";
        long executionId = 1003;
        DateTime nowUtc = DateTime.UtcNow;

        coordinator.RegisterPendingForTest(sessionId, skillId, executionId, nowUtc);

        var packet = new ExecuteSkillResultPacket
        {
            SessionId = sessionId,
            SkillId = skillId,
            ExecutionId = executionId,
            Success = true,
        };

        // 1回目: 正常に処理され保留が消費される
        bool first = coordinator.TryProcessResult(
            sessionId, userId, userLevel: 1, packet, nowUtc, out SkillCommandResult? firstResult);
        Assert.True(first);
        Assert.Equal(SkillCommandResult.Changed, firstResult);

        // 2回目（重複応答）: 保留が既に消費されているため破棄される
        bool second = coordinator.TryProcessResult(
            sessionId, userId, userLevel: 1, packet, nowUtc, out SkillCommandResult? secondResult);
        Assert.False(second);
        Assert.Null(secondResult);
    }

    [Fact]
    public void TryProcessResult_SkillIdMismatch_IsDropped()
    {
        var skillService = CreateTestSkillService();
        var coordinator = new SkillExecutionCoordinator(skillService);

        string sessionId = "session_test_mismatch";
        string userId = "user_test_mismatch";
        long executionId = 1004;
        DateTime nowUtc = DateTime.UtcNow;

        // "skill_power_strike" で要求した保留
        coordinator.RegisterPendingForTest(sessionId, "skill_power_strike", executionId, nowUtc);

        // 別スキル "skill_guard" の応答を装って受信
        var packet = new ExecuteSkillResultPacket
        {
            SessionId = sessionId,
            SkillId = "skill_guard",
            ExecutionId = executionId,
            Success = true,
        };

        bool processed = coordinator.TryProcessResult(
            sessionId, userId, userLevel: 1, packet, nowUtc, out SkillCommandResult? useResult);

        Assert.False(processed);
        Assert.Null(useResult);
        // 偽装応答では元の保留は破棄されない
        Assert.True(coordinator.HasPendingForTest(sessionId));
    }

    [Fact]
    public void TryProcessResult_TimedOut_IsDroppedAndCleanedUp()
    {
        var skillService = CreateTestSkillService();
        var coordinator = new SkillExecutionCoordinator(skillService);

        string sessionId = "session_test_timeout";
        string userId = "user_test_timeout";
        string skillId = "skill_power_strike";
        long executionId = 1005;
        DateTime requestedUtc = DateTime.UtcNow.AddSeconds(-4.0); // 4秒前（タイムアウト3秒超過）

        coordinator.RegisterPendingForTest(sessionId, skillId, executionId, requestedUtc);

        var packet = new ExecuteSkillResultPacket
        {
            SessionId = sessionId,
            SkillId = skillId,
            ExecutionId = executionId,
            Success = true,
        };

        bool processed = coordinator.TryProcessResult(
            sessionId, userId, userLevel: 1, packet, DateTime.UtcNow, out SkillCommandResult? useResult);

        Assert.False(processed);
        Assert.Null(useResult);
        // タイムアウトした保留はクリーンアップされる
        Assert.False(coordinator.HasPendingForTest(sessionId));
        // クールダウンは開始しない
        Assert.Equal(SkillCommandResult.Changed, skillService.CanUse(userId, skillId, level: 1, DateTime.UtcNow));
    }

    [Fact]
    public void TryStartExecution_RapidFire_RejectsSubsequentRequestsUntilZoneResponds()
    {
        var skillService = CreateTestSkillService();
        var coordinator = new SkillExecutionCoordinator(skillService);

        string sessionId = "session_rapid_fire";
        string userId = "user_rapid_fire";
        string skillId = "skill_power_strike";
        DateTime nowUtc = DateTime.UtcNow;

        // 1回目のリクエスト: 成功して pending に登録される
        bool firstAccepted = coordinator.TryStartExecution(
            sessionId, userId, skillId, userLevel: 1, nowUtc, out long executionId1, out SkillDefinition def1, out string rejectReason1);

        Assert.True(firstAccepted);
        Assert.Empty(rejectReason1);
        Assert.True(executionId1 > 0);
        Assert.True(coordinator.HasPendingForTest(sessionId));

        // Zone 応答前（連打）の2回目リクエスト: ExecutionInFlight で即座に拒否される
        bool secondAccepted = coordinator.TryStartExecution(
            sessionId, userId, skillId, userLevel: 1, nowUtc.AddMilliseconds(100), out long executionId2, out SkillDefinition def2, out string rejectReason2);

        Assert.False(secondAccepted);
        Assert.Equal("ExecutionInFlight", rejectReason2);
        Assert.Equal(0, executionId2);

        // Zone から応答が返る
        var resultPacket = new ExecuteSkillResultPacket
        {
            SessionId = sessionId,
            SkillId = skillId,
            ExecutionId = executionId1,
            Success = true,
        };
        coordinator.TryProcessResult(sessionId, userId, 1, resultPacket, nowUtc.AddMilliseconds(200), out _);

        // pending が解消された後は、クールダウン中判定で適切に拒否される（多重送信にはならず CanUse で弾かれる）
        bool thirdAccepted = coordinator.TryStartExecution(
            sessionId, userId, skillId, userLevel: 1, nowUtc.AddMilliseconds(300), out _, out _, out string rejectReason3);
        Assert.False(thirdAccepted);
        Assert.Equal(SkillCommandResult.OnCooldown.ToString(), rejectReason3);
    }

    [Fact]
    public void TryStartExecution_AfterTimeout_AllowsNewRequest()
    {
        var skillService = CreateTestSkillService();
        var coordinator = new SkillExecutionCoordinator(skillService);

        string sessionId = "session_timeout_retry";
        string userId = "user_timeout_retry";
        string skillId = "skill_power_strike";
        DateTime t0 = DateTime.UtcNow;

        // 1回目のリクエスト
        bool firstAccepted = coordinator.TryStartExecution(
            sessionId, userId, skillId, userLevel: 1, t0, out long exec1, out _, out _);
        Assert.True(firstAccepted);

        // 3.5秒後（タイムアウト後）、Zone応答がロストした場合でも新たなリクエストを受け付ける
        DateTime tLater = t0.AddSeconds(3.5);
        bool retryAccepted = coordinator.TryStartExecution(
            sessionId, userId, skillId, userLevel: 1, tLater, out long exec2, out _, out string retryReason);

        Assert.True(retryAccepted, $"Retry should be accepted after timeout but got {retryReason}");
        Assert.NotEqual(exec1, exec2);
    }
}
