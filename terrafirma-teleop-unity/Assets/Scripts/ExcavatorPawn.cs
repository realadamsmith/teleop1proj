using UnityEngine;
namespace TerraFirma.Teleop {

public class ExcavatorPawn : MachinePawn {
 public Transform BoomPivot, ArmPivot, BucketPivot; float _boom=-20f,_arm=30f,_bucket=20f;
 protected override void Build(){
  Box("Tracks",transform,new Vector3(0,0.35f,0),new Vector3(2.6f,0.7f,3.2f),DarkMat);
  Box("Body",transform,new Vector3(0,1.1f,0),new Vector3(2.2f,0.9f,2.4f),BodyMat);
  Box("Cab",transform,new Vector3(-0.6f,1.9f,0.4f),new Vector3(0.9f,0.9f,0.9f),AccentMat);
  BoomPivot=new GameObject("BoomPivot").transform; BoomPivot.SetParent(transform,false); BoomPivot.position=transform.position+new Vector3(0.6f,1.5f,1f);
  var boom=Box("Boom",BoomPivot,Vector3.zero,new Vector3(0.5f,0.5f,3f),BodyMat); boom.transform.localPosition=new Vector3(0,0.6f,1.2f);
  ArmPivot=new GameObject("ArmPivot").transform; ArmPivot.SetParent(BoomPivot,false); ArmPivot.localPosition=new Vector3(0,1.2f,2.4f);
  var arm=Box("Arm",ArmPivot,Vector3.zero,new Vector3(0.4f,0.4f,2.2f),BodyMat); arm.transform.localPosition=new Vector3(0,-0.4f,0.9f);
  BucketPivot=new GameObject("BucketPivot").transform; BucketPivot.SetParent(ArmPivot,false); BucketPivot.localPosition=new Vector3(0,-0.8f,1.8f);
  Box("Bucket",BucketPivot,new Vector3(0,-0.3f,0.3f),new Vector3(0.9f,0.6f,0.8f),DarkMat);
  ApplyJoints(); }
 void ApplyJoints(){ if(BoomPivot) BoomPivot.localRotation=Quaternion.Euler(_boom,0,0); if(ArmPivot) ArmPivot.localRotation=Quaternion.Euler(_arm,0,0); if(BucketPivot) BucketPivot.localRotation=Quaternion.Euler(_bucket,0,0); }
 public void MoveBoom(float d){ _boom=Mathf.Clamp(_boom+d*45f*Time.deltaTime,-50f,40f); ApplyJoints(); }
 public void MoveArm(float d){ _arm=Mathf.Clamp(_arm+d*45f*Time.deltaTime,-20f,90f); ApplyJoints(); }
 public void MoveBucket(float d){ _bucket=Mathf.Clamp(_bucket+d*60f*Time.deltaTime,-40f,100f); ApplyJoints(); }
 public override void WorkCycle(float t){ _boom=-20f+Mathf.Sin(t*0.7f)*12f; _arm=30f+Mathf.Sin(t*0.7f+1f)*15f; _bucket=20f+Mathf.Sin(t*0.9f)*20f; ApplyJoints(); }
}
}
