using System;

namespace Seamless.Networking
{
    /// <summary>
    /// Zone 固有の double 原点と、wire に載せる float ローカル座標を変換します。
    /// </summary>
    public readonly struct ZoneCoordinateFrame : IEquatable<ZoneCoordinateFrame>
    {
        public const int CurrentProtocolVersion = 1;

        public ZoneCoordinateFrame(double originX, double originY, double originZ)
        {
            OriginX = originX;
            OriginY = originY;
            OriginZ = originZ;
        }

        public double OriginX { get; }
        public double OriginY { get; }
        public double OriginZ { get; }

        public static bool TryCreate(int protocolVersion, double originX, double originY, double originZ,
            out ZoneCoordinateFrame frame)
        {
            frame = default;
            if (protocolVersion != CurrentProtocolVersion || !IsFinite(originX) || !IsFinite(originY) || !IsFinite(originZ))
                return false;

            frame = new ZoneCoordinateFrame(originX, originY, originZ);
            return true;
        }

        /// <summary>source local + (source origin - target origin) を float local へ一度だけ射影します。</summary>
        public bool TryTranslateTo(ZoneCoordinateFrame target, float sourceX, float sourceY, float sourceZ,
            out float targetX, out float targetY, out float targetZ)
        {
            targetX = targetY = targetZ = 0f;
            if (!IsFinite(sourceX) || !IsFinite(sourceY) || !IsFinite(sourceZ))
                return false;

            // 原点差を先に確定し、巨大な world 原点へ local 値を足して丸め落とさない。
            double x = (OriginX - target.OriginX) + (double)sourceX;
            double y = (OriginY - target.OriginY) + (double)sourceY;
            double z = (OriginZ - target.OriginZ) + (double)sourceZ;
            if (!IsFinite(x) || !IsFinite(y) || !IsFinite(z) ||
                x > float.MaxValue || x < -float.MaxValue ||
                y > float.MaxValue || y < -float.MaxValue ||
                z > float.MaxValue || z < -float.MaxValue)
                return false;

            targetX = (float)x;
            targetY = (float)y;
            targetZ = (float)z;
            return IsFinite(targetX) && IsFinite(targetY) && IsFinite(targetZ);
        }

        public bool Equals(ZoneCoordinateFrame other) =>
            OriginX.Equals(other.OriginX) && OriginY.Equals(other.OriginY) && OriginZ.Equals(other.OriginZ);

        public override bool Equals(object? obj) => obj is ZoneCoordinateFrame other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(OriginX, OriginY, OriginZ);
        public static bool operator ==(ZoneCoordinateFrame left, ZoneCoordinateFrame right) => left.Equals(right);
        public static bool operator !=(ZoneCoordinateFrame left, ZoneCoordinateFrame right) => !left.Equals(right);

        private static bool IsFinite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);
        private static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
    }
}
