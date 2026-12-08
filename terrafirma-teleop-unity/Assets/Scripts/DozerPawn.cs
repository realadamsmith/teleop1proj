using UnityEngine;
namespace TerraFirma.Teleop {

public class DozerPawn : MachinePawn {
 public Transform BladePivot; float _blade;
 protected override void Build(){ Box("Tracks",transform,Vector3.up*0.35f,new Vector3(2.4f,0.7f,3.4f),DarkMat); Box("Body",transform,new Vector3(0,1.1f,-0.2f),new Vector3(2f,0.9f,2.4f),BodyMat); Box("Cab",transform,new Vector3(0,1.9f,-0.5f),new Vector3(1.2f,0.9f,1.2f),AccentMat); BladePivot=new GameObject("BladePivot").transform; BladePivot.SetParent(transform,false); BladePivot.localPosition=new Vector3(0,0.6f,1.9f); Box("Blade",BladePivot,Vector3.zero,new Vector3(3.2f,1f,0.25f),DarkMat); }
 public void MoveBlade(float d){ _blade=Mathf.Clamp(_blade+d*0.8f*Time.deltaTime,-0.3f,0.5f); if(BladePivot) BladePivot.localPosition=new Vector3(0,0.6f+_blade,1.9f); }
 public override void WorkCycle(float t){ MoveBlade(Mathf.Sin(t)); }
}
}
