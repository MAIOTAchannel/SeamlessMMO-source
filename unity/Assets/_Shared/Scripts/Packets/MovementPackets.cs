using System;
using System.Collections.Generic;
using System.Text;

namespace NetworkPackets.Movement
{

    /// <summary>
    /// C to S: クライアントからサーバーへ送信される、エンティティの移動入力を表すパケットクラス。
    /// </summary>
    public class MoveInputPacket
    {
        public int EntityId { get; set; }
        public float InputX { get; set; }
        public float InputY { get; set; }
        public bool IsJumping { get; set; }
        public bool IsSprinting { get; set; }
    }


    /// <summary>
    /// S to C: サーバーからクライアントへ送信される、エンティティの移動更新情報を表すパケットクラス。
    /// </summary>
    public class MoveUpdatePacket
    {
        public int EntityId { get; set; }
        /// <summary>エンティティごとに採番される最新値判定用シーケンス。</summary>
        public uint SnapshotSequence { get; set; }
        public float PositionX { get; set; }
        public float PositionY { get; set; }
        public float PositionZ { get; set; }
        public float velocityX { get; set; }
        public float velocityY { get; set; }
        public float velocityZ { get; set; }
    }

}
