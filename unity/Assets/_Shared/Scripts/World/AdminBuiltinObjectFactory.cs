using UnityEngine;

/// <summary>
/// 管理ワールドで許可するプリミティブを、Addressables に依存しない登録済みキーから生成します。
/// サーバーとクライアントで同じキーを扱うため、任意アセットのロード経路を開きません。
/// </summary>
public static class AdminBuiltinObjectFactory
{
    public const string CubeKey = "Admin/Builtin/Cube";
    public const string SphereKey = "Admin/Builtin/Sphere";
    public const string CylinderKey = "Admin/Builtin/Cylinder";

    public static bool IsRegistered(string prefabId)
        => prefabId == CubeKey || prefabId == SphereKey || prefabId == CylinderKey;

    public static GameObject Create(string prefabId, Vector3 position, Quaternion rotation, Vector3 scale)
    {
        if (!IsRegistered(prefabId))
            return null;
        PrimitiveType type = prefabId == SphereKey ? PrimitiveType.Sphere : prefabId == CylinderKey ? PrimitiveType.Cylinder : PrimitiveType.Cube;
        GameObject result = GameObject.CreatePrimitive(type);
        result.name = prefabId.Substring("Admin/Builtin/".Length);
        result.transform.SetPositionAndRotation(position, rotation);
        result.transform.localScale = new Vector3(Mathf.Clamp(scale.x, 0.05f, 100f), Mathf.Clamp(scale.y, 0.05f, 100f), Mathf.Clamp(scale.z, 0.05f, 100f));
        return result;
    }
}
