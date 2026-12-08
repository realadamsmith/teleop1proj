using System.IO; using UnityEditor; using UnityEditor.SceneManagement; using UnityEngine; using UnityEngine.SceneManagement;
namespace TerraFirma.Teleop.Editor {
public static class BuildTerraFirma {
 const string ScenePath="Assets/Scenes/Main.unity";
 [MenuItem("TerraFirma/Build Scene")]
 public static void BuildScene(){
  var scene=EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
  var go=new GameObject("Bootstrap"); go.AddComponent<Bootstrap>();
  Directory.CreateDirectory("Assets/Scenes"); EditorSceneManager.SaveScene(scene, ScenePath);
  EditorBuildSettings.scenes=new[]{ new EditorBuildSettingsScene(ScenePath,true) };
  Debug.Log("[TerraFirma] Scene built at "+ScenePath+" — Bootstrap builds site/fleet/HUD at runtime.");
 }
 [MenuItem("TerraFirma/Build Windows EXE")]
 public static void BuildWindows(){
  if(!File.Exists(ScenePath)) BuildScene();
  Directory.CreateDirectory("Builds");
  var opts=new BuildPlayerOptions{ scenes=new[]{ScenePath}, locationPathName="Builds/TerraFirmaTeleop.exe", target=BuildTarget.StandaloneWindows64, options=BuildOptions.None };
  var report=UnityEditor.BuildPipeline.BuildPlayer(opts);
  Debug.Log("[TerraFirma] Build result: "+report.summary.result+" size="+report.summary.totalSize+" errors="+report.summary.totalErrors+" -> Builds/TerraFirmaTeleop.exe");
 }
 static BuildTerraFirma(){ EditorApplication.delayCall+=()=>{ if(!File.Exists(ScenePath)) BuildScene(); }; }
}}
