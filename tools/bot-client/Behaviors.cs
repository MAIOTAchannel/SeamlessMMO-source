#nullable enable
using System.Globalization;
using System.Numerics;

namespace Seamless.BotClient;
internal static class BehaviorFactory
{
    public static IBotBehavior Create(string name, int seed, Dictionary<string, string> parameters) => name switch
    {
        "idle" => new IdleBehavior(),
        "wander" => new WanderBehavior(seed, parameters),
        "commute" => new CommuteBehavior(parameters),
        "follow" => new FollowBehavior(),
        "fight" => new FightBehavior(parameters),
        "hunt" => new HuntBehavior(),
        "churn" => new ChurnBehavior(seed, parameters),
        _ => throw new ArgumentException("Invalid behavior")};
    public static double Number(Dictionary<string, string> args, string key, double fallback) => args.TryGetValue(key, out string? text) && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) && double.IsFinite(value) ? value : fallback;
    public static Vector2 Direction(Vector2 value) => value.LengthSquared() > .0001f ? Vector2.Normalize(value) : Vector2.Zero;
}

internal sealed class IdleBehavior : IBotBehavior
{
    public BotIntent Tick(WorldView world, double elapsed) => default;
}

internal sealed class WanderBehavior(int seed, Dictionary<string, string> args) : IBotBehavior
{
    private readonly Random _random = new(seed);
    private Vector2? _home;
    private Vector2? _destination;
    private double _wait;
    private Vector2 _probePosition;
    private double _nextProbe;
    public BotIntent Tick(WorldView world, double elapsed)
    {
        _home ??= world.Position;
        if (_destination is null && elapsed >= _wait)
        {
            double angle = _random.NextDouble() * Math.PI * 2;
            double radius = Math.Sqrt(_random.NextDouble()) * Math.Clamp(BehaviorFactory.Number(args, "radius", 15), 1, 200);
            Vector2 point = _home.Value + new Vector2((float)(Math.Cos(angle) * radius), (float)(Math.Sin(angle) * radius));
            if (!args.TryGetValue("stayInZone", out string? stay) || !stay.Equals("false", StringComparison.OrdinalIgnoreCase))
                point = Zones.Clamp(world.Zone, point);
            _destination = point;
        }

        if (_destination is null)
            return default;
        if (elapsed >= _nextProbe)
        {
            if (_nextProbe > 0 && Vector2.Distance(world.Position, _probePosition) < 1)
            {
                _destination = null;
                _wait = elapsed + 1;
                _nextProbe = elapsed + 3;
                return default;
            }
            _probePosition = world.Position;
            _nextProbe = elapsed + 3;
        }
        Vector2 delta = _destination.Value - world.Position;
        if (delta.Length() < 1.5f)
        {
            _destination = null;
            _wait = elapsed + 1 + _random.NextDouble() * 2;
            return default;
        }

        return new BotIntent(BehaviorFactory.Direction(delta));
    }
}

internal sealed class CommuteBehavior(Dictionary<string, string> args) : IBotBehavior
{
    private int _leg;
    private Vector2 _probePosition;
    private double _nextProbe;
    private double _avoidUntil;
    private int _avoidSide = 1;
    public BotIntent Tick(WorldView world, double elapsed)
    {
        Vector2 a = new((float)BehaviorFactory.Number(args, "ax", -240), (float)BehaviorFactory.Number(args, "az", 0));
        Vector2 b = new((float)BehaviorFactory.Number(args, "bx", -270), (float)BehaviorFactory.Number(args, "bz", 0));
        Vector2 target = _leg == 0 ? a : b;
        Vector2 delta = target - world.Position;
        if (delta.Length() < 3)
        {
            _leg ^= 1;
            target = _leg == 0 ? a : b;
            delta = target - world.Position;
        }

        Vector2 direction = BehaviorFactory.Direction(delta);
        if (elapsed >= _nextProbe)
        {
            if (_nextProbe > 0 && Vector2.Distance(world.Position, _probePosition) < 1)
            {
                _avoidSide = -_avoidSide;
                _avoidUntil = elapsed + 3;
            }
            _probePosition = world.Position;
            _nextProbe = elapsed + 3;
        }
        if (elapsed < _avoidUntil)
            direction = new Vector2(-direction.Y * _avoidSide, direction.X * _avoidSide);
        return new BotIntent(direction, TargetZone: Zones.At(target));
    }
}

internal sealed class FollowBehavior : IBotBehavior
{
    public BotIntent Tick(WorldView world, double elapsed)
    {
        Entity? leader = world.Leader;
        return leader is null || Vector2.Distance(world.Position, leader.Position) < 4 ? default : new BotIntent(BehaviorFactory.Direction(leader.Position - world.Position));
    }
}

internal abstract class CombatBehavior : IBotBehavior
{
    private double _nextAttack;
    private double _nextDodge;
    protected virtual Entity? FindLeader(WorldView world) => null;
    protected virtual bool RequiresLeader => false;

    public BotIntent Tick(WorldView world, double elapsed)
    {
        Entity? leader = FindLeader(world);
        if (leader == null && RequiresLeader)
            return default;
        if (leader != null && Vector2.Distance(world.Position, leader.Position) > 15)
            return new BotIntent(BehaviorFactory.Direction(leader.Position - world.Position));
        Entity? enemy = world.NearestEnemy(world.Position);
        if (leader != null)
        {
            Entity? nearLeader = world.NearestEnemy(leader.Position);
            if (nearLeader != null && Vector2.Distance(nearLeader.Position, leader.Position) < 20)
                enemy = nearLeader;
        }

        if (enemy == null)
            return leader != null && Vector2.Distance(world.Position, leader.Position) > 4 ? new BotIntent(BehaviorFactory.Direction(leader.Position - world.Position)) : default;
        Vector2 delta = enemy.Position - world.Position;
        Vector2 direction = BehaviorFactory.Direction(delta);
        float distance = delta.Length();
        if (world.Self is { MaxHp: > 0 } self && self.Hp * 2 < self.MaxHp && distance < 6)
        {
            bool dodge = elapsed >= _nextDodge;
            if (dodge)
                _nextDodge = elapsed + 2;
            return new BotIntent(-direction, Dodge: dodge);
        }

        if (distance > 2.1f)
            return new BotIntent(direction);
        if (elapsed >= _nextAttack)
        {
            _nextAttack = elapsed + .7;
            return new BotIntent(default, Attack: direction);
        }

        return default;
    }
}

internal sealed class FightBehavior(Dictionary<string, string> parameters) : CombatBehavior
{
    private int _leaderId;
    public int LeaderId => _leaderId;
    protected override bool RequiresLeader => !parameters.TryGetValue("solo", out var value) || !bool.TryParse(value, out var solo) || !solo;

    protected override Entity? FindLeader(WorldView world)
    {
        if (world.Entities.TryGetValue(_leaderId, out var leader) && leader.Id != world.Owner && leader.Type == "Entity/Player" && !leader.Dead && !world.BotIds.Contains(leader.Id))
            return leader;
        leader = world.Leader;
        _leaderId = leader?.Id ?? 0;
        return leader;
    }
}

internal sealed class HuntBehavior : CombatBehavior
{
}

internal sealed class ChurnBehavior(int seed, Dictionary<string, string> args) : IBotBehavior
{
    private readonly WanderBehavior _wander = new(seed, args);
    public BotIntent Tick(WorldView world, double elapsed) => elapsed > BehaviorFactory.Number(args, "seconds", 15) ? new BotIntent(default, Churn: true) : _wander.Tick(world, elapsed);
}
