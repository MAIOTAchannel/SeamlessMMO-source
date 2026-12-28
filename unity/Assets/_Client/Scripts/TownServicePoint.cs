using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>町の既存オブジェクトを、クライアント側のサービス窓口として登録する種別。</summary>
public enum TownServiceKind
{
    Quest = 0,
    Guild = 1,
    Shop = 2,
    Crafting = 3,
}

/// <summary>
/// 既存の NPC・看板・作業台に付与する町サービスの登録点。
/// 操作結果は既存の UI と Gateway の経路に委ね、この component 自身は要求を送信しない。
/// </summary>
[DisallowMultipleComponent]
public sealed class TownServicePoint : MonoBehaviour
{
    private static readonly HashSet<TownServicePoint> ActivePoints = new();
    private static readonly List<TownServicePoint> StalePoints = new();

    [SerializeField] private TownServiceKind serviceKind = TownServiceKind.Quest;
    [SerializeField] private string japaneseLabel = "クエスト";

    /// <summary>サービス種別。</summary>
    public TownServiceKind ServiceKind => serviceKind;

    /// <summary>近接操作に表示する日本語ラベル。空欄の場合は種別の既定名を使う。</summary>
    public string JapaneseLabel => string.IsNullOrWhiteSpace(japaneseLabel) ? DefaultJapaneseLabel(serviceKind) : japaneseLabel;

    /// <summary>有効な登録集合が変わるたびに増える revision。</summary>
    public static int RegistryRevision { get; private set; }

    /// <summary>有効な登録集合が変わったことを通知する。</summary>
    public static event Action RegistryChanged;

    private void OnEnable()
    {
        if (ActivePoints.Add(this))
            NotifyRegistryChanged();
    }

    private void OnDisable()
    {
        if (ActivePoints.Remove(this))
            NotifyRegistryChanged();
    }

    private void OnDestroy()
    {
        if (ActivePoints.Remove(this))
            NotifyRegistryChanged();
    }

    /// <summary>現在有効な登録点だけを、呼び出し側のリストへコピーする。</summary>
    public static void GetActivePoints(List<TownServicePoint> destination)
    {
        if (destination == null)
            throw new ArgumentNullException(nameof(destination));

        destination.Clear();
        StalePoints.Clear();
        foreach (TownServicePoint point in ActivePoints)
        {
            if (point == null)
            {
                StalePoints.Add(point);
                continue;
            }

            if (point.isActiveAndEnabled && point.gameObject.activeInHierarchy)
                destination.Add(point);
        }

        foreach (TownServicePoint point in StalePoints)
            ActivePoints.Remove(point);

        destination.Sort((left, right) => string.CompareOrdinal(left.name, right.name));
    }

    /// <summary>Inspector の未設定時に使う表示名。</summary>
    public static string DefaultJapaneseLabel(TownServiceKind kind) => kind switch
    {
        TownServiceKind.Quest => "クエスト",
        TownServiceKind.Guild => "ギルド",
        TownServiceKind.Shop => "ショップ",
        TownServiceKind.Crafting => "合成",
        _ => "サービス",
    };

    private static void NotifyRegistryChanged()
    {
        RegistryRevision++;
        RegistryChanged?.Invoke();
    }
}
