using UnityEngine;
namespace TerraFirma.Teleop {

public class RollerPawn : MachinePawn {
 Transform _drum;
 protected override void Build(){ Box("Body",transform,new Vector3(0,1f,-0.4f),new Vector3(2f,1f,2.4f),BodyMat); Box("Cab",transform,new Vector3(0,1.9f,-0.8f),new Vector3(1.2f,0.9f,1f),AccentMat); _drum=Cyl("Drum",transform,new Vector3(0,0.6f,1.6f),new Vector3(2.4f,0.6f,1.2f),AccentMat,new Vector3(0,0,90)).transform; Cyl("RearWheelL",transform,new Vector3(-0.9f,0.5f,-1.4f),new Vector3(0.9f,0.4f,0.9f),DarkMat,new Vector3(0,0,90)); Cyl("RearWheelR",transform,new Vector3(0.9f,0.5f,-1.4f),new Vector3(0.9f,0.4f,0.9f),DarkMat,new Vector3(0,0,90)); }
 public override void WorkCycle(float t){ if(_drum) _drum.Rotate(30f*Time.deltaTime,0,0,Space.Self); }
}
}
