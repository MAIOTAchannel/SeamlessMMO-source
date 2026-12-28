using UnityEngine;

/// <summary>Injected into development client build scenes only; carries the authored snapshot.</summary>
public sealed class ClientDebugBoundaryCatalogLink : MonoBehaviour
{
    public ClientDebugBoundaryCatalog Catalog;
    public static ClientDebugBoundaryCatalogLink Instance { get; private set; }
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetStatic() => Instance = null;
    private void Awake()
    {
        if (Instance != null && Instance != this) { Destroy(gameObject); return; }
        Instance = this;
        DontDestroyOnLoad(gameObject);
    }
    private void OnDestroy() { if (Instance == this) Instance = null; }
}
