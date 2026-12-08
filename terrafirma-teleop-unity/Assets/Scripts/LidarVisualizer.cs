using UnityEngine;
namespace TerraFirma.Teleop {

/// Simulated rotating LiDAR: ParticleSystem points coloured by distance (green near -> red far is avoided; here cyan near, magenta far).
public class LidarVisualizer : MonoBehaviour {
 ParticleSystem _ps; ParticleSystem.Particle[] _pts; public int PointCount=720; public float Range=18f; float _angle;
 void Start(){ var go=new GameObject("LidarPoints"); go.transform.SetParent(transform,false); _ps=go.AddComponent<ParticleSystem>(); var main=_ps.main; main.loop=true; main.startLifetime=0.25f; main.startSize=0.12f; main.maxParticles=PointCount; main.simulationSpace=ParticleSystemSimulationSpace.World; var em=_ps.emission; em.enabled=false; _pts=new ParticleSystem.Particle[PointCount]; }
 void Update(){ if(_ps==null) return; _angle+=Time.deltaTime*180f;
  for(int i=0;i<PointCount;i++){ float a=Mathf.Deg2Rad*(_angle+i*(360f/48f)); float ring=(i%15)/15f; float d=2f+ring*Range*(0.7f+0.3f*Mathf.Sin(i*12.9898f)); Vector3 p=transform.position+new Vector3(Mathf.Cos(a)*d,1.2f-ring*0.5f,Mathf.Sin(a)*d); _pts[i].position=p; _pts[i].startSize=0.12f; _pts[i].startColor=Color.Lerp(Color.cyan,Color.magenta,ring); _pts[i].remainingLifetime=0.25f; }
  _ps.SetParticles(_pts,PointCount); }
}
}
