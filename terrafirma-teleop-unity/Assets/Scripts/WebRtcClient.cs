using System; using System.Collections; using UnityEngine; using Unity.WebRTC;
namespace TerraFirma.Teleop {

/// Unity WebRTC peer to Rust SFU relay: recvonly video + "control" data channel (commands/acks/heartbeat).
/// Requires com.unity.webrtc. Video is receiver-ready: OnVideoTexture fires when a remote track arrives;
/// until a real machine publishes, the HUD shows a simulated feed panel.
public class WebRtcClient : MonoBehaviour {
 public SignalingClient Signaling; RTCPeerConnection _pc; RTCDataChannel _dc; public event Action<Texture> OnVideoTexture; public event Action<string> OnAck; public string IceServersJson="";
 void Start(){ StartCoroutine(WebRTC.Update()); }
 public void Connect(string machineId){ var config=new RTCConfiguration{ iceServers=new[]{ new RTCIceServer{ urls=new[]{"stun:stun.l.google.com:19302"} } } }; _pc=new RTCPeerConnection(ref config);
  _pc.OnIceCandidate=c=> Signaling?.Send("{\"type\":\"ice\",\"machine_id\":\""+machineId+"\",\"candidate\":\""+(c.Candidate??"")+"\"}");
  _pc.OnTrack=e=>{ if(e.Track is VideoStreamTrack v){ v.OnVideoReceived+=tex=>OnVideoTexture?.Invoke(tex); } };
  _dc=_pc.CreateDataChannel("control"); _dc.OnOpen=()=>Debug.Log("[WebRTC] control data channel open"); _dc.OnMessage=b=>{ var s=System.Text.Encoding.UTF8.GetString(b); OnAck?.Invoke(s); };
  _pc.AddTransceiver(TrackKind.Video,new RTCRtpTransceiverInit{direction=RTCRtpTransceiverDirection.RecvOnly});
  StartCoroutine(Negotiate(machineId)); }
 IEnumerator Negotiate(string machineId){ var op=_pc.CreateOffer(); yield return op; if(op.IsError) yield break; var desc=op.Desc; var lop=_pc.SetLocalDescription(ref desc); yield return lop;
  // In-spirit signaling: send offer over WS; Rust v2 also accepts HTTP POST /webrtc/operator/{id}/offer — see README.
  Signaling?.Send("{\"type\":\"offer\",\"machine_id\":\""+machineId+"\",\"sdp\":\""+desc.sdp.Replace("\n","\\n")+"\"}"); }
 public void HandleAnswer(string sdp){ if(_pc==null) return; var desc=new RTCSessionDescription{type=RTCSdpType.Answer,sdp=sdp}; StartCoroutine(SetRemote(desc)); }
 IEnumerator SetRemote(RTCSessionDescription d){ var op=_pc.SetRemoteDescription(ref d); yield return op; }
 public void SendData(string json){ if(_dc!=null && _dc.ReadyState==RTCDataChannelState.Open) _dc.Send(json); }
 public void SendCommand(string machineId,string command){ SendData("{\"type\":\"command\",\"machine_id\":\""+machineId+"\",\"command\":\""+command+"\"}"); Signaling?.SendControl(machineId,command); }
 public void Disconnect(){ _dc?.Close(); _pc?.Close(); _pc=null; }
 void OnDestroy(){ Disconnect(); }
}
}
