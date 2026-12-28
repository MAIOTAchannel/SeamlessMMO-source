using System;
using UnityEngine;
using UnityEngine.AddressableAssets;
using System.Threading.Tasks;

/// <summary>
/// エンティティの生成を担当するクラス。Addressablesを使って非同期でプレハブをロードし、生成する。
/// </summary>
public class NetworkEntitySpawner
{
#if UNITY_EDITOR
    // EditMode server-path tests replace only the Addressables boundary. GatewayConnector still executes its
    // production admission, completion drain, session validation, and entity registration code.
    public static Func<string, Vector3, Quaternion, Transform, bool, bool, Task<GameObject>> EditorInstantiateOverride;
#endif
    /// <summary>
    /// 生成直後のインスタンスに対する役割別の後処理（不要コンポーネント除去など）。
    /// サーバー/クライアントの各役割層が起動時に登録する。Shared は役割固有の型を知らない。
    /// 引数: 生成された GameObject, isOwner（クライアントで自分が操作するエンティティか）。
    /// </summary>
    public static Action<GameObject, bool> ConfigureSpawnedInstance;

    /// <summary>
    /// 指定した型のコンポーネントがオブジェクトに付いていれば削除する。
    /// </summary>
    public static void StripComponents(GameObject obj, params Type[] componentTypes)
    {
        foreach (Type componentType in componentTypes)
        {
            Component[] components = obj.GetComponentsInChildren(componentType, true);
            foreach (Component component in components)
            {
                DestroyComponent(component);
            }
        }
    }

    /// <summary>
    /// 指定した型名のコンポーネントがオブジェクトに付いていれば削除する。
    /// </summary>
    public static void StripComponents(GameObject obj, params string[] componentTypeNames)
    {
        Component[] components = obj.GetComponentsInChildren<Component>(true);
        foreach (string componentTypeName in componentTypeNames)
        {
            foreach (Component component in components)
            {
                if (component == null)
                {
                    continue;
                }

                Type componentType = component.GetType();
                if (componentType.Name == componentTypeName || componentType.FullName == componentTypeName)
                {
                    DestroyComponent(component);
                }
            }
        }
    }

    private static void DestroyComponent(Component component)
    {
        if (Application.isPlaying)
        {
            UnityEngine.Object.Destroy(component);
        }
        else
        {
            UnityEngine.Object.DestroyImmediate(component);
        }
    }


    /// <summary>
    /// Addressablesを使って非同期でプレハブをロードし、生成するメソッド。
    /// </summary>
    /// <param name="prefabKey"></param>
    /// <param name="position"></param>
    /// <param name="parent"></param>
    /// <param name="trackHandle"></param>
    /// <returns></returns>
    public static Task<GameObject> InstantiateAsync(string prefabKey, Vector3 position, Transform parent = null, bool trackHandle = true, bool isOwner = false)
    {
        return InstantiateAsync(prefabKey, position, Quaternion.identity, parent, trackHandle, isOwner);
    }

    /// <summary>
    /// Addressablesを使って非同期でプレハブをロードし、生成するメソッド。
    /// </summary>
    /// <param name="prefabKey"></param>
    /// <param name="position"></param>
    /// <param name="rotation"></param>
    /// <param name="parent"></param>
    /// <param name="trackHandle"></param>
    /// <param name="isOwner">クライアントで自分が操作するエンティティかどうか。リモートプレイヤーは入力系も削除する。</param>
    /// <returns></returns>
    public static async Task<GameObject> InstantiateAsync(string prefabKey, Vector3 position, Quaternion rotation, Transform parent = null, bool trackHandle = true, bool isOwner = false)
    {
        // Addressablesからプレハブを非同期でロードして生成
#if UNITY_EDITOR
        if (EditorInstantiateOverride != null)
            return await EditorInstantiateOverride(prefabKey, position, rotation, parent, trackHandle, isOwner);
#endif
        var handle = Addressables.InstantiateAsync(prefabKey, position, rotation, parent, trackHandle);

        GameObject obj = await handle.Task;
        if (handle.Status != UnityEngine.ResourceManagement.AsyncOperations.AsyncOperationStatus.Succeeded)
        {
            Debug.LogError($"Failed to load prefab with key: {prefabKey}");
            return null;
        }

        ConfigureSpawnedInstance?.Invoke(obj, isOwner);

        return obj;
    }

    /// <summary>
    /// InstantiateAsync で生成したインスタンスを解放するメソッド。
    /// Addressables 管理下なら ReleaseInstance で、そうでなければ Destroy で破棄する。
    /// </summary>
    /// <param name="obj">破棄するインスタンス</param>
    public static void Release(GameObject obj)
    {
        if (obj == null)
        {
            return;
        }

        // trackHandle=true で生成したものは ReleaseInstance で破棄される。
        // Addressables 管理外（false が返る）の場合は通常の破棄にフォールバック。
        if (!Addressables.ReleaseInstance(obj))
        {
            // ランタイム（プレイモード）は Destroy、エディットモード（EditMode テスト等）は
            // Destroy が使えないため DestroyImmediate で破棄する。プレイ時の挙動は不変。
            if (Application.isPlaying)
            {
                UnityEngine.Object.Destroy(obj);
            }
            else
            {
                UnityEngine.Object.DestroyImmediate(obj);
            }
        }
    }
}
