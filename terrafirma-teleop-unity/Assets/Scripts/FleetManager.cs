using System; using System.Collections.Generic; using UnityEngine;
namespace TerraFirma.Teleop {

public class FleetManager : MonoBehaviour {
 public List<MachineState> Machines { get; } = new();
 public List<MachinePawn> Pawns { get; } = new();
 public event Action<MachineState> OnException; public event Action<MachineState> OnStateChanged;
 float _nextException; static readonly ExceptionKind[] Rotation={ExceptionKind.Stuck,ExceptionKind.PersonDetected,ExceptionKind.Obstacle,ExceptionKind.LowConfidence}; int _rot;
 public SessionRecorder Recorder;
 void Awake(){
  Machines.Add(new MachineState("EXC-01","Excavator",MachineKind.Excavator,new Vector3(-6.5f,0,-4.5f)));
  Machines.Add(new MachineState("DOZ-02","Dozer",MachineKind.Dozer,new Vector3(6.5f,0,-5.5f)));
  Machines.Add(new MachineState("LDR-03","Loader",MachineKind.Loader,new Vector3(7f,0,5.5f)));
  Machines.Add(new MachineState("RLR-04","Roller",MachineKind.Roller,new Vector3(-7.5f,0,6f)));
  _nextException=Time.time+18f; }
 public void RegisterPawn(MachinePawn p){ if(!Pawns.Contains(p)) Pawns.Add(p); }
 public MachineState ById(string id)=> Machines.Find(m=>m.Id==id);
 public MachinePawn PawnFor(string id)=> Pawns.Find(p=>p.State!=null && p.State.Id==id);
 void Update(){
  foreach(var m in Machines) if(m.Status==MachineStatus.Autonomous){ m.Progress=Mathf.Repeat(m.Progress+Time.deltaTime*0.01f,1f); m.Confidence=Mathf.Clamp(0.85f+Mathf.Sin(Time.time*0.3f+m.Progress*10f)*0.1f,0,1); }
  if(Time.time>=_nextException){ _nextException=Time.time+UnityEngine.Random.Range(25f,45f); var c=Machines.Find(m=>m.Status==MachineStatus.Autonomous); if(c!=null) RaiseException(c,Rotation[_rot++%Rotation.Length]); }
 }
 public void RaiseException(MachineState m, ExceptionKind kind){ if(m.Status!=MachineStatus.Autonomous) return; m.Status=MachineStatus.Exception; m.Exception=kind; m.Speed=0; Recorder?.Record("exception",m.Id,Wire.ExceptionName(kind)); OnException?.Invoke(m); OnStateChanged?.Invoke(m); }
 public void ForceException(string id){ var m=ById(id); if(m!=null) RaiseException(m,ExceptionKind.Stuck); }
 public bool TakeControl(string id){ var m=ById(id); if(m==null||m.Status!=MachineStatus.Exception) return false; m.Status=MachineStatus.Teleop; m.Exception=ExceptionKind.None; Recorder?.Record("takeover",id,""); OnStateChanged?.Invoke(m); return true; }
 public void Resume(string id){ var m=ById(id); if(m==null) return; m.Status=MachineStatus.Autonomous; m.EStopped=false; m.Exception=ExceptionKind.None; Recorder?.Record("resume",id,""); OnStateChanged?.Invoke(m); }
 public void EStop(string id,string reason="operator"){ var m=ById(id); if(m==null) return; m.Status=MachineStatus.EStopped; m.EStopped=true; m.Speed=0; Recorder?.Record("estop",id,reason); OnStateChanged?.Invoke(m); }
}
}
