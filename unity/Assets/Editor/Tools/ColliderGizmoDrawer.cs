#if UNITY_EDITOR
using UnityEditor;
using UnityEngine;

/// <summary>
/// Physics Debugger を開かなくても、シーン内の有効な 3D Collider を常時確認できるようにします。
/// Scene ビューの Gizmos が無効な場合、またはメニューで表示を無効にした場合は描画しません。
/// </summary>
public static class ColliderGizmoDrawer
{
    private const string MenuPath = "SeamlessMMO/Tools/Debug/Always Show Collider Gizmos";
    private const string EditorPreferenceKey = "SeamlessMMO.ColliderGizmoDrawer.Enabled";
    private const GizmoType VisibleGizmoTypes = GizmoType.Selected | GizmoType.NonSelected;

    private static readonly Color ColliderColor = new(0.15f, 0.9f, 1f, 0.75f);
    private static readonly Color TriggerColor = new(1f, 0.55f, 0.1f, 0.8f);

    private static bool IsEnabled => EditorPrefs.GetBool(EditorPreferenceKey, true);

    [MenuItem(MenuPath, false, 2000)]
    private static void ToggleVisibility()
    {
        EditorPrefs.SetBool(EditorPreferenceKey, !IsEnabled);
        SceneView.RepaintAll();
    }

    [MenuItem(MenuPath, true)]
    private static bool ValidateToggleVisibility()
    {
        Menu.SetChecked(MenuPath, IsEnabled);
        return true;
    }

    [DrawGizmo(VisibleGizmoTypes)]
    private static void DrawMeshCollider(MeshCollider collider, GizmoType gizmoType)
    {
        if (!CanDraw(collider) || collider.sharedMesh == null)
            return;

        DrawWithGizmos(collider, () => Gizmos.DrawWireMesh(collider.sharedMesh));
    }

    [DrawGizmo(VisibleGizmoTypes)]
    private static void DrawBoxCollider(BoxCollider collider, GizmoType gizmoType)
    {
        if (!CanDraw(collider))
            return;

        DrawWithGizmos(collider, () => Gizmos.DrawWireCube(collider.center, collider.size));
    }

    [DrawGizmo(VisibleGizmoTypes)]
    private static void DrawSphereCollider(SphereCollider collider, GizmoType gizmoType)
    {
        if (!CanDraw(collider))
            return;

        DrawWithGizmos(collider, () => Gizmos.DrawWireSphere(collider.center, collider.radius));
    }

    [DrawGizmo(VisibleGizmoTypes)]
    private static void DrawCapsuleCollider(CapsuleCollider collider, GizmoType gizmoType)
    {
        if (!CanDraw(collider))
            return;

        DrawWireCapsule(
            collider.transform,
            collider.center,
            collider.radius,
            collider.height,
            collider.direction,
            ResolveColor(collider));
    }

    [DrawGizmo(VisibleGizmoTypes)]
    private static void DrawCharacterController(CharacterController controller, GizmoType gizmoType)
    {
        if (!CanDraw(controller))
            return;

        DrawWireCapsule(
            controller.transform,
            controller.center,
            controller.radius,
            controller.height,
            direction: 1,
            ResolveColor(controller));
    }

    private static bool CanDraw(Collider collider)
    {
        return IsEnabled
            && collider != null
            && collider.enabled
            && collider.gameObject.activeInHierarchy;
    }

    private static Color ResolveColor(Collider collider)
    {
        return collider.isTrigger ? TriggerColor : ColliderColor;
    }

    private static void DrawWithGizmos(Collider collider, System.Action draw)
    {
        Color previousColor = Gizmos.color;
        Matrix4x4 previousMatrix = Gizmos.matrix;

        try
        {
            Gizmos.color = ResolveColor(collider);
            Gizmos.matrix = collider.transform.localToWorldMatrix;
            draw();
        }
        finally
        {
            Gizmos.color = previousColor;
            Gizmos.matrix = previousMatrix;
        }
    }

    private static void DrawWireCapsule(
        Transform transform,
        Vector3 center,
        float radius,
        float height,
        int direction,
        Color color)
    {
        Vector3 axis = direction switch
        {
            0 => Vector3.right,
            2 => Vector3.forward,
            _ => Vector3.up,
        };
        Vector3 tangent = direction == 0 ? Vector3.up : Vector3.right;
        Vector3 bitangent = Vector3.Cross(axis, tangent).normalized;
        float halfCylinderHeight = Mathf.Max(0f, height * 0.5f - radius);
        Vector3 top = center + axis * halfCylinderHeight;
        Vector3 bottom = center - axis * halfCylinderHeight;

        Color previousColor = Handles.color;
        Matrix4x4 previousMatrix = Handles.matrix;

        try
        {
            Handles.color = color;
            Handles.matrix = transform.localToWorldMatrix;
            Handles.DrawWireDisc(top, axis, radius);
            Handles.DrawWireDisc(bottom, axis, radius);

            Handles.DrawLine(top + tangent * radius, bottom + tangent * radius);
            Handles.DrawLine(top - tangent * radius, bottom - tangent * radius);
            Handles.DrawLine(top + bitangent * radius, bottom + bitangent * radius);
            Handles.DrawLine(top - bitangent * radius, bottom - bitangent * radius);

            Handles.DrawWireArc(top, bitangent, tangent, -180f, radius);
            Handles.DrawWireArc(top, tangent, -bitangent, 180f, radius);
            Handles.DrawWireArc(bottom, bitangent, tangent, 180f, radius);
            Handles.DrawWireArc(bottom, tangent, bitangent, 180f, radius);
        }
        finally
        {
            Handles.color = previousColor;
            Handles.matrix = previousMatrix;
        }
    }
}
#endif
