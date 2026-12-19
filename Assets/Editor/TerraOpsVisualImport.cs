using System;
using UnityEditor;
using UnityEngine;

public sealed class TerraOpsVisualImport : AssetPostprocessor
{
    const string Root = "Assets/Resources/Visuals/";

    void OnPreprocessTexture()
    {
        if (!assetPath.StartsWith(Root, StringComparison.Ordinal)) return;
        var importer = (TextureImporter)assetImporter;
        importer.maxTextureSize = 1024;
        importer.anisoLevel = 8;
        importer.wrapMode = TextureWrapMode.Repeat;
        if (assetPath.Contains("_NormalGL"))
        {
            importer.textureType = TextureImporterType.NormalMap;
            importer.sRGBTexture = false;
        }
        else if (assetPath.Contains("_AmbientOcclusion")) importer.sRGBTexture = false;
    }

    void OnPreprocessModel()
    {
        if (!assetPath.StartsWith(Root + "Workers/", StringComparison.Ordinal)) return;
        var importer = (ModelImporter)assetImporter;
        importer.animationType = ModelImporterAnimationType.Legacy;
        importer.importAnimation = true;
        importer.importCameras = false;
        importer.importLights = false;
        importer.materialImportMode = ModelImporterMaterialImportMode.ImportStandard;
        var clips = importer.defaultClipAnimations;
        foreach (var clip in clips)
        {
            clip.loopTime = true;
            clip.loopPose = true;
            clip.lockRootRotation = true;
            clip.lockRootHeightY = true;
            clip.lockRootPositionXZ = true;
            clip.keepOriginalPositionXZ = true;
        }
        importer.clipAnimations = clips;
    }
}
