using UnityEngine;
#if !UNITY_SERVER
using System.Collections.Generic;
using UnityEngine.Rendering;
#endif

// Each character owns its face material. No per-renderer property block is used.
[DisallowMultipleComponent]
public sealed class ToonFaceHeadDirection : MonoBehaviour
{
    [SerializeField] private Transform head;
    [SerializeField] private Renderer faceRenderer;
#if !UNITY_SERVER
    private static readonly List<ToonFaceHeadDirection> Active=new List<ToonFaceHeadDirection>();
    private static readonly Plane[] CameraPlanes=new Plane[6];
    private static readonly int ForwardId=Shader.PropertyToID("_FaceHeadForward");
    private static readonly int RightId=Shader.PropertyToID("_FaceHeadRight");
    private Material original;
    private Material instance;
    private int materialSlot=-1;
    private Vector3 bindForward;
    private Vector3 bindRight;
    private Quaternion lastRotation;
    private bool hasRotation;

    private void OnEnable()
    {
        if(instance) return;
        if(!head) {
            var animator=GetComponentInChildren<Animator>(true);
            if(animator && animator.isHuman) head=animator.GetBoneTransform(HumanBodyBones.Head);
        }
        if(!head) { Debug.LogWarning("Toon face shadow: humanoid head bone not found; using object direction.",this); return; }
        if(!faceRenderer) {
            foreach(var r in GetComponentsInChildren<Renderer>(true)) {
                foreach(var m in r.sharedMaterials) if(m && m.HasProperty("_FaceShadowEnable") && m.GetFloat("_FaceShadowEnable")>0.001f) {faceRenderer=r; break;}
                if(faceRenderer) break;
            }
        }
        if(!faceRenderer) { Debug.LogWarning("Toon face shadow: face renderer not found; using object direction.",this); return; }
        // Bind poses transform mesh-local axes into bone-local axes. Head bone
        // axes are not necessarily the face mesh axes (UCSSU is tilted ~6.8 degrees).
        var skin=faceRenderer as SkinnedMeshRenderer;
        int boneIndex=skin ? System.Array.IndexOf(skin.bones, head) : -1;
        var bindposes=skin && skin.sharedMesh ? skin.sharedMesh.bindposes : null;
        if(boneIndex<0 || bindposes==null || boneIndex>=bindposes.Length) {
            Debug.LogWarning("Toon face shadow: head bind pose not found; using object direction.",this); return;
        }
        bindForward=bindposes[boneIndex].MultiplyVector(Vector3.forward).normalized;
        bindRight=bindposes[boneIndex].MultiplyVector(Vector3.right).normalized;
        var materials=faceRenderer.sharedMaterials;
        for(int i=0;i<materials.Length;i++) {
            var m=materials[i]; if(!m || !m.HasProperty("_FaceShadowEnable") || m.GetFloat("_FaceShadowEnable")<=0.001f) continue;
            original=m; materialSlot=i; instance=new Material(m) {name=m.name+" (head direction)", hideFlags=HideFlags.DontSave};
            materials[i]=instance; faceRenderer.sharedMaterials=materials; UpdateDirection(); Register(); return;
        }
        Debug.LogWarning("Toon face shadow: face material not found; using object direction.",this);
    }

    private void Register()
    {
        if(Active.Count==0) RenderPipelineManager.beginCameraRendering+=BeforeCamera;
        Active.Add(this);
    }

    private static void BeforeCamera(ScriptableRenderContext context, Camera camera)
    {
        if(!camera) return;
        GeometryUtility.CalculateFrustumPlanes(camera,CameraPlanes);
        foreach(var entry in Active) {
            if(!entry || !entry.faceRenderer || !entry.faceRenderer.enabled) continue;
            // isVisible can still describe the preceding camera/frame. The bounds
            // check also catches an object entering this camera for the first time.
            if(!entry.faceRenderer.isVisible && !GeometryUtility.TestPlanesAABB(CameraPlanes,entry.faceRenderer.bounds)) continue;
            entry.UpdateDirection();
        }
    }

    internal static bool TryGetFocusCenter(Vector3 cameraPosition, out Vector3 center)
    {
        center = default;
        float bestDistSq = float.MaxValue;
        bool found = false;
        for(int i=0;i<Active.Count;i++) {
            var entry=Active[i];
            if(!entry || !entry.faceRenderer || !entry.faceRenderer.enabled) continue;
            Vector3 pos = entry.head
                ? entry.head.position - new Vector3(0f, 0.45f, 0f)
                : entry.faceRenderer.bounds.center - new Vector3(0f, 0.45f, 0f);
            float distSq = (pos - cameraPosition).sqrMagnitude;
            if(distSq < bestDistSq) { bestDistSq = distSq; center = pos; found = true; }
        }
        return found;
    }

    private void UpdateDirection()
    {
        if(!instance || !head) return;
        var rotation=head.rotation;
        if(hasRotation && rotation.x==lastRotation.x && rotation.y==lastRotation.y && rotation.z==lastRotation.z && rotation.w==lastRotation.w) return;
        lastRotation=rotation; hasRotation=true;
        Vector3 f=head.TransformDirection(bindForward).normalized, r=head.TransformDirection(bindRight).normalized;
        instance.SetVector(ForwardId,new Vector4(f.x,f.y,f.z,1));
        instance.SetVector(RightId,new Vector4(r.x,r.y,r.z,1));
    }

    private void OnDisable() { Release(); }
    private void OnDestroy() { Release(); }
    private void Release()
    {
        if(Active.Remove(this) && Active.Count==0) RenderPipelineManager.beginCameraRendering-=BeforeCamera;
        hasRotation=false;
        if(!instance) return;
        if(faceRenderer && materialSlot>=0) {
            var materials=faceRenderer.sharedMaterials;
            if(materialSlot<materials.Length && materials[materialSlot]==instance) { materials[materialSlot]=original; faceRenderer.sharedMaterials=materials; }
        }
        if(Application.isPlaying) Destroy(instance); else DestroyImmediate(instance);
        instance=null; original=null; materialSlot=-1;
    }
#endif
}
