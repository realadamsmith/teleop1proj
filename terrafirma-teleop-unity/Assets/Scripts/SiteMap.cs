using UnityEngine;
namespace TerraFirma.Teleop {

/// Procedural job site: ground, cut/fill zones, haul road, cones, spoil pile, trench.
public class SiteMap : MonoBehaviour {
 static Material M(Color c){var m=new Material(Shader.Find("Standard"));m.color=c;return m;}
 GameObject Box(Vector3 p,Vector3 s,Material m,string n="Box"){var g=GameObject.CreatePrimitive(PrimitiveType.Cube);g.name=n;g.transform.SetParent(transform,false);g.transform.localPosition=p;g.transform.localScale=s;g.GetComponent<Renderer>().material=m;return g;}
 public void Build(){
  Box(new Vector3(0,-0.25f,0),new Vector3(60,0.5f,40),M(new Color(0.55f,0.42f,0.28f)),"Ground");
  Box(new Vector3(0,0.02f,0),new Vector3(50,0.05f,6),M(new Color(0.35f,0.33f,0.30f)),"HaulRoad");
  Box(new Vector3(-10,0.03f,-8),new Vector3(14,0.06f,10),M(new Color(0.85f,0.35f,0.2f)),"CutZone");
  Box(new Vector3(12,0.03f,8),new Vector3(14,0.06f,10),M(new Color(0.25f,0.6f,0.35f)),"FillZone");
  Box(new Vector3(0,0.4f,12),new Vector3(18,0.8f,2),M(new Color(0.4f,0.3f,0.2f)),"Trench");
  for(int i=0;i<10;i++){ var c=GameObject.CreatePrimitive(PrimitiveType.Cylinder); c.name="Cone"; c.transform.SetParent(transform,false); c.transform.localPosition=new Vector3(-16+i*3.5f,0.5f,-13); c.GetComponent<Renderer>().material=M(new Color(1f,0.45f,0.1f)); }
  var sun=new GameObject("Sun"); sun.transform.SetParent(transform,false); sun.transform.rotation=Quaternion.Euler(50,-30,0); sun.AddComponent<Light>().type=LightType.Directional;
 }
}
}
