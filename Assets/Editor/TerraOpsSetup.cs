using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

[InitializeOnLoad]
public static class TerraOpsSetup
{
    const string ScenePath = "Assets/TerraOps.unity";

    static TerraOpsSetup()
    {
        EditorApplication.delayCall += Setup;
    }

    static void Setup()
    {
        if (PlayerSettings.colorSpace != ColorSpace.Linear) PlayerSettings.colorSpace = ColorSpace.Linear;
        TerraOpsRenderPipeline.Ensure();
        if (System.IO.File.Exists(ScenePath)) return;
        var settings = new SerializedObject(AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/ProjectSettings.asset")[0]);
        var inputHandler = settings.FindProperty("activeInputHandler");
        if (inputHandler != null)
        {
            inputHandler.intValue = 0;
            settings.ApplyModifiedProperties();
        }

        var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        new GameObject("TerraOps Console").AddComponent<TerraOpsConsole>();
        EditorSceneManager.SaveScene(scene, ScenePath);
        EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene(ScenePath, true) };
    }
}
