using NUnit.Framework;
using System.Reflection;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using System.Collections;
using System.Linq;
using UnityEngine.Playables;
using UnityEngine.Animations;
using UnityEngine.Rendering;

#if !UNITY_SERVER
public class ToonFaceHeadDirectionTests
{
    private static void Call(ToonFaceHeadDirection x,string method) =>
        typeof(ToonFaceHeadDirection).GetMethod(method,BindingFlags.Instance|BindingFlags.NonPublic).Invoke(x,null);

    [Test]
    public void HeadDirectionUsesOwnedMaterialAndRestoresItOnDisable()
    {
        var root=(GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>("Assets/_Shared/Prefab/Capsule.prefab"));
        try {
            var component=root.GetComponent<ToonFaceHeadDirection>();
            Assert.That(component,Is.Not.Null);
            var animator=root.GetComponentInChildren<Animator>(true);
            var head=animator.GetBoneTransform(HumanBodyBones.Head);
            var face=System.Array.Find(root.GetComponentsInChildren<Renderer>(true),r=>System.Array.Exists(r.sharedMaterials,m=>m && m.name.StartsWith("UCSSU_Head_Character")));
            Assert.That(face,Is.Not.Null); var original=face.sharedMaterial;
            Call(component,"OnEnable");
            var owned=face.sharedMaterial;
            Assert.That(owned,Is.Not.SameAs(original)); Assert.That(face.HasPropertyBlock(),Is.False);
            var skin=(SkinnedMeshRenderer)face;
            var bind=skin.sharedMesh.bindposes[System.Array.IndexOf(skin.bones,head)];
            var localForward=bind.MultiplyVector(Vector3.forward).normalized;
            var localRight=bind.MultiplyVector(Vector3.right).normalized;
            head.rotation=Quaternion.Euler(30,60,0); Call(component,"UpdateDirection");
            var forward=(Vector3)owned.GetVector("_FaceHeadForward");var right=(Vector3)owned.GetVector("_FaceHeadRight");
            Assert.That(Vector3.Distance(forward,head.TransformDirection(localForward).normalized),Is.LessThan(1e-5f));
            Assert.That(Vector3.Distance(right,head.TransformDirection(localRight).normalized),Is.LessThan(1e-5f));
            Assert.That(owned.GetVector("_FaceHeadForward").w,Is.EqualTo(1f));
            Call(component,"OnDisable");Assert.That(face.sharedMaterial,Is.SameAs(original));Assert.That(owned==null,Is.True,"instance was destroyed");
            Call(component,"OnEnable");var reenabled=face.sharedMaterial;Assert.That(reenabled,Is.Not.SameAs(original));
            Call(component,"OnDestroy");Assert.That(face.sharedMaterial,Is.SameAs(original));Assert.That(reenabled==null,Is.True);
        } finally { var c=root.GetComponent<ToonFaceHeadDirection>(); if(c) Call(c,"OnDisable"); Object.DestroyImmediate(root); }
    }

    [Test]
    public void BindAxesMatchMeshAndFollowRigidHeadRotation()
    {
        var root=(GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>("Assets/_Shared/Prefab/Capsule.prefab"));
        try {
            var component=root.GetComponent<ToonFaceHeadDirection>();
            var head=root.GetComponentInChildren<Animator>(true).GetBoneTransform(HumanBodyBones.Head);
            var face=System.Array.Find(root.GetComponentsInChildren<SkinnedMeshRenderer>(true),r=>r.name=="Head_Def");
            Call(component,"OnEnable"); var mat=face.sharedMaterial;
            var initial=head.rotation;
            var initialForward=(Vector3)mat.GetVector("_FaceHeadForward");
            var initialRight=(Vector3)mat.GetVector("_FaceHeadRight");
            Assert.That(Vector3.Distance(initialForward,face.transform.forward),Is.LessThan(1e-4f));
            Assert.That(Vector3.Distance(initialRight,face.transform.right),Is.LessThan(1e-4f));
            foreach(float yaw in new[]{-90f,-60f,60f,90f}) {
                var rotation=Quaternion.AngleAxis(yaw,Vector3.up);
                head.rotation=rotation*initial; Call(component,"UpdateDirection");
                Assert.That(Vector3.Distance((Vector3)mat.GetVector("_FaceHeadForward"),rotation*initialForward),Is.LessThan(1e-4f));
                Assert.That(Vector3.Distance((Vector3)mat.GetVector("_FaceHeadRight"),rotation*initialRight),Is.LessThan(1e-4f));
            }
        } finally { var c=root.GetComponent<ToonFaceHeadDirection>(); if(c) Call(c,"OnDisable"); Object.DestroyImmediate(root); }
    }

