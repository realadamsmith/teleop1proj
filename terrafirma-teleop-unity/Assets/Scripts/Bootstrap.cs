using UnityEngine;
namespace TerraFirma.Teleop {

/// Builds the ENTIRE runtime scene from code: site, fleet, cameras, HUD, networking. No hand-wired objects.
public class Bootstrap : MonoBehaviour {
 void Awake(){ Build(); }
 public void Build(){
  var recorder=gameObject.AddComponent<SessionRecorder>();
  var site=new GameObject("JobSite").AddComponent<SiteMap>(); site.Build();
  var fleet=gameObject.AddComponent<FleetManager>(); fleet.Recorder=recorder;
  CreatePawn<ExcavatorPawn>(fleet,"EXC-01"); CreatePawn<DozerPawn>(fleet,"DOZ-02"); CreatePawn<LoaderPawn>(fleet,"LDR-03"); CreatePawn<RollerPawn>(fleet,"RLR-04");
  var lidar=new GameObject("Lidar").AddComponent<LidarVisualizer>(); lidar.transform.position=new Vector3(0,2,0);
  var cameras=gameObject.AddComponent<CameraDirector>();
  var signaling=gameObject.AddComponent<SignalingClient>(); var webrtc=gameObject.AddComponent<WebRtcClient>(); webrtc.Signaling=signaling;
  var watchdog=gameObject.AddComponent<HeartbeatWatchdog>(); watchdog.Fleet=fleet; watchdog.Recorder=recorder; watchdog.WebRtc=webrtc;
  var teleop=gameObject.AddComponent<TeleopController>(); teleop.Fleet=fleet; teleop.Cameras=cameras; teleop.Watchdog=watchdog; teleop.WebRtc=webrtc; teleop.Recorder=recorder;
  var hud=gameObject.AddComponent<HudController>(); hud.Fleet=fleet; hud.Teleop=teleop; hud.Watchdog=watchdog; teleop.Hud=hud; hud.BuildAll();
  signaling.OnMessage+=msg=>{ if(msg!=null && msg.type=="answer") webrtc.HandleAnswer(msg.sdp); };
  signaling.Connect(hud.ServerUrl); // fails soft -> standalone simulation if Rust server is not running
  recorder.Record("bootstrap","","scene built in code; server="+hud.ServerUrl);
 }
 void CreatePawn<T>(FleetManager fleet,string id) where T:MachinePawn{ var m=fleet.ById(id); var go=new GameObject(id); var pawn=go.AddComponent<T>(); pawn.Init(m); go.AddComponent<LidarVisualizer>(); fleet.RegisterPawn(pawn); }
}
}
