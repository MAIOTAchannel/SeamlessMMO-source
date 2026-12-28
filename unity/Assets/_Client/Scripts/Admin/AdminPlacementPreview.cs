using System;
using Seamless.Admin;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;

public sealed class AdminPlacementPreview : MonoBehaviour
{
    private GameObject _ghost;
    private Material _material;
    private Camera _camera;
    private Action<Vector3> _placed;
    private Action _cancelled;
    private int _openedFrame;
    public bool IsActive => _ghost != null;

    public void Begin(AdminWorldPlacementDto placement, Action<Vector3> placed, Action cancelled)
    {
        Cleanup(); _camera = GetComponent<Camera>(); _placed = placed; _cancelled = cancelled;
        PrimitiveType primitive = placement.PrefabId == "Admin/Builtin/Sphere" ? PrimitiveType.Sphere :
            placement.PrefabId == "Admin/Builtin/Cylinder" ? PrimitiveType.Cylinder :
            placement.Kind == AdminWorldPlacementKind.Object ? PrimitiveType.Cube : PrimitiveType.Capsule;
        _ghost = GameObject.CreatePrimitive(primitive); _ghost.name = "AdminPlacementPreview"; _ghost.layer = 2;
        _ghost.GetComponent<Collider>().enabled = false;
        _ghost.transform.rotation = new Quaternion(placement.RotationX, placement.RotationY, placement.RotationZ, placement.RotationW);
        _ghost.transform.localScale = new Vector3(placement.ScaleX, placement.ScaleY, placement.ScaleZ);
        var renderer = _ghost.GetComponent<Renderer>(); _material = new Material(renderer.sharedMaterial); _material.color = new Color(0.1f, 0.8f, 1f); renderer.sharedMaterial = _material;
        _openedFrame = Time.frameCount;
    }

    private void Update()
    {
        if (_ghost == null || _camera == null || Mouse.current == null || Keyboard.current == null) return;
        if (Keyboard.current.escapeKey.wasPressedThisFrame) { Cancel(); return; }
        if (Mouse.current.rightButton.isPressed || (EventSystem.current != null && EventSystem.current.IsPointerOverGameObject())) return;
        Ray ray = _camera.ScreenPointToRay(Mouse.current.position.ReadValue());
        bool hit = Physics.Raycast(ray, out RaycastHit ground, 1000f, ~((1 << 2)), QueryTriggerInteraction.Ignore);
        Vector3 position = hit ? ground.point : ray.GetPoint(10f);
        if (hit) position.y += _ghost.GetComponent<Renderer>().bounds.extents.y;
        _ghost.transform.position = position;
        if (hit && Time.frameCount > _openedFrame + 1 && Mouse.current.leftButton.wasPressedThisFrame)
        {
            Action<Vector3> callback = _placed; Cleanup(); callback?.Invoke(position);
        }
    }

    public void Cancel() { Action callback = _cancelled; Cleanup(); callback?.Invoke(); }
    private void OnDisable() => Cleanup();
    private void Cleanup()
    {
        if (_ghost != null) { if (Application.isPlaying) Destroy(_ghost); else DestroyImmediate(_ghost); }
        if (_material != null) { if (Application.isPlaying) Destroy(_material); else DestroyImmediate(_material); }
        _ghost = null; _material = null; _placed = null; _cancelled = null;
    }
}