    [Test]
    public void CharactersDoNotShareMutableFaceMaterials()
    {
        var prefab=AssetDatabase.LoadAssetAtPath<GameObject>("Assets/_Shared/Prefab/Capsule.prefab");
        var a=(GameObject)PrefabUtility.InstantiatePrefab(prefab);var b=(GameObject)PrefabUtility.InstantiatePrefab(prefab);
        try {
            var aa=a.GetComponent<ToonFaceHeadDirection>();var bb=b.GetComponent<ToonFaceHeadDirection>();Call(aa,"OnEnable");Call(bb,"OnEnable");
            var ra=System.Array.Find(a.GetComponentsInChildren<Renderer>(true),r=>System.Array.Exists(r.sharedMaterials,m=>m && m.name.Contains("(head direction)")));
            var rb=System.Array.Find(b.GetComponentsInChildren<Renderer>(true),r=>System.Array.Exists(r.sharedMaterials,m=>m && m.name.Contains("(head direction)")));
            Assert.That(ra,Is.Not.Null);Assert.That(rb,Is.Not.Null);Assert.That(ra.sharedMaterial,Is.Not.SameAs(rb.sharedMaterial));
        } finally { var ca=a.GetComponent<ToonFaceHeadDirection>(); var cb=b.GetComponent<ToonFaceHeadDirection>(); if(ca) Call(ca,"OnDisable"); if(cb) Call(cb,"OnDisable"); Object.DestroyImmediate(a);Object.DestroyImmediate(b); }
    }

    [Test]
    public void CameraRenderUsesLatestPlayableGraphPose()
    {
        var root=(GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>("Assets/_Shared/Prefab/Capsule.prefab"));
        var cameraObject=new GameObject("face order camera");
        var graph=PlayableGraph.Create("face ordering test");
        var target=new RenderTexture(128,128,24);
        var component=root.GetComponent<ToonFaceHeadDirection>();
        try {
            foreach(var behaviour in root.GetComponentsInChildren<MonoBehaviour>(true)) behaviour.enabled=false;
            var animator=root.GetComponentInChildren<Animator>(true);
            var head=animator.GetBoneTransform(HumanBodyBones.Head);
            var face=System.Array.Find(root.GetComponentsInChildren<SkinnedMeshRenderer>(true),r=>r.name=="Head_Def");
            var bind=face.sharedMesh.bindposes[System.Array.IndexOf(face.bones,head)];
            var localF=bind.MultiplyVector(Vector3.forward).normalized;
            var localR=bind.MultiplyVector(Vector3.right).normalized;
            var clip=AssetDatabase.LoadAllAssetsAtPath("Assets/_Shared/ThirdParty/StandardAssetsCharacters/Animations/Idle.fbx").OfType<AnimationClip>().First(c=>!c.name.StartsWith("__preview"));
            graph.SetTimeUpdateMode(DirectorUpdateMode.Manual);
            AnimationPlayableOutput.Create(graph,"animation",animator).SetSourcePlayable(AnimationClipPlayable.Create(graph,clip));graph.Play();
            Call(component,"OnEnable");var material=face.sharedMaterial;
            var camera=cameraObject.AddComponent<Camera>();camera.transform.position=head.position+Vector3.forward*2;camera.transform.LookAt(head.position);camera.targetTexture=target;
            for(int i=0;i<4;i++) {
                graph.Evaluate(.016f);root.transform.rotation=Quaternion.Euler(0,i*13,0);head.Rotate(Vector3.up,i*5,Space.Self);
                camera.Render();
                Assert.That(Vector3.Distance((Vector3)material.GetVector("_FaceHeadForward"),head.TransformDirection(localF).normalized),Is.LessThan(1e-4f));
                Assert.That(Vector3.Distance((Vector3)material.GetVector("_FaceHeadRight"),head.TransformDirection(localR).normalized),Is.LessThan(1e-4f));
            }
        } finally {Call(component,"OnDisable");graph.Destroy();Object.DestroyImmediate(cameraObject);Object.DestroyImmediate(target);Object.DestroyImmediate(root);}
    }

    [UnityTest]
    public IEnumerator DestroyingCharacterReleasesOwnedMaterial()
    {
        yield return new EnterPlayMode();
        var prefab=AssetDatabase.LoadAssetAtPath<GameObject>("Assets/_Shared/Prefab/Capsule.prefab");
        var root=Object.Instantiate(prefab); yield return null;
        var face=System.Array.Find(root.GetComponentsInChildren<Renderer>(true),r=>System.Array.Exists(r.sharedMaterials,m=>m && m.name.Contains("(head direction)")));
        var material=face ? face.sharedMaterial : null; bool created=material;
        Object.Destroy(root); yield return null; yield return null;
        bool released=!material;
        yield return new ExitPlayMode();
        Assert.That(created,Is.True,"runtime material should exist");
        Assert.That(released,Is.True,"owned material should be destroyed with character");
    }
}
#endif
#if UNITY_SERVER
public class ToonFaceHeadServerTests
{
    [Test] public void ServerHasNoMaterialOrUpdateCallbacks()
    {
        var flags=BindingFlags.Instance|BindingFlags.NonPublic;
        Assert.That(typeof(ToonFaceHeadDirection).GetMethod("OnEnable",flags),Is.Null);
        Assert.That(typeof(ToonFaceHeadDirection).GetMethod("UpdateDirection",flags),Is.Null);
        Assert.That(typeof(ToonFaceHeadDirection).GetMethod("BeforeCamera",flags),Is.Null);
        Assert.That(typeof(ToonFaceHeadDirection).GetMethod("OnDisable",flags),Is.Null);
    }
}
#endif
