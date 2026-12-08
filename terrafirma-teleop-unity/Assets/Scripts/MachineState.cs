using System; using UnityEngine;
namespace TerraFirma.Teleop {

public enum MachineStatus { Autonomous, Exception, Teleop, EStopped }
public enum ExceptionKind { None, Stuck, PersonDetected, Obstacle, LowConfidence }
public enum MachineKind { Excavator, Dozer, Loader, Roller }
[Serializable] public class MachineState {
 public string Id; public string DisplayName; public MachineKind Kind;
 public MachineStatus Status = MachineStatus.Autonomous;
 public ExceptionKind Exception = ExceptionKind.None;
 public float Progress; public float Confidence = 0.92f; public float Speed;
 public bool EStopped; public Vector3 Position;
 public string StatusWire => Status switch { MachineStatus.Teleop=>"teleop", MachineStatus.Exception=>"exception", MachineStatus.EStopped=>"estopped", _=>"autonomous" };
 public string ExceptionWire => Exception switch { ExceptionKind.Stuck=>"STUCK", ExceptionKind.PersonDetected=>"PERSON_DETECTED", ExceptionKind.Obstacle=>"OBSTACLE", ExceptionKind.LowConfidence=>"LOW_CONFIDENCE", _=>null };
 public MachineState(string id,string name,MachineKind k,Vector3 pos){Id=id;DisplayName=name;Kind=k;Position=pos;}
}
public static class Wire {
 public static string ExceptionName(ExceptionKind e)=> e switch {ExceptionKind.Stuck=>"STUCK",ExceptionKind.PersonDetected=>"PERSON_DETECTED",ExceptionKind.Obstacle=>"OBSTACLE",ExceptionKind.LowConfidence=>"LOW_CONFIDENCE",_=>"NONE"};
}
}
