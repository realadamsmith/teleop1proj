using UnityEngine;
namespace TerraFirma.Teleop {

public abstract class MachinePawn : MonoBehaviour {
 public MachineState State; public float DriveSpeed=3f; protected Rigidbody Rb;
 protected Material BodyMat, DarkMat, AccentMat;
 protected static Material Mat(Color c){ var m=new Material(Shader.Find("Standard")); m.color=c; return m; }
 protected GameObject Box(string name,Transform parent,Vector3 pos,Vector3 scale,Material mat){ var g=GameObject.CreatePrimitive(PrimitiveType.Cube); g.name=name; g.transform.SetParent(parent,false); g.transform.localPosition=pos; g.transform.localScale=scale; g.GetComponent<Renderer>().material=mat; return g; }
 protected GameObject Cyl(string name,Transform parent,Vector3 pos,Vector3 scale,Material mat,Vector3 rot=default){ var g=GameObject.CreatePrimitive(PrimitiveType.Cylinder); g.name=name; g.transform.SetParent(parent,false); g.transform.localPosition=pos; g.transform.localScale=scale; g.transform.localEulerAngles=rot; g.GetComponent<Renderer>().material=mat; return g; }
 public virtual void Init(MachineState s){ State=s; transform.position=s.Position; BodyMat=Mat(new Color(0.95f,0.65f,0.10f)); DarkMat=Mat(Color.black); AccentMat=Mat(new Color(0.15f,0.15f,0.18f)); Build(); }
 protected abstract void Build();
 public virtual void ApplyDrive(float throttle,float steer){ if(State==null||State.EStopped||State.Status==MachineStatus.Exception) return; transform.Rotate(0,steer*45f*Time.deltaTime,0); transform.Translate(Vector3.forward*throttle*DriveSpeed*Time.deltaTime,Space.Self); State.Speed=throttle*DriveSpeed; State.Position=transform.position; }
 public virtual void WorkCycle(float t){}
 void Update(){ if(State!=null && State.Status==MachineStatus.Autonomous) WorkCycle(Time.time); }
}
}
