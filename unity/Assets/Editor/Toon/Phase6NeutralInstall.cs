using System;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

internal static class Phase6NeutralInstall
{
 public static void Apply()
 {
  const string path="Assets/_zProject/Resources/StarterTownNeutral.asset";
  var profile=AssetDatabase.LoadAssetAtPath<VolumeProfile>(path);
  if(!profile){profile=ScriptableObject.CreateInstance<VolumeProfile>();AssetDatabase.CreateAsset(profile,path);var tone=profile.Add<Tonemapping>(true);tone.mode.Override(TonemappingMode.Neutral);AssetDatabase.AddObjectToAsset(tone,profile);EditorUtility.SetDirty(profile);AssetDatabase.SaveAssets();}
  var scene=EditorSceneManager.OpenScene("Assets/_Client/Scenes/StarterTown/StarterTown.unity",OpenSceneMode.Single);
  var go=GameObject.Find("StarterTown Neutral Tonemapping") ?? new GameObject("StarterTown Neutral Tonemapping");
  var volume=go.GetComponent<Volume>() ?? go.AddComponent<Volume>(); if(!go.GetComponent<ToonMobileVolumeGuard>())go.AddComponent<ToonMobileVolumeGuard>(); volume.isGlobal=true;volume.priority=1000;volume.sharedProfile=profile;
  EditorSceneManager.MarkSceneDirty(scene);if(!EditorSceneManager.SaveScene(scene))throw new Exception("Failed to save StarterTown");
  Debug.Log("PHASE6 NEUTRAL installed "+path);
 }
}
