#nullable enable
using System.Numerics;

namespace Seamless.BotClient;
internal sealed class Entity
{
    public int Id;
    public string Type = "";
    public Vector2 Position;
    public int Hp = 1, MaxHp = 1;
    public bool Dead;
}

internal sealed class WorldView
{
    public int Zone, Owner;
    public Vector2 Position;
    public readonly Dictionary<int, Entity> Entities = [];
    public readonly HashSet<int> BotIds;
    public WorldView(HashSet<int> botIds) => BotIds = botIds;
    public Entity? Self => Entities.GetValueOrDefault(Owner);
    public Entity? Leader => Entities.Values.Where(e => e.Id != Owner && e.Type == "Entity/Player" && !BotIds.Contains(e.Id) && !e.Dead).MinBy(e => Vector2.DistanceSquared(Position, e.Position));

    public Entity? NearestEnemy(Vector2 around) => Entities.Values.Where(e => !e.Dead && IsEnemy(e.Type)).MinBy(e => Vector2.DistanceSquared(around, e.Position));
    public static bool IsEnemy(string type) => type.StartsWith("Entity/Enemy", StringComparison.OrdinalIgnoreCase) || type is "Entity/TrailGuardian" or "Entity/StarterTownHornRabbit" or "Entity/StarterTownSlime" or "Entity/StarterTownWildBoar";
}

internal readonly record struct BotIntent(Vector2 Movement, bool Sprint = false, Vector2 Attack = default, bool Dodge = false, bool Churn = false, int TargetZone = 0);
internal interface IBotBehavior
{
    BotIntent Tick(WorldView world, double elapsed);
}

internal static class Zones
{
    public static string Name(int id) => id switch
    {
        21 => "StarterTown",
        22 => "StarterTownWest",
        23 => "StarterTownEast",
        24 => "StarterTownSouth",
        _ => throw new ArgumentException("Invalid zone")};
    public static int At(Vector2 p) => p.X < -255 ? 22 : p.X >= -10 ? 23 : p.Y < -100 ? 24 : 21;
    public static Vector2 Clamp(int z, Vector2 p)
    {
        var b = z switch
        {
            21 => (-255f, -10f, -100f, 650f),
            22 => (-550f, -255f, -600f, 650f),
            23 => (-10f, 550f, -600f, 650f),
            24 => (-255f, -10f, -600f, -100f),
            _ => throw new ArgumentException("Invalid zone")};
        return new(Math.Clamp(p.X, b.Item1 + 3, b.Item2 - 3), Math.Clamp(p.Y, b.Item3 + 3, b.Item4 - 3));
    }
}