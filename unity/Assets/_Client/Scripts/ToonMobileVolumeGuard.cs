using UnityEngine;
using UnityEngine.Rendering;

[ExecuteAlways, RequireComponent(typeof(Volume)), DisallowMultipleComponent]
public sealed class ToonMobileVolumeGuard : MonoBehaviour
{
#if !UNITY_SERVER
    private void OnEnable() { Apply(Application.isMobilePlatform); }
    private void Apply(bool mobile)
    {
        if (mobile) GetComponent<Volume>().enabled = false;
    }
#endif
}
