using UnityEngine;
using UnityEngine.UIElements;

/// <summary>メニューページごとのアバターカメラ距離。</summary>
public enum FrostAvatarCameraMode
{
    /// <summary>全身表示（キャラクター画面など）。</summary>
    FullBody,

    /// <summary>寄りのカメラ（バッグ画面など）。</summary>
    CloseUp,

    /// <summary>引きのカメラ（その他一覧画面）。</summary>
    PullBack,

    /// <summary>非表示。</summary>
    Hidden,
}

/// <summary>
/// ローカルプレイヤーの外見を専用レイヤーへ複製し、透明背景の RenderTexture へ映す UI 非依存リグ。
/// ワールドカメラやプレイヤー本体には一切触れない。
/// </summary>
public sealed class FrostAvatarRig
{
    private const float SourceRetryIntervalSec = 0.5f;
    private const float DragDegreesPerPixel = 0.45f;
    private static readonly Vector3 PreviewWorldPosition = new(10000f, 10000f, 10000f);

    private GameObject _sourceEntity;
    private int _sourceEntityId = -1;
    private bool _sourceIsOfflineDebug;
    private float _nextSourceResolveTime;
    private GameObject _previewRoot;
    private GameObject _previewVisual;
    private Camera _previewCamera;
    private Light _previewLight;
    private RenderTexture _renderTexture;
    private Quaternion _baseLocalRotation;
    private float _yawDegrees;
    private float _userFovOffset;
    private FrostAvatarCameraMode _cameraMode = FrostAvatarCameraMode.FullBody;
    private string _placeholder = FrostText.AvatarLoading;

    /// <summary>描画先の RenderTexture。生成前は <see langword="null"/>。</summary>
    public RenderTexture Texture => _renderTexture;

    /// <summary>プレビュー未表示時のプレースホルダー文言。</summary>
    public string PlaceholderText => _placeholder;

    /// <summary>現在のカメラ距離プリセット。</summary>
    public FrostAvatarCameraMode CameraMode => _cameraMode;

    /// <summary>現在の水平回転角（度）。</summary>
    public float YawDegrees => _yawDegrees;

    /// <summary>プリセットに対応する基準視野角を返す。</summary>
    public static float BaseFieldOfViewForMode(FrostAvatarCameraMode mode) => mode switch
    {
        FrostAvatarCameraMode.CloseUp => 23f,
        FrostAvatarCameraMode.PullBack => 36f,
        _ => FrostAvatarPreviewHelpers.PreviewDefaultFieldOfView,
    };

    /// <summary>カメラ距離プリセットを切り替える。</summary>
    public void SetCameraMode(FrostAvatarCameraMode mode)
    {
        _cameraMode = mode;
        ApplyCameraFov();
    }

    /// <summary>横ドラッグ量（ピクセル）でアバターを水平回転する。</summary>
    public void Rotate(float horizontalDragPixels)
    {
        _yawDegrees += horizontalDragPixels * DragDegreesPerPixel;
        if (_previewVisual != null)
            _previewVisual.transform.localRotation = FrostAvatarPreviewHelpers.CalculatePreviewRotation(_baseLocalRotation, _yawDegrees);
    }

    /// <summary>ホイール入力で視野角をズームする。</summary>
    public void Zoom(float verticalScrollDelta)
    {
        if (Mathf.Approximately(verticalScrollDelta, 0f))
            return;

        float current = ResolveEffectiveFov();
        float next = FrostAvatarPreviewHelpers.CalculatePreviewFieldOfView(current, verticalScrollDelta);
        _userFovOffset = next - BaseFieldOfViewForMode(_cameraMode);
        ApplyCameraFov();
    }

    /// <summary>ローカルエンティティを確認し、必要ならプレビューを生成・更新する。</summary>
    public void Refresh(bool force = false)
    {
        if (_cameraMode == FrostAvatarCameraMode.Hidden)
        {
            Release();
            return;
        }

        if (CanReuseCurrentPreview())
            return;

        if (!force && Time.unscaledTime < _nextSourceResolveTime)
            return;

        _nextSourceResolveTime = Time.unscaledTime + SourceRetryIntervalSec;
        GameObject source = FrostAvatarPreviewHelpers.ResolvePreviewSource(out int identity);
        if (source != null && source == _sourceEntity && identity == _sourceEntityId && _previewVisual != null)
            return;

        Release();
        _sourceEntity = source;
        _sourceEntityId = identity;
        _sourceIsOfflineDebug = source != null && source.name == "Offline Debug Player";
        if (source == null)
        {
            _placeholder = FrostText.AvatarLoading;
            return;
        }

        Transform visualRoot = FrostAvatarPreviewHelpers.FindVisualRoot(source);
        if (visualRoot == null)
        {
            _placeholder = FrostText.AvatarUnavailable;
            return;
        }

        CreatePreviewWorld();
        _previewVisual = Object.Instantiate(visualRoot.gameObject, _previewRoot.transform);
        _previewVisual.name = "FrostAvatarVisual";
        FrostAvatarPreviewHelpers.PrepareVisualCloneForPreview(_previewVisual);
        _baseLocalRotation = _previewVisual.transform.localRotation;
        _previewVisual.transform.localRotation = FrostAvatarPreviewHelpers.CalculatePreviewRotation(_baseLocalRotation, _yawDegrees);
        FrameCamera(_previewVisual);
        _placeholder = string.Empty;
    }

