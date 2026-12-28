using System;
using System.Collections.Generic;
using Seamless.Networking;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Seamless.WorldStreaming
{
    /// <summary>
    /// カメラのワールド座標から必要なセルを求め、セルシーンを Additive で読み込み・破棄する。
    /// 状態遷移は WorldCellStreamingController が持ち、ここは Unity との接続だけを行う。
    /// セルの平行移動は ClientZoneCoordinateFrame.OnSceneLoaded が行うので、ここでは動かさない。
    /// </summary>
    public sealed class ClientWorldStreamer : MonoBehaviour
    {
        private const float EvaluateIntervalSeconds = 0.25f;
        private static readonly IWorldCellSceneOps SceneOps = new UnitySceneOps();

        private WorldStreamingManifest _manifest;
        private WorldStreamingCoordinator _coordinator;
        private ClientZoneCoordinateFrame _frame;
        private float _nextEvaluateTime;

        private WorldStreamingCoordinator Coordinator
        {
            get
            {
                if (_coordinator == null)
                {
                    _coordinator = new WorldStreamingCoordinator(SceneOps);
                    _coordinator.InitialSetReady += () => InitialSetReady?.Invoke();
                }
                return _coordinator;
            }
        }

        public bool IsInitialSetReady => _coordinator != null && _coordinator.IsInitialSetReady;
        public event Action InitialSetReady;
        public WorldStreamingManifest Manifest => _manifest;
        public int LoadedCellCount => _coordinator?.Current?.LoadedCount ?? 0;
        public int LoadingCellCount => _coordinator?.Current?.LoadingCount ?? 0;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void Bootstrap()
        {
            SceneManager.sceneLoaded -= OnSceneLoaded;
            SceneManager.sceneLoaded += OnSceneLoaded;
            for (int index = 0; index < SceneManager.sceneCount; index++)
            {
                Scene scene = SceneManager.GetSceneAt(index);
                if (scene.isLoaded)
                    TryAttach(scene);
            }
        }

        private static void OnSceneLoaded(Scene scene, LoadSceneMode mode) => TryAttach(scene);

        /// <summary>読み込まれたシーンが Base シーンで、マニフェストがあるとき、その Client にストリーマを付ける。</summary>
        private static void TryAttach(Scene scene)
        {
            if (!scene.IsValid() || !WorldStreamingCatalog.TryGetManifestForBaseScene(scene.name, out WorldStreamingManifest manifest))
                return;
            foreach (GameObject root in scene.GetRootGameObjects())
            {
                Client client = root.GetComponentInChildren<Client>(true);
                if (client == null)
                    continue;
                ClientWorldStreamer streamer = client.GetComponent<ClientWorldStreamer>();
                if (streamer == null)
                    streamer = client.gameObject.AddComponent<ClientWorldStreamer>();
                if (streamer._manifest != manifest)
                    streamer.SetManifest(manifest);
                return;
            }
        }

        /// <summary>
        /// 対象ワールドを切り替える。読み込み済みと読み込み中のセルをすべて片付けてから、
        /// 最新の指定だけを開始する。
        /// </summary>
        public void SetManifest(WorldStreamingManifest manifest)
        {
            _manifest = manifest;
            _nextEvaluateTime = 0f;
            // プレイヤーの Player.log で、ストリーミングが有効かどうかを確認できるようにする。
            if (manifest != null)
                Debug.Log($"[WorldStreaming] 有効: world={System.IO.Path.GetFileNameWithoutExtension(manifest.SourceScenePath)}, cells={(manifest.Cells?.Length ?? 0)}");
            Coordinator.SetWorld(WorldStreamingWorld.FromManifest(manifest));
        }

        // 破棄後も、読み込み中のセルは完了通知で破棄まで進む（孤立させない）。
        private void OnDestroy() => _coordinator?.Shutdown();

        private void Update()
        {
            if (_coordinator == null)
                return;
            _coordinator.Update();
            if (_manifest == null || Time.unscaledTime < _nextEvaluateTime)
                return;
            _nextEvaluateTime = Time.unscaledTime + EvaluateIntervalSeconds;

            Scene baseScene = SceneManager.GetSceneByPath(_manifest.BaseScenePath);
            double x = 0d, z = 0d;
            bool valid = baseScene.IsValid() && baseScene.isLoaded && TryGetWorldPosition(out x, out z);
            _coordinator.Tick(x, z, valid, Time.unscaledTimeAsDouble);
        }

        /// <summary>カメラの local 座標に現在の zone 原点を足したワールド座標。binding 前は原点 0。</summary>
        private bool TryGetWorldPosition(out double x, out double z)
        {
            x = z = 0d;
            Transform camera = null;
            if (ThirdPersonCamera.Instance != null)
                camera = ThirdPersonCamera.Instance.transform;
            else if (Camera.main != null)
                camera = Camera.main.transform;
            if (camera == null)
                return false;
            if (_frame == null)
            {
                // Unity の fake null では ?? が右辺へ進まないので、明示的に null 判定する。
                ClientZoneCoordinateFrame frame = GetComponent<ClientZoneCoordinateFrame>();
                if (frame == null)
                    frame = FindFirstObjectByType<ClientZoneCoordinateFrame>();
                _frame = frame;
            }
            double originX = 0d, originZ = 0d;
            if (_frame != null && _frame.TryGetCurrentFrame(out ZoneCoordinateFrame current))
            {
                originX = current.OriginX;
                originZ = current.OriginZ;
            }
            Vector3 position = camera.position;
            x = originX + position.x;
            z = originZ + position.z;
            return true;
        }

        private sealed class UnitySceneOps : IWorldCellSceneOps
        {
            public IWorldCellOperation BeginLoad(string scenePath)
            {
                AsyncOperation operation = WorldStreamingCatalog.LoadSceneAsync(scenePath, LoadSceneMode.Additive);
                if (operation == null)
                {
                    Debug.LogWarning($"[WorldStreaming] セルを読み込めません: {scenePath}");
                    return null;
                }
                return new UnityOperation(operation, scenePath, load: true);
            }

            public IWorldCellOperation BeginUnload(string scenePath)
            {
                Scene scene = SceneManager.GetSceneByPath(scenePath);
                if (!scene.IsValid() || !scene.isLoaded)
                    return null;
                AsyncOperation operation = SceneManager.UnloadSceneAsync(scene);
                return operation == null ? null : new UnityOperation(operation, scenePath, load: false);
            }

            public void UnloadUnusedAssets() => Resources.UnloadUnusedAssets();
        }

        private sealed class UnityOperation : IWorldCellOperation
        {
            private readonly AsyncOperation _operation;
            private readonly string _path;
            private readonly bool _load;

            public UnityOperation(AsyncOperation operation, string path, bool load)
            {
                _operation = operation;
                _path = path;
                _load = load;
            }

            public bool IsDone => _operation.isDone;

            public bool Succeeded
            {
                get
                {
                    if (!_load)
                        return true;
                    Scene scene = SceneManager.GetSceneByPath(_path);
                    return scene.IsValid() && scene.isLoaded;
                }
            }

            public void OnDone(Action callback)
            {
                if (_operation.isDone)
                    callback();
                else
                    _operation.completed += _ => callback();
            }
        }
    }
}
