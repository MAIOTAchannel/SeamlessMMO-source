using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using UnityEngine;

internal sealed class MovementQueryLog
{
    internal readonly JArray Queries = new JArray();
    internal readonly Dictionary<Collider, ulong> Ids = new Dictionary<Collider, ulong>();
    internal int Frame, Tick;
    internal ulong Self;
    internal static JArray V(Vector3 v) => new JArray(v.x, v.y, v.z);
    internal static JArray Q(Quaternion q) => new JArray(q.x, q.y, q.z, q.w);
    private JObject Begin(string kind, int mask)
    {
        var entry =
            new JObject { ["frame"] = Frame, ["tick"] = Tick,        ["kind"] = kind, ["mask"] = unchecked((uint)mask),
                          ["ignore"] = Self, ["tolerance"] = 0.0001f };
        Queries.Add(entry);
        return entry;
    }
    private JToken Hit(bool found, RaycastHit h)
    {
        if (!found)
            return JValue.CreateNull();
        if (!Ids.TryGetValue(h.collider, out ulong id))
            throw new InvalidOperationException("Unmapped hit collider " + h.collider.name);
        return new JObject { ["shape"] = id, ["face"] = unchecked((uint)h.triangleIndex), ["point"] = V(h.point),
                             ["normal"] = V(h.normal), ["distance"] = h.distance,
                             ["colliderType"] = h.collider.GetType().Name, ["contactOffset"] = h.collider.contactOffset };
    }
    internal bool Raycast(Vector3 origin, Vector3 dir, out RaycastHit h, float distance, int mask,
                          QueryTriggerInteraction interaction)
    {
        var q = Begin("ray", mask);
        q["origin"] = V(origin);
        q["dir"] = V(dir);
        q["length"] = distance;
        bool found = Physics.Raycast(origin, dir, out h, distance, mask, interaction);
        q["expected"] = Hit(found, h);
        return found;
    }
    internal bool CheckCapsule(Vector3 a, Vector3 b, float radius, int mask, QueryTriggerInteraction interaction)
    {
        var q = Begin("overlap", mask);
        q["a"] = V(a);
        q["b"] = V(b);
        q["radius"] = radius;
        bool found = Physics.CheckCapsule(a, b, radius, mask, interaction);
        q["expected"] = found;
        return found;
    }
    internal bool CapsuleCast(Vector3 a, Vector3 b, float radius, Vector3 dir, out RaycastHit h, float distance,
                              int mask, QueryTriggerInteraction interaction)
    {
        var q = Begin("sweep", mask);
        q["a"] = V(a);
        q["b"] = V(b);
        q["radius"] = radius;
        q["dir"] = V(dir);
        q["length"] = distance;
        bool found = Physics.CapsuleCast(a, b, radius, dir, out h, distance, mask, interaction);
        q["expected"] = Hit(found, h);
        return found;
    }
}

