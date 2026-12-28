#if UNITY_EDITOR
using System;
using System.IO;
using System.Xml.Linq;
using UnityEditor;
using UnityEngine;

public static class LinkXmlGenerator
{
    private const string LinkXmlPath = "Assets/AddressableAssetsData/link.xml";

    [MenuItem("SeamlessMMO/Build/Generate link.xml")]
    public static void GenerateFromMenu()
    {
        try
        {
            Generate();
            EditorUtility.DisplayDialog("link.xml generated", LinkXmlPath, "OK");
        }
        catch (Exception exception)
        {
            Debug.LogException(exception);
            EditorUtility.DisplayDialog("link.xml generation failed", exception.Message, "OK");
        }
    }

    public static bool Generate()
    {
        var document = new XDocument(
            new XElement("linker",
                Assembly("Seamless.Client, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null",
                    Type("PlayerController", "all")),
                Assembly("Seamless.Shared, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null",
                    Type("PlayerMovement", "all")),
                Assembly("Unity.Addressables, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null", "all",
                    Type("UnityEngine.AddressableAssets.Addressables", "all")),
                Assembly("Unity.InputSystem, Version=1.19.0.0, Culture=neutral, PublicKeyToken=null",
                    Type("UnityEngine.InputSystem.InputActionAsset", "all"),
                    Type("UnityEngine.InputSystem.PlayerInput", "all"),
                    SerializedType("UnityEngine.InputSystem.InputAction"),
                    SerializedType("UnityEngine.InputSystem.InputActionMap"),
                    SerializedType("UnityEngine.InputSystem.InputBinding"),
                    SerializedType("UnityEngine.InputSystem.InputControlScheme"),
                    SerializedType("UnityEngine.InputSystem.InputControlScheme/DeviceRequirement"),
                    SerializedType("UnityEngine.InputSystem.PlayerInput/ControlsChangedEvent"),
                    SerializedType("UnityEngine.InputSystem.PlayerInput/DeviceLostEvent"),
                    SerializedType("UnityEngine.InputSystem.PlayerInput/DeviceRegainedEvent")),
                Assembly("Unity.ResourceManager, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null", "all",
                    Type("UnityEngine.ResourceManagement.ResourceProviders.AssetBundleProvider", "all"),
                    Type("UnityEngine.ResourceManagement.ResourceProviders.BundledAssetProvider", "all"),
                    Type("UnityEngine.ResourceManagement.ResourceProviders.InstanceProvider", "all"),
                    Type("UnityEngine.ResourceManagement.ResourceProviders.SceneProvider", "all")),
                Assembly("UnityEngine.CoreModule, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null",
                    Type("UnityEngine.GameObject", "all"),
                    Type("UnityEngine.Material", "all"),
                    Type("UnityEngine.MeshFilter", "all"),
                    Type("UnityEngine.MeshRenderer", "all"),
                    Type("UnityEngine.Object", "all"),
                    Type("UnityEngine.Shader", "all"),
                    Type("UnityEngine.Transform", "all"),
                    SerializedType("UnityEngine.Events.PersistentCallGroup")),
                Assembly("UnityEngine.PhysicsModule, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null",
                    Type("UnityEngine.CapsuleCollider", "all"))));

        var fullPath = Path.GetFullPath(LinkXmlPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath) ?? string.Empty);
        document.Save(fullPath);
        AssetDatabase.ImportAsset(LinkXmlPath);
        AssetDatabase.SaveAssets();
        Debug.Log($"Generated {LinkXmlPath}");
        return true;
    }

    private static XElement Assembly(string fullname, params XElement[] types)
    {
        return Assembly(fullname, null, types);
    }

    private static XElement Assembly(string fullname, string preserve, params XElement[] types)
    {
        var element = new XElement("assembly", new XAttribute("fullname", fullname));
        if (!string.IsNullOrEmpty(preserve))
        {
            element.SetAttributeValue("preserve", preserve);
        }

        element.Add(types);
        return element;
    }

    private static XElement Type(string fullname, string preserve)
    {
        return new XElement("type",
            new XAttribute("fullname", fullname),
            new XAttribute("preserve", preserve));
    }

    private static XElement SerializedType(string fullname)
    {
        return new XElement("type",
            new XAttribute("fullname", fullname),
            new XAttribute("preserve", "nothing"),
            new XAttribute("serialized", "true"));
    }
}
#endif
