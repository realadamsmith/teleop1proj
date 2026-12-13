using UnityEditor;
using UnityEditor.Rendering;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

// Creates a Universal Render Pipeline asset once and makes it the project's pipeline.
public static class TerraOpsRenderPipeline
{
    const string Folder = "Assets/Settings";
    const string AssetPath = Folder + "/TerraOps URP.asset";
    const string RendererPath = Folder + "/TerraOps URP Renderer.asset";

    public static void Ensure()
    {
        var existing = AssetDatabase.LoadAssetAtPath<UniversalRenderPipelineAsset>(AssetPath);
        if (existing == null)
        {
            if (!AssetDatabase.IsValidFolder(Folder)) AssetDatabase.CreateFolder("Assets", "Settings");
            existing = Create();
        }
        if (GraphicsSettings.defaultRenderPipeline != existing) GraphicsSettings.defaultRenderPipeline = existing;
        for (int i = 0; i < QualitySettings.names.Length; i++)
        {
            QualitySettings.SetQualityLevel(i, false);
            if (QualitySettings.renderPipeline != existing) QualitySettings.renderPipeline = existing;
        }
        QualitySettings.SetQualityLevel(QualitySettings.names.Length - 1, false);
        AssetDatabase.SaveAssets();
    }

    static UniversalRenderPipelineAsset Create()
    {
        var renderer = ScriptableObject.CreateInstance<UniversalRendererData>();
        AssetDatabase.CreateAsset(renderer, RendererPath);
        var asset = UniversalRenderPipelineAsset.Create(renderer);
        AssetDatabase.CreateAsset(asset, AssetPath);

        asset.supportsHDR = true;
        asset.msaaSampleCount = 4;
        asset.shadowDistance = 90f;
        asset.shadowCascadeCount = 4;
        asset.mainLightShadowmapResolution = 4096;
        var serialized = new SerializedObject(asset);
        var soft = serialized.FindProperty("m_SoftShadowsSupported");
        if (soft != null) soft.boolValue = true;
        serialized.ApplyModifiedPropertiesWithoutUndo();
        EditorUtility.SetDirty(asset);

        try { AddAmbientOcclusion(renderer); }
        catch (System.Exception exception) { Debug.LogWarning("TerraOps: SSAO not added: " + exception.Message); }
        AssetDatabase.SaveAssets();
        return asset;
    }

    static void AddAmbientOcclusion(UniversalRendererData renderer)
    {
        var feature = ScriptableObject.CreateInstance<ScreenSpaceAmbientOcclusion>();
        feature.name = "Ambient Occlusion";
        AssetDatabase.AddObjectToAsset(feature, renderer);
        AssetDatabase.TryGetGUIDAndLocalFileIdentifier(feature, out _, out long localId);

        var serialized = new SerializedObject(renderer);
        var features = serialized.FindProperty("m_RendererFeatures");
        var map = serialized.FindProperty("m_RendererFeatureMap");
        features.arraySize++;
        features.GetArrayElementAtIndex(features.arraySize - 1).objectReferenceValue = feature;
        map.arraySize++;
        map.GetArrayElementAtIndex(map.arraySize - 1).longValue = localId;
        serialized.ApplyModifiedPropertiesWithoutUndo();
        EditorUtility.SetDirty(renderer);
    }
}
