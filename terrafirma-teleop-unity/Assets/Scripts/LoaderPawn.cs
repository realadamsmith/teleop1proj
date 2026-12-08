using UnityEngine;
namespace TerraFirma.Teleop {

public class LoaderPawn : MachinePawn {
 public Transform ArmPivot; float _lift;
 protected override void Build(){ Box("Body",transform,new Vector3(0,0.9f,0),new Vector3(2f,1f,3.4f),BodyMat); Box("Cab",transform,new Vector3(0,1.8f,-0.6f),new Vector3(1.2f,0.9f,1.2f),AccentMat); Cyl("Wheel",transform,new Vector3(-1.1f,0.5f,1.2f),new Vector3(1f,0.4f,1f),DarkMat,new Vector3(0,0,90)); Cyl("Wheel",transform,new Vector3(1.1f,0.5f,1.2f),new Vector3(1f,0.4f,1f),DarkMat,new Vector3(0,0,90)); Cyl("Wheel",transform,new Vector3(-1.1f,0.5f,-1.2f),new Vector3(1f,0.4f,1f),DarkMat,new Vector3(0,0,90)); Cyl("Wheel",transform,new Vector3(1.1f,0.5f,-1.2f),new Vector3(1f,0.4f,1f),DarkMat,new Vector3(0,0,90)); ArmPivot=new GameObject("ArmPivot").transform; ArmPivot.SetParent(transform,false); ArmPivot.localPosition=new Vector3(0,1.2f,1.4f); Box("LiftArm",ArmPivot,new Vector3(0,0.3f,0.9f),new Vector3(1.6f,0.35f,2f),BodyMat); Box("Bucket",ArmPivot,new Vector3(0,0,2f),new Vector3(2f,0.7f,0.8f),DarkMat); }
 public void MoveLift(float d){ _lift=Mathf.Clamp(_lift+d*30f*Time.deltaTime,-10f,45f); if(ArmPivot) ArmPivot.localRotation=Quaternion.Euler(-_lift,0,0); }
 public override void WorkCycle(float t){ _lift=15f+Mathf.Sin(t*0.6f)*12f; if(ArmPivot) ArmPivot.localRotation=Quaternion.Euler(-_lift,0,0); }
}
}
