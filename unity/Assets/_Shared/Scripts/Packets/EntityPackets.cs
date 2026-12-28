using System;
using System.Collections.Generic;
using System.Text;

namespace NetworkPackets.Entity
{
    public class SpawnEntityPacket
    {
        public int EntityId { get; set; }
        public string EntityType { get; set; }
        public float X { get; set; }
        public float Y { get; set; }
        public float Z { get; set; }
        public bool IsOwner { get; set; } // 受信クライアント自身が操作するエンティティなら true
    }

    public class DespawnEntityPacket
    {
        public int EntityId { get; set; }
    }

    /// <summary>
    /// C to S: この Player が受信したい他 Player の範囲と最大人数。
    /// </summary>
    public class PlayerInterestSettingsPacket
    {
        public int EntityId { get; set; }
        public float VisibilityDistance { get; set; }
        public int MaxOtherPlayers { get; set; }
    }
}
