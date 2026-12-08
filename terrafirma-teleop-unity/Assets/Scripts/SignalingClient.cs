using System; using System.Net.WebSockets; using System.Text; using System.Threading; using System.Threading.Tasks; using UnityEngine;
namespace TerraFirma.Teleop {

/// WebSocket signaling to Rust server. Rust v2 primarily uses HTTP POST /webrtc/operator/{id}/offer + WS /ws for telemetry/control;
/// this client speaks the same JSON shapes over WS and exposes SDP offer/answer hooks for WebRtcClient.
[Serializable] public class SignalMessage { public string type; public string machine_id; public string sdp; public string candidate; public string command; public string detail; }
public class SignalingClient : MonoBehaviour {
 public string Url="ws://localhost:8080/ws"; // NOTE: Rust v2 default is ws://localhost:3000/ws (PORT env, default 3000). Set in HUD to match your server.
 ClientWebSocket _ws; CancellationTokenSource _cts; public bool Connected => _ws!=null && _ws.State==WebSocketState.Open;
 public event Action<SignalMessage> OnMessage; public event Action<string> OnStatus;
 public async void Connect(string url){ Url=url; _cts=new CancellationTokenSource(); _ws=new ClientWebSocket(); try{ await _ws.ConnectAsync(new Uri(Url),_cts.Token); OnStatus?.Invoke("signaling connected: "+Url); _=ReceiveLoop(); }catch(Exception e){ OnStatus?.Invoke("signaling offline (standalone mode): "+e.Message); } }
 async Task ReceiveLoop(){ var buf=new byte[8192]; while(_ws.State==WebSocketState.Open){ var r=await _ws.ReceiveAsync(new ArraySegment<byte>(buf),_cts.Token); if(r.MessageType==WebSocketMessageType.Close) break; var txt=Encoding.UTF8.GetString(buf,0,r.Count); try{ OnMessage?.Invoke(JsonUtility.FromJson<SignalMessage>(txt)); }catch{} } }
 public async void Send(string json){ if(!Connected) return; var b=Encoding.UTF8.GetBytes(json); await _ws.SendAsync(new ArraySegment<byte>(b),WebSocketMessageType.Text,true,_cts.Token); }
 public void SendControl(string machineId,string command)=> Send("{\"type\":\"control\",\"machine_id\":\""+machineId+"\",\"command\":\""+command+"\"}");
 void OnDestroy(){ try{ _cts?.Cancel(); _ws?.Dispose(); }catch{} }
}
}
