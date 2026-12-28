#if !UNITY_SERVER
using System.Reflection;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

public class ToonBlobShadowTests
{
    private static readonly string[] Prefabs = {
        "Assets/_Shared/Prefab/Capsule.prefab",
        "Assets/_Shared/EnemyCreatures/Prefabs/StarterTownHornRabbit.prefab",
        "Assets/_Shared/EnemyCreatures/Prefabs/StarterTownSlime.prefab",
        "Assets/_Shared/EnemyCreatures/Prefabs/StarterTownWildBoar.prefab"
    };

    [Test] public void CharacterWrappersReceiveButDoNotCast()
    {
        foreach (string path in Prefabs)
        {
            var prefab=AssetDatabase.LoadAssetAtPath<GameObject>(path);
            Assert.That(prefab, Is.Not.Null, path);
            Assert.That(prefab.GetComponent<ToonBlobShadow>(), Is.Not.Null, path);
            var renderers=prefab.GetComponentsInChildren<Renderer>(true);
            Assert.That(renderers.Length, Is.GreaterThan(0), path);
            foreach (var r in renderers)
            {
                Assert.That(r.shadowCastingMode, Is.EqualTo(ShadowCastingMode.Off), path+"/"+r.name);
                Assert.That(r.receiveShadows, Is.True, path+"/"+r.name);
            }
        }
    }

    [Test] public void SavedLookDevMatchesCharacterShadowConfiguration()
    {
        EditorSceneManager.OpenScene("Assets/_zProject/LookDev/ToonLookDev.unity",OpenSceneMode.Single);
        var player=GameObject.Find("Unity-Chan");Assert.That(player,Is.Not.Null);
        Assert.That(player.GetComponent<ToonBlobShadow>(),Is.Not.Null);
        foreach(var r in player.GetComponentsInChildren<Renderer>(true)) {
            Assert.That(r.shadowCastingMode,Is.EqualTo(ShadowCastingMode.Off),r.name);
            Assert.That(r.receiveShadows,Is.True,r.name);
        }
        Assert.That(GameObject.Find("Road").GetComponent<Collider>(),Is.Not.Null);
    }

    [Test] public void BlobFollowsFloorAndShrinksAndFadesDuringJump()
    {
        EditorSceneManager.NewScene(NewSceneSetup.EmptyScene,NewSceneMode.Single);
        var floor=GameObject.CreatePrimitive(PrimitiveType.Cube);
        floor.transform.position=new Vector3(0,-0.5f,0);
        floor.transform.localScale=new Vector3(10,1,10);
        var character=new GameObject("Character");
        try
        {
            var capsule=character.AddComponent<CapsuleCollider>();
            capsule.center=Vector3.up; capsule.height=2;
            character.layer=6;
            var shadow=character.AddComponent<ToonBlobShadow>();
            var serialized=new SerializedObject(shadow);
            serialized.FindProperty("shadowMaterial").objectReferenceValue=AssetDatabase.LoadAssetAtPath<Material>("Assets/_zProject/Materials/ToonBlobShadow.mat");
            serialized.ApplyModifiedPropertiesWithoutUndo();
            var flags=BindingFlags.Instance|BindingFlags.NonPublic;
            typeof(ToonBlobShadow).GetMethod("OnEnable",flags).Invoke(shadow,null);
            Physics.SyncTransforms();
            typeof(ToonBlobShadow).GetMethod("LateUpdate",flags).Invoke(shadow,null);
            var renderer=character.GetComponentInChildren<MeshRenderer>(true);
            Assert.That(renderer,Is.Not.Null);
            Assert.That(renderer.gameObject.layer,Is.EqualTo(character.layer));
            Assert.That(renderer.gameObject.activeSelf,Is.True);
            Assert.That(renderer.transform.position.y,Is.EqualTo(0.015f).Within(0.005f));
            float initialSize=renderer.transform.lossyScale.x;
            var block=new MaterialPropertyBlock();renderer.GetPropertyBlock(block);float initialOpacity=block.GetFloat("_Opacity");
            character.transform.position=Vector3.up;
            Physics.SyncTransforms();
            typeof(ToonBlobShadow).GetMethod("LateUpdate",flags).Invoke(shadow,null);
            renderer.GetPropertyBlock(block);
            Assert.That(renderer.transform.position.y,Is.EqualTo(0.015f).Within(0.005f));
            Assert.That(renderer.transform.lossyScale.x,Is.LessThan(initialSize));
            Assert.That(block.GetFloat("_Opacity"),Is.LessThan(initialOpacity));
        }
        finally { Object.DestroyImmediate(character);Object.DestroyImmediate(floor); }
    }
    [Test] public void CrowdedRayQueryFindsGroundWhenInitialBufferIsFull()
    {
        EditorSceneManager.NewScene(NewSceneSetup.EmptyScene,NewSceneMode.Single);
        var floor=GameObject.CreatePrimitive(PrimitiveType.Cube);
        floor.transform.position=new Vector3(0,-0.5f,0); floor.transform.localScale=new Vector3(10,1,10);
        var character=new GameObject("Character"); character.layer=6;
        var crowd=new GameObject[80];
        try
        {
            var capsule=character.AddComponent<CapsuleCollider>(); capsule.center=Vector3.up; capsule.height=2;
            var shadow=character.AddComponent<ToonBlobShadow>();
            var serialized=new SerializedObject(shadow);serialized.FindProperty("shadowMaterial").objectReferenceValue=AssetDatabase.LoadAssetAtPath<Material>("Assets/_zProject/Materials/ToonBlobShadow.mat");serialized.ApplyModifiedPropertiesWithoutUndo();
            for(int i=0;i<crowd.Length;i++) {
                var root=new GameObject("Crowd "+i);root.layer=i<40 ? 6 : 0;root.AddComponent<ToonBlobShadow>();
                var c=root.AddComponent<BoxCollider>();c.center=new Vector3(0,0.12f,0);c.size=new Vector3(1,0.05f,1);crowd[i]=root;
            }
            var flags=BindingFlags.Instance|BindingFlags.NonPublic;
            typeof(ToonBlobShadow).GetMethod("OnEnable",flags).Invoke(shadow,null);Physics.SyncTransforms();
            typeof(ToonBlobShadow).GetMethod("LateUpdate",flags).Invoke(shadow,null);
            var renderer=character.GetComponentInChildren<MeshRenderer>(true);
            Assert.That(renderer.gameObject.activeSelf,Is.True);Assert.That(renderer.transform.position.y,Is.EqualTo(0.015f).Within(0.005f));
        }
        finally { foreach(var go in crowd) if(go)Object.DestroyImmediate(go);Object.DestroyImmediate(character);Object.DestroyImmediate(floor); }
    }
}
#endif
