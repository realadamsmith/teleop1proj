using System; using System.IO; using UnityEngine;
namespace TerraFirma.Teleop {

/// JSONL event log matching Rust v2 idea: one JSON object per line, ts_ms + type + machine_id.
public class SessionRecorder : MonoBehaviour {
 string _path; StreamWriter _w;
 public string FilePath => _path;
 void Awake(){ _path=Path.Combine(Application.persistentDataPath,"session.jsonl"); _w=new StreamWriter(_path,true){AutoFlush=true}; Record("session_start","", "unity_client"); }
 public void Record(string type,string machineId,string detail){
   var ts=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
   var line="{\"ts_ms\":"+ts+",\"type\":\""+Escape(type)+"\",\"machine_id\":\""+Escape(machineId)+"\",\"detail\":\""+Escape(detail)+"\"}";
   try{ _w?.WriteLine(line); }catch{} Debug.Log("[JSONL] "+line); }
 static string Escape(string s)=> (s??"").Replace("\\","\\\\").Replace("\"","\\\"");
 void OnDestroy(){ Record("session_end","",""); _w?.Dispose(); }
}
}
