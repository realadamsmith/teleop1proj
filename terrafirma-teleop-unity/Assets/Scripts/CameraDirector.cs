using UnityEngine;
namespace TerraFirma.Teleop {

public enum CamMode { Overview, Chase, BucketCab }
public class CameraDirector : MonoBehaviour {
 public Camera Cam; public CamMode Mode=CamMode.Overview; public MachinePawn Target;
 void Awake(){ if(Cam==null){ var go=new GameObject("Main Camera"); go.tag="MainCamera"; Cam=go.AddComponent<Camera>(); go.AddComponent<AudioListener>(); } }
 public void SetMode(CamMode m){ Mode=m; }
 public void Cycle(){ Mode=(CamMode)(((int)Mode+1)%3); }
 void LateUpdate(){ if(Cam==null) return;
  if(Mode==CamMode.Overview||Target==null){ Cam.transform.position=new Vector3(0,28, -28); Cam.transform.LookAt(0,0,0); }
  else if(Mode==CamMode.Chase){ var t=Target.transform; Cam.transform.position=t.position - t.forward*9 + Vector3.up*5; Cam.transform.LookAt(t.position+Vector3.up*1.5f); }
  else { var t=Target.transform; Cam.transform.position=t.position + t.forward*1.5f + Vector3.up*2.6f; Cam.transform.rotation=t.rotation; }
 }
}
}