    /// <summary>プレビュー用のオブジェクトと RenderTexture をすべて解放する。</summary>
    public void Release()
    {
        DisposeObject(_previewVisual);
        DisposeObject(_previewRoot);
        DisposeObject(_previewCamera != null ? _previewCamera.gameObject : null);
        DisposeObject(_previewLight != null ? _previewLight.gameObject : null);
        if (_renderTexture != null)
        {
            _renderTexture.Release();
            DisposeObject(_renderTexture);
        }

        _previewVisual = null;
        _previewRoot = null;
        _previewCamera = null;
        _previewLight = null;
        _renderTexture = null;
        _sourceEntity = null;
        _sourceEntityId = -1;
        _sourceIsOfflineDebug = false;
    }

    private float ResolveEffectiveFov()
        => Mathf.Clamp(
            FrostAvatarPreviewHelpers.PreviewDefaultFieldOfView + _userFovOffset,
            FrostAvatarPreviewHelpers.PreviewMinimumFieldOfView,
            FrostAvatarPreviewHelpers.PreviewMaximumFieldOfView);

    private void ApplyCameraFov()
    {
        if (_previewCamera != null)
            _previewCamera.fieldOfView = ResolveEffectiveFov();
    }

    private bool CanReuseCurrentPreview()
    {
        if (_previewVisual == null || _sourceEntity == null)
            return false;

        Client client = Object.FindFirstObjectByType<Client>();
        if (_sourceIsOfflineDebug)
        {
            if (client != null && (client.HasLocalEntity || !string.IsNullOrEmpty(client.SessionId)))
                return false;

            return _sourceEntity.activeInHierarchy;
        }

        return client != null && client.HasLocalEntity && client.LocalEntityId == _sourceEntityId &&
               NetworkEntityManager.GetEntity(client.LocalEntityId) == _sourceEntity;
    }

    private void CreatePreviewWorld()
    {
        _previewRoot = new GameObject("FrostAvatarWorld") { hideFlags = HideFlags.DontSave };
        _previewRoot.transform.position = PreviewWorldPosition;

        var cameraObj = new GameObject("FrostAvatarCamera") { hideFlags = HideFlags.DontSave };
        cameraObj.transform.position = PreviewWorldPosition + new Vector3(0f, 1.2f, -3f);
        _previewCamera = cameraObj.AddComponent<Camera>();
        _previewCamera.cullingMask = 1 << FrostAvatarPreviewHelpers.PreviewLayer;
        _previewCamera.clearFlags = CameraClearFlags.SolidColor;
        // 霧の朝の空の上へ自然に立たせるため、背景は透明にする。
        _previewCamera.backgroundColor = new Color(0f, 0f, 0f, 0f);
        _previewCamera.fieldOfView = ResolveEffectiveFov();
        _previewCamera.nearClipPlane = 0.01f;
        _previewCamera.farClipPlane = 100f;
        _previewCamera.enabled = true;

        _renderTexture = new RenderTexture(512, 768, 16, RenderTextureFormat.ARGB32)
        {
            name = "FrostAvatarRenderTexture",
            hideFlags = HideFlags.DontSave,
        };
        _renderTexture.Create();
        _previewCamera.targetTexture = _renderTexture;

        var lightObj = new GameObject("FrostAvatarLight") { hideFlags = HideFlags.DontSave };
        lightObj.transform.position = PreviewWorldPosition + new Vector3(-2f, 4f, -3f);
        lightObj.transform.LookAt(PreviewWorldPosition + Vector3.up);
        _previewLight = lightObj.AddComponent<Light>();
        _previewLight.type = LightType.Directional;
        _previewLight.intensity = FrostAvatarPreviewHelpers.PreviewLightIntensity;
        _previewLight.cullingMask = 1 << FrostAvatarPreviewHelpers.PreviewLayer;
    }

