using System;
using UnityEditor;

internal sealed class UAL2ActionAnimationPostprocessor : AssetPostprocessor
{
    private const string Path = "Assets/_Shared/ThirdParty/Quaternius/UAL2/Resources/QuaterniusActionAnimations/UAL2_Standard_HumanMotionNode.fbx";
    private void OnPreprocessModel()
    {
        if (!string.Equals(assetPath, Path, StringComparison.OrdinalIgnoreCase)) return;
        var importer = (ModelImporter)assetImporter;
        importer.animationType = ModelImporterAnimationType.Human;
        importer.avatarSetup = ModelImporterAvatarSetup.CreateFromThisModel;
        importer.motionNodeName = "Armature/root";
        importer.bakeAxisConversion = true;
        importer.animationCompression = ModelImporterAnimationCompression.KeyframeReduction;
        importer.materialImportMode = ModelImporterMaterialImportMode.None;
    }
    private void OnPreprocessAnimation()
    {
        if (!string.Equals(assetPath, Path, StringComparison.OrdinalIgnoreCase)) return;
        var importer = (ModelImporter)assetImporter;
        ModelImporterClipAnimation[] clips = importer.defaultClipAnimations;
        foreach (ModelImporterClipAnimation clip in clips)
        {
            clip.loopTime = false;
            clip.keepOriginalPositionY = true;
            clip.keepOriginalPositionXZ = true;
        }
        importer.clipAnimations = clips;
    }
}
