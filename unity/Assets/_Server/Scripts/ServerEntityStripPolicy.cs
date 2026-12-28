using UnityEngine;

/// <summary>
/// サーバー側で生成したエンティティから不要なクライアント向けコンポーネントを除去する方針。
/// </summary>
public static class ServerEntityStripPolicy
{
    /// <summary>
    /// Addressables 生成直後にサーバー専用の軽量化処理が必ず走るよう、共有スポーナーへフックを設定します。
    /// </summary>
    public static void Install()
    {
        NetworkEntitySpawner.ConfigureSpawnedInstance = Configure;
    }

    /// <summary>
    /// Dedicated Server に不要な描画・音声・入力系コンポーネントを生成エンティティから除去します。
    /// </summary>
    /// <param name="obj">処理対象のゲームオブジェクト。</param>
    /// <param name="isOwner">所有エンティティとして扱う場合は <c>true</c>。</param>
    private static void Configure(GameObject obj, bool isOwner)
    {
        NetworkEntitySpawner.StripComponents(
            obj,
            typeof(MeshFilter),
            typeof(Renderer),
            typeof(Animator),
            typeof(AudioSource),
            typeof(AudioListener),
            typeof(ParticleSystem),
            typeof(Light));

        NetworkEntitySpawner.StripComponents(
            obj,
            "PlayerController",
            "PlayerInput",
            "PlayerAvatarPresenter",
            "ProceduralLocomotionAnimator",
            "SpringBone",
            "SpringBonePivot",
            "SpringCapsuleCollider",
            "SpringSphereCollider",
            "SpringPanelCollider",
            "SpringManager",
            "ForceProvider");
    }
}
