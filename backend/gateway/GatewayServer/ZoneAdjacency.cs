using System;
using System.Collections.Generic;

namespace GatewayServer;

/// <summary>
/// ゾーン間の隣接関係およびゴースト購読（Subscription）を管理します（#28 対応）。
/// 境界を接していない遠隔ゾーンへの無駄なブロードキャスト（O(N^2)）を排除します。
/// </summary>
public static class ZoneAdjacency
{
    private static readonly Dictionary<string, HashSet<string>> Adjacencies = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> IsolatedZones = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> StarterTownZones = new(StringComparer.OrdinalIgnoreCase)
    {
        "StarterTown", "StarterTownWest", "StarterTownEast", "StarterTownSouth",
    };

    static ZoneAdjacency()
    {
        // 既定のワールドマップ隣接トポロジー
        RegisterPair("Zone_Default", "Zone_HauntedVillage");
        RegisterPair("Zone_Default", "Zone_Load2");
        RegisterPair("Zone_Load2", "Zone_Load3");
        RegisterPair("Zone_Load3", "Zone_Load4");
        RegisterPair("StarterTown", "StarterTownWest");
        RegisterPair("StarterTown", "StarterTownEast");
        RegisterPair("StarterTown", "StarterTownSouth");
        RegisterPair("StarterTownSouth", "StarterTownWest");
        RegisterPair("StarterTownSouth", "StarterTownEast");
    }

    public static void RegisterPair(string zoneA, string zoneB)
    {
        GetOrCreate(zoneA).Add(zoneB);
        GetOrCreate(zoneB).Add(zoneA);
    }

    /// <summary>
    /// ゴースト中継先を持たないゾーンを明示登録します。
    /// 未登録ゾーンの互換フォールバックを維持しながら、ダンジョンを双方向に隔離します。
    /// </summary>
    public static void RegisterIsolatedZone(string zone)
    {
        if (string.IsNullOrWhiteSpace(zone))
            throw new ArgumentException("Zone name is required.", nameof(zone));

        GetOrCreate(zone);
        IsolatedZones.Add(zone);
    }

    private static HashSet<string> GetOrCreate(string zone)
    {
        if (!Adjacencies.TryGetValue(zone, out var set))
        {
            set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Adjacencies[zone] = set;
        }
        return set;
    }

    /// <summary>
    /// sourceZone のゴーストを targetZone へ中継すべきかどうかを判定します。
    /// 隣接関係が明示登録されている場合はその隣接ゾーンのみ、登録がないゾーンは全ゾーンへフォールバックします。
    /// </summary>
    public static bool IsAdjacentOrUnspecified(string sourceZone, string targetZone)
    {
        if (string.Equals(sourceZone, targetZone, StringComparison.OrdinalIgnoreCase))
            return false;

        if (IsolatedZones.Contains(sourceZone) || IsolatedZones.Contains(targetZone))
            return false;

        if (Adjacencies.TryGetValue(sourceZone, out var adjacent))
        {
            return adjacent.Contains(targetZone);
        }

        // 未登録ゾーンは互換性のため許可
        return true;
    }

    /// <summary>
    /// StarterTown Stage 3 の明示名プレイヤー転送は、同じ4区画内で登録済みの隣接辺だけを許可します。
    /// 既存ワールドなど family 外の経路はこの制限の対象にしません。
    /// </summary>
    public static bool IsNamedStarterTownTransferAllowed(string sourceZone, string targetZone)
    {
        if (!StarterTownZones.Contains(sourceZone) || !StarterTownZones.Contains(targetZone))
            return true;
        return IsAdjacentOrUnspecified(sourceZone, targetZone);
    }
}
