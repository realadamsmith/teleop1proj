using UnityEngine; using UnityEngine.InputSystem;
namespace TerraFirma.Teleop {

/// Keyboard + gamepad teleop. WASD drive, arrows/QE joints, Space E-STOP, R resume, C camera, L link-loss sim, 1-4 select.
public class TeleopController : MonoBehaviour {
 public FleetManager Fleet; public CameraDirector Cameras; public HeartbeatWatchdog Watchdog; public WebRtcClient WebRtc; public SessionRecorder Recorder; public HudController Hud;
 public MachinePawn Active; public string ActiveId => Active!=null && Active.State!=null ? Active.State.Id : null;
 public bool TakeControl(string id){ if(Fleet==null||!Fleet.TakeControl(id)) return false; Active=Fleet.PawnFor(id); Cameras.Target=Active; Cameras.SetMode(CamMode.Chase); Watchdog.Begin(id); WebRtc?.Connect(id); Recorder?.Record("takeover",id,"unity"); return true; }
 public void Resume(){ if(ActiveId==null) return; var id=ActiveId; Fleet.Resume(id); WebRtc?.SendCommand(id,"RESUME"); Watchdog.End(); Active=null; Cameras.Target=null; Cameras.SetMode(CamMode.Overview); }
 public void EStop(string reason="operator"){ if(ActiveId==null) return; var id=ActiveId; Fleet.EStop(id,reason); WebRtc?.SendCommand(id,"ESTOP"); Hud?.ShowBanner("E-STOP — "+id); }
 void Update(){ var kb=Keyboard.current; var gp=Gamepad.current; if(kb==null) return;
  if(kb.digit1Key.wasPressedThisFrame) TakeControl("EXC-01"); if(kb.digit2Key.wasPressedThisFrame) TakeControl("DOZ-02"); if(kb.digit3Key.wasPressedThisFrame) TakeControl("LDR-03"); if(kb.digit4Key.wasPressedThisFrame) TakeControl("RLR-04");
  if(kb.cKey.wasPressedThisFrame) Cameras?.Cycle(); if(kb.rKey.wasPressedThisFrame) Resume(); if(kb.lKey.wasPressedThisFrame && Watchdog!=null) Watchdog.SimulateLinkLoss=!Watchdog.SimulateLinkLoss;
  if(kb.spaceKey.wasPressedThisFrame || (gp!=null && gp.buttonEast.wasPressedThisFrame)) EStop();
  if(Active==null) return;
  float th=(kb.wKey.isPressed?1:0)-(kb.sKey.isPressed?1:0); float st=(kb.dKey.isPressed?1:0)-(kb.aKey.isPressed?1:0);
  if(gp!=null){ var ls=gp.leftStick.ReadValue(); th+=ls.y; st+=ls.x; }
  Active.ApplyDrive(Mathf.Clamp(th,-1,1),Mathf.Clamp(st,-1,1));
  float up=(kb.upArrowKey.isPressed?1:0)-(kb.downArrowKey.isPressed?1:0); float side=(kb.rightArrowKey.isPressed?1:0)-(kb.leftArrowKey.isPressed?1:0);
  float qe=(kb.eKey.isPressed?1:0)-(kb.qKey.isPressed?1:0);
  if(Active is ExcavatorPawn ex){ ex.MoveBoom(up); ex.MoveArm(side); ex.MoveBucket(qe); if(kb.gKey.wasPressedThisFrame){ WebRtc?.SendCommand(ActiveId,"DIG"); Recorder?.Record("command",ActiveId,"DIG"); } }
  else if(Active is DozerPawn dz) dz.MoveBlade(up); else if(Active is LoaderPawn ld) ld.MoveLift(up);
 }
}
}
