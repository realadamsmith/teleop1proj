using System; using UnityEngine;
namespace TerraFirma.Teleop {

/// Mirrors Rust server rule: heartbeat every 250ms in teleop; >2s missing -> E-STOP + banner.
public class HeartbeatWatchdog : MonoBehaviour {
 public FleetManager Fleet; public SessionRecorder Recorder; public WebRtcClient WebRtc; public string ActiveMachineId; public bool SimulateLinkLoss;
 float _lastBeat, _timer; public event Action<string> OnHeartbeatLost; public bool InTeleop => !string.IsNullOrEmpty(ActiveMachineId);
 public void Begin(string id){ ActiveMachineId=id; _lastBeat=Time.time; }
 public void End(){ ActiveMachineId=null; }
 public void Beat(){ _lastBeat=Time.time; }
 void Update(){ if(!InTeleop) return; _timer+=Time.deltaTime;
  if(_timer>=0.25f){ _timer=0; if(!SimulateLinkLoss){ Beat(); WebRtc?.SendData("{\"type\":\"heartbeat\",\"machine_id\":\""+ActiveMachineId+"\"}"); } }
  if(Time.time-_lastBeat>2f){ var id=ActiveMachineId; End(); Fleet?.EStop(id,"heartbeat_timeout"); Recorder?.Record("heartbeat_estop",id,"heartbeat_timeout"); OnHeartbeatLost?.Invoke(id); }
 }
}
}
