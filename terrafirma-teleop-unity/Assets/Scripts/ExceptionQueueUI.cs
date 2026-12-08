using UnityEngine; using UnityEngine.UI;
namespace TerraFirma.Teleop {

public class ExceptionQueueUI : MonoBehaviour {
 public FleetManager Fleet; Text _text;
 public void Build(Transform parent){ var go=new GameObject("ExceptionQueue"); go.transform.SetParent(parent,false); _text=go.AddComponent<Text>(); _text.font=Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf"); _text.fontSize=16; _text.color=new Color(1f,0.6f,0.2f); var r=go.GetComponent<RectTransform>(); r.anchorMin=new Vector2(0.72f,0.55f); r.anchorMax=new Vector2(0.99f,0.98f); r.offsetMin=Vector2.zero; r.offsetMax=Vector2.zero; }
 void Update(){ if(_text==null||Fleet==null) return; var s="EXCEPTION QUEUE\n"; bool any=false; foreach(var m in Fleet.Machines) if(m.Status==MachineStatus.Exception){ any=true; s+=m.Id+" — "+Wire.ExceptionName(m.Exception)+"  [press "+m.Id.Substring(4)+" to take control]\n"; } if(!any) s+="(none — fleet autonomous)"; _text.text=s; }
}
}