    private void FrameCamera(GameObject visual)
    {
        Renderer[] renderers = visual.GetComponentsInChildren<Renderer>(true);
        bool hasBounds = false;
        Bounds bounds = default;
        for (int i = 0; i < renderers.Length; i++)
        {
            if (renderers[i] == null)
                continue;

            if (!hasBounds)
            {
                bounds = renderers[i].bounds;
                hasBounds = true;
            }
            else
            {
                bounds.Encapsulate(renderers[i].bounds);
            }
        }

        if (!hasBounds || _previewCamera == null)
            return;

        Vector3 target = bounds.center;
        float extent = Mathf.Max(bounds.extents.x, bounds.extents.y, bounds.extents.z, 0.5f);
        float distance = FrostAvatarPreviewHelpers.CalculatePreviewFramingDistance(extent);
        _previewCamera.transform.position = target + new Vector3(0f, extent * 0.15f, -distance);
        _previewCamera.transform.LookAt(target + Vector3.up * (extent * 0.05f));
        ApplyCameraFov();
    }

    private static void DisposeObject(Object target)
    {
        if (target == null)
            return;

        if (Application.isPlaying)
            Object.Destroy(target);
        else
            Object.DestroyImmediate(target);
    }
}

/// <summary>
/// RenderTexture のアバターを UI Toolkit 上へ表示し、ドラッグ回転とホイールズームを受け付ける要素。
/// </summary>
[UxmlElement]
public partial class FrostAvatarView : VisualElement
{
    private readonly FrostAvatarRig _rig = new();
    private readonly Image _image;
    private readonly Label _placeholder;
    private bool _dragging;
    private int _dragPointerId = -1;
    private float _lastPointerX;

    /// <summary>アバター表示要素を作成する。</summary>
    public FrostAvatarView()
    {
        AddToClassList("frost-avatar");
        _image = new Image { name = "avatar-image", scaleMode = ScaleMode.ScaleToFit, pickingMode = PickingMode.Ignore };
        _image.AddToClassList("frost-avatar__image");
        _placeholder = new Label(FrostText.AvatarLoading) { name = "avatar-placeholder", pickingMode = PickingMode.Ignore };
        _placeholder.AddToClassList("frost-avatar__placeholder");
        _placeholder.AddToClassList("frost-note");
        Add(_image);
        Add(_placeholder);

        RegisterCallback<PointerDownEvent>(OnPointerDown);
        RegisterCallback<PointerMoveEvent>(OnPointerMove);
        RegisterCallback<PointerUpEvent>(OnPointerUp);
        RegisterCallback<PointerCaptureOutEvent>(_ => _dragging = false);
        RegisterCallback<WheelEvent>(OnWheel);
        RegisterCallback<DetachFromPanelEvent>(_ => Release());
    }

    /// <summary>内部リグ。</summary>
    public FrostAvatarRig Rig => _rig;

    /// <summary>カメラ距離プリセットを設定し、非表示なら描画を解放する。</summary>
    public void SetCameraMode(FrostAvatarCameraMode mode)
    {
        EnableInClassList("frost-hidden", mode == FrostAvatarCameraMode.Hidden);
        _rig.SetCameraMode(mode);
        SyncVisual();
    }

    /// <summary>ローカルプレイヤーのプレビューを更新する。</summary>
    public void Refresh(bool force = false)
    {
        _rig.Refresh(force);
        SyncVisual();
    }

    /// <summary>RenderTexture とプレビュー用オブジェクトを解放する。</summary>
    public void Release()
    {
        _dragging = false;
        _image.image = null;
        _rig.Release();
    }

    private void SyncVisual()
    {
        bool hasTexture = _rig.Texture != null;
        _image.image = _rig.Texture;
        _image.EnableInClassList("frost-hidden", !hasTexture);
        _placeholder.text = _rig.PlaceholderText;
        _placeholder.EnableInClassList("frost-hidden", hasTexture || string.IsNullOrEmpty(_rig.PlaceholderText));
    }

    private void OnPointerDown(PointerDownEvent evt)
    {
        if (evt.button != 0)
            return;

        _dragging = true;
        _dragPointerId = evt.pointerId;
        _lastPointerX = evt.position.x;
        this.CapturePointer(evt.pointerId);
        evt.StopPropagation();
    }

    private void OnPointerMove(PointerMoveEvent evt)
    {
        if (!_dragging || evt.pointerId != _dragPointerId)
            return;

        float delta = evt.position.x - _lastPointerX;
        _lastPointerX = evt.position.x;
        _rig.Rotate(delta);
        evt.StopPropagation();
    }

    private void OnPointerUp(PointerUpEvent evt)
    {
        if (!_dragging || evt.pointerId != _dragPointerId)
            return;

        _dragging = false;
        this.ReleasePointer(evt.pointerId);
        evt.StopPropagation();
    }

    private void OnWheel(WheelEvent evt)
    {
        _rig.Zoom(-evt.delta.y);
        evt.StopPropagation();
    }
}
