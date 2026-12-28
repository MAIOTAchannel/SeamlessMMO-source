using System;
using System.IO;
using Seamless.Admin;
using UnityEngine;

public sealed class AdminWorldSceneCatalog : ScriptableObject
{
    public const string ResourcePath = "Admin/WorldScenes";
    [SerializeField] private AdminWorldZoneSpecificationDto[] _scenes = Array.Empty<AdminWorldZoneSpecificationDto>();

    public bool IsApprovedClientScene(string clientScene)
        => Array.Exists(_scenes, scene => scene != null && string.Equals(scene.ClientScene, clientScene, StringComparison.Ordinal));

    public bool TryGetByLogicalZone(string logicalZoneName, out AdminWorldZoneSpecificationDto specification)
    {
        foreach (AdminWorldZoneSpecificationDto scene in _scenes)
        {
            if (scene != null && string.Equals(scene.ZoneName, logicalZoneName, StringComparison.Ordinal))
            {
                specification = new AdminWorldZoneSpecificationDto { ZoneName = logicalZoneName, ClientScene = scene.ClientScene, ServerScene = scene.ServerScene };
                return true;
            }
        }
        specification = null;
        return false;
    }

    public bool TryGet(string serverSceneName, string logicalZoneName, out AdminWorldZoneSpecificationDto specification)
    {
        foreach (AdminWorldZoneSpecificationDto scene in _scenes)
        {
            if (scene != null && string.Equals(Path.GetFileNameWithoutExtension(scene.ServerScene), serverSceneName, StringComparison.Ordinal))
            {
                specification = new AdminWorldZoneSpecificationDto { ZoneName = logicalZoneName, ClientScene = scene.ClientScene, ServerScene = scene.ServerScene };
                return true;
            }
        }
        specification = null;
        return false;
    }
#if UNITY_EDITOR
    public void ConfigureForEditor(AdminWorldZoneSpecificationDto[] scenes) => _scenes = scenes;
#endif
}
