using System.Collections.Generic; using UnityEngine; using UnityEngine.UI;
namespace TerraFirma.Teleop {

/// Fleet cards built in code (no hand-wired prefabs).
public class FleetOverviewUI : MonoBehaviour {
 public FleetManager Fleet; public TeleopController Teleop; readonly Dictionary<string,Text> _cards=new();
 Transform _root;
 public void Build(Transform parent){ _root=new GameObject("FleetOverview").transform; _root.SetParent(parent,false); var rt=_root.GetComponent<RectTransform>()??_root.gameObject.AddComponent<RectTransform>(); rt.anchorMin=new Vector2(0,0.55f); rt.anchorMax=new Vector2(0.28f,0.98f); rt.offsetMin=new Vector2(8,0); rt.offsetMax=new Vector2(0,-8);
  if(Fleet==null) return; float y=0;
  foreach(var m in Fleet.Machines){ var go=new GameObject("Card_"+m.Id); go.transform.SetParent(_root,false); var txt=go.AddComponent<Text>(); txt.font=Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf"); txt.fontSize=15; txt.color=Color.white; var r=go.GetComponent<RectTransform>(); r.anchorMin=new Vector2(0,1); r.anchorMax=new Vector2(1,1); r.pivot=new Vector2(0,1); r.anchoredPosition=new Vector2(0,-y); r.sizeDelta=new Vector2(0,70); _cards[m.Id]=txt; y+=74; } Refresh(); }
 public void Refresh(){ if(Fleet==null) return; foreach(var m in Fleet.Machines) if(_cards.TryGetValue(m.Id,out var t)) t.text=m.Id+" "+m.DisplayName+"\n"+m.StatusWire+"  conf "+(m.Confidence*100f).ToString("0")+"%  prog "+(m.Progress*100f).ToString("0")+"%"+(m.Exception!=ExceptionKind.None?"\n! "+Wire.ExceptionName(m.Exception):"")+(m.EStopped?" E-STOPPED":""); }
 void Update(){ Refresh(); }
}
}
