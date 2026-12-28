using System;
using UnityEngine;

/// <summary>Build-time copy of authored server trigger geometry, never a live routing authority.</summary>
public sealed class ClientDebugBoundaryCatalog : ScriptableObject
{
    public const string AssetPath = "Assets/_Client/DebugData/ClientDebugBoundaries.asset";
    [Serializable]
    public sealed class Boundary
    {
        public string ClientScene;
        public string ServerScene;
        public string TargetZone;
        public Vector3[] Corners;
        public Vector3 Center;
        public Vector3 ExitDirection;
        public bool InfiniteHeight;
    }
    public Boundary[] Boundaries = Array.Empty<Boundary>();
}
