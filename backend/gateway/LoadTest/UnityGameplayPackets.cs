// Unity 側（unity/Assets/_Shared/Scripts/Packets/）と**同じ名前空間・同じ型名・同じフィールド順**で
// 定義した写し。実 ZoneServer（--external-zones）へ本物の移動入力を送るために使う。
//
// なぜ写すのか:
//   ゲームプレイチャンネルは Gateway が中身を見ずにそのまま中継するため、Bot が組み立てた
//   バイト列をそのまま Unity 側の NetPacketProcessor が解釈する。NetPacketProcessor は型から
//   計算したハッシュでパケットを見分けるので、**名前空間と型名が一致していないと届いても捨てられる**。
//   フィールドの並びもシリアライズ順そのものなので変えられない。
//
// したがって Unity 側の定義を変更したら、こちらも同時に直すこと。片方だけ変えると、
// ビルドもテストも通るのに実ゾーン相手の負荷試験だけが静かに無反応になる。
//
// 代役（LoadZoneServer）相手のときは LoadProbe を使うため、この写しは使わない。
namespace NetworkPackets.Movement
{
    /// <summary>
    /// C to S: クライアントからサーバーへ送る移動入力。
    /// 写し元: unity/Assets/_Shared/Scripts/Packets/MovementPackets.cs
    /// </summary>
    public class MoveInputPacket
    {
        public int EntityId { get; set; }
        public float InputX { get; set; }
        public float InputY { get; set; }
        public bool IsJumping { get; set; }
        public bool IsSprinting { get; set; }
    }
}

namespace NetworkPackets.Entity
{
    /// <summary>
    /// C to S: 自分がどれだけ周りを見たいかをサーバーへ伝える。
    ///
    /// **これを送らないと興味管理が一切動かない。** ゾーン側は
    /// <c>_interestSettingsBySession</c> に登録が無いセッションを
    /// <c>RefreshInterestForSession</c> の冒頭で弾くため、他プレイヤーも NPC も
    /// ゴーストも 1 件も可視にならず、ghost 配信も走らない。
    /// 送らないまま人数を増やしても、測っているのは「何も見ていないセッションを N 本抱えた
    /// ゾーン」であって、負荷試験にならない（2026-09-06 に実測して判明）。
    /// 写し元: unity/Assets/_Shared/Scripts/Packets/EntityPackets.cs
    /// </summary>
    public class PlayerInterestSettingsPacket
    {
        public int EntityId { get; set; }
        public float VisibilityDistance { get; set; }
        public int MaxOtherPlayers { get; set; }
    }

    /// <summary>
    /// S to C: エンティティの生成通知。Bot は <c>IsOwner</c> が立っているものから
    /// 自分の EntityId を知る。これが無いと移動入力の宛先が決まらない
    /// （ServerMovementSystem は packet.EntityId で対象を引く）。
    /// 写し元: unity/Assets/_Shared/Scripts/Packets/EntityPackets.cs
    /// </summary>
    public class SpawnEntityPacket
    {
        public int EntityId { get; set; }
        public string EntityType { get; set; } = string.Empty;
        public float X { get; set; }
        public float Y { get; set; }
        public float Z { get; set; }
        public bool IsOwner { get; set; }
    }
}
