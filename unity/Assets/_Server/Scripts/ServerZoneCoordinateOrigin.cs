using System;
using System.Globalization;
using UnityEngine;
using UnityEngine.AI;
using UnityEngine.SceneManagement;
using Seamless.Networking;

/// <summary>
/// scene に authoring 済みの world 座標を起動時に一度だけ local float frame へ変換し、
/// gameplay の Awake が位置をキャッシュするより先に適用する。
/// </summary>
[DefaultExecutionOrder(-10000)]
public sealed class ServerZoneCoordinateOrigin : MonoBehaviour
{
    [Header("Zone Coordinate Frame")]
    [SerializeField] private double _originX;
    [SerializeField] private double _originY;
    [SerializeField] private double _originZ;

    private bool _isReady;

    public double OriginX => _originX;
    public double OriginY => _originY;
    public double OriginZ => _originZ;
    public bool IsReady => _isReady;
    public Vector3 LocalOriginAsFloat => new((float)_originX, (float)_originY, (float)_originZ);
    public bool TryGetFrame(out ZoneCoordinateFrame frame)
        => ZoneCoordinateFrame.TryCreate(ZoneCoordinateFrame.CurrentProtocolVersion, _originX, _originY, _originZ, out frame);

    private void Awake()
    {
        ResolveLaunchOverrides();
        if (!TryGetFrame(out _))
        {
            Debug.LogError("[ServerZoneCoordinateOrigin] Zone origin は有限値でなければなりません。登録を停止します。", this);
            return;
        }

        if (Math.Abs(_originX) > float.MaxValue || Math.Abs(_originY) > float.MaxValue || Math.Abs(_originZ) > float.MaxValue)
        {
            Debug.LogError("[ServerZoneCoordinateOrigin] Zone origin が Unity local float の範囲外です。登録を停止します。", this);
            return;
        }

        // Unity の baked NavMesh は world-space で scene root と同時に移動できない。
        // collider と経路探索の座標が不一致になるため、rebake されるまで起動を fail-closed にする。
        if (LocalOriginAsFloat != Vector3.zero && NavMesh.CalculateTriangulation().vertices.Length > 0)
        {
            Debug.LogError("[ServerZoneCoordinateOrigin] Baked NavMesh を検出しました。非ゼロ origin で起動する前に local frame 用へ再ベイクしてください。", this);
            return;
        }

        Vector3 delta = -LocalOriginAsFloat;
        if (delta != Vector3.zero)
        {
            Scene scene = gameObject.scene;
            GameObject[] roots = scene.GetRootGameObjects();
            var translated = new Vector3[roots.Length];
            for (int index = 0; index < roots.Length; index++)
            {
                if (!TryTranslatePosition(roots[index].transform.position, delta, out translated[index]))
                {
                    Debug.LogError("[ServerZoneCoordinateOrigin] Zone origin would move a scene root outside finite Unity float coordinates. Registration is refused.", roots[index]);
                    return;
                }
            }
            for (int index = 0; index < roots.Length; index++)
                roots[index].transform.position = translated[index];
        }

        // Inspector の Vector3 は authoring world 値なので、root 移動だけでは local frame にならない。
        foreach (GatewayConnector connector in FindObjectsByType<GatewayConnector>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            if (connector.gameObject.scene == gameObject.scene)
                connector.ApplyCoordinateOrigin(delta);
        foreach (ServerMovementSystem movement in FindObjectsByType<ServerMovementSystem>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            if (movement.gameObject.scene == gameObject.scene)
                movement.ApplyCoordinateOrigin(delta);

        _isReady = true;
    }

    private void ResolveLaunchOverrides()
    {
        _originX = ReadLaunchDouble("-zoneOriginX", "ZONE_ORIGIN_X", _originX);
        _originY = ReadLaunchDouble("-zoneOriginY", "ZONE_ORIGIN_Y", _originY);
        _originZ = ReadLaunchDouble("-zoneOriginZ", "ZONE_ORIGIN_Z", _originZ);
    }

    private static double ReadLaunchDouble(string launchKey, string environmentKey, double fallback)
    {
        string environment = Environment.GetEnvironmentVariable(environmentKey);
        double fromEnvironment = ParseFinite(environment, fallback);
        return ParseFinite(LaunchArgs.GetString(launchKey, null), fromEnvironment);
    }

    private static double ParseFinite(string text, double fallback)
    {
        if (string.IsNullOrWhiteSpace(text))
            return fallback;
        // An explicit invalid origin must fail registration, not silently select another world frame.
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) && IsFinite(value)
            ? value
            : double.NaN;
    }

    private static bool IsFinite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);

    private static bool TryTranslatePosition(Vector3 position, Vector3 translation, out Vector3 translated)
    {
        translated = default;
        double x = (double)position.x + translation.x;
        double y = (double)position.y + translation.y;
        double z = (double)position.z + translation.z;
        if (!IsFiniteFloatCoordinate(x) || !IsFiniteFloatCoordinate(y) || !IsFiniteFloatCoordinate(z))
            return false;
        translated = new Vector3((float)x, (float)y, (float)z);
        return !float.IsNaN(translated.x) && !float.IsInfinity(translated.x) &&
               !float.IsNaN(translated.y) && !float.IsInfinity(translated.y) &&
               !float.IsNaN(translated.z) && !float.IsInfinity(translated.z);
    }

    private static bool IsFiniteFloatCoordinate(double value) =>
        !double.IsNaN(value) && !double.IsInfinity(value) && value <= float.MaxValue && value >= -float.MaxValue;

#if UNITY_EDITOR
    public void ConfigureForEditor(double x, double y, double z)
    {
        _originX = x;
        _originY = y;
        _originZ = z;
    }
#endif
}
