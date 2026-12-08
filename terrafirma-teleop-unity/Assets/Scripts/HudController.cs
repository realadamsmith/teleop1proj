using UnityEngine; using UnityEngine.UI;
namespace TerraFirma.Teleop {

public class HudController : MonoBehaviour {
 public FleetManager Fleet; public TeleopController Teleop; public HeartbeatWatchdog Watchdog;
 Text _banner, _status; public FleetOverviewUI FleetUI; public ExceptionQueueUI QueueUI; float _bannerUntil;
 public string ServerUrl="ws://localhost:3000/ws";
 public void BuildAll(){
  var canvasGo=new GameObject("HUD"); canvasGo.transform.SetParent(transform,false); var canvas=canvasGo.AddComponent<Canvas>(); canvas.renderMode=RenderMode.ScreenSpaceOverlay; canvasGo.AddComponent<CanvasScaler>(); canvasGo.AddComponent<GraphicRaycaster>();
  _banner=MakeText(canvasGo.transform,"Banner",22,Color.red,new Vector2(0.25f,0.82f),new Vector2(0.75f,0.98f),"");
  _status=MakeText(canvasGo.transform,"Status",14,Color.white,new Vector2(0.02f,0.02f),new Vector2(0.98f,0.12f),"TerraFirma Teleop — standalone (no server). WASD drive · Arrows/QE joints · Space E-STOP · R resume · C camera · L link-loss · 1-4 take control");
  FleetUI=gameObject.AddComponent<FleetOverviewUI>(); FleetUI.Fleet=Fleet; FleetUI.Teleop=Teleop; FleetUI.Build(canvasGo.transform);
  QueueUI=gameObject.AddComponent<ExceptionQueueUI>(); QueueUI.Fleet=Fleet; QueueUI.Build(canvasGo.transform);
  if(Watchdog!=null) Watchdog.OnHeartbeatLost+=id=>ShowBanner("HEARTBEAT LOST — E-STOP SENT ("+id+")");
 }
 static Text MakeText(Transform parent,string name,int size,Color col,Vector2 aMin,Vector2 aMax,string txt){ var go=new GameObject(name); go.transform.SetParent(parent,false); var t=go.AddComponent<Text>(); t.font=Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf"); t.fontSize=size; t.color=col; t.alignment=TextAnchor.MiddleCenter; t.text=txt; var r=go.GetComponent<RectTransform>(); r.anchorMin=aMin; r.anchorMax=aMax; r.offsetMin=Vector2.zero; r.offsetMax=Vector2.zero; return t; }
 public void ShowBanner(string s){ if(_banner) _banner.text=s; _bannerUntil=Time.time+4f; }
 void Update(){ if(_banner && Time.time>_bannerUntil && _banner.text!="") _banner.text=""; }
}
}
