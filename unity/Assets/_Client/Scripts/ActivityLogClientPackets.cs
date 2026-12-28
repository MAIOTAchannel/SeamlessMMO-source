// Gateway の ActivityLogPacket と同じグローバル名前空間・フィールド順を維持すること。

/// <summary>本人へだけ配信する、保存確定済みの獲得ログの種類です。</summary>
public enum ActivityLogKind { Item = 0, Experience = 1 }

/// <summary>アイテムまたは経験値の取得を 1 回だけ通知します。</summary>
public sealed class ActivityLogPacket
{
    public int Kind { get; set; }
    public string Label { get; set; } = string.Empty;
    public string ItemName { get; set; } = string.Empty;
    public long Amount { get; set; }
}
