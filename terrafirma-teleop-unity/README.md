# TerraFirma Teleop — Unity Edition

A Unity **2022.3 LTS** remote-operation client for heavy machinery, built as a
portfolio prototype for TerraFirma's Full-Stack Software Engineer role
(Robot Ranch, Austin, TX). One operator supervises four semi-autonomous
machines — **EXC-01 Excavator, DOZ-02 Dozer, LDR-03 Loader, RLR-04 Roller** —
takes control when a machine raises an exception, drives/digs/E-stops, then
resumes autonomy. It reuses the architecture of the Rust v2 prototype in
`../terrafirma-teleop/` (Axum server, WebRTC SFU-style relay, webrtc crate 0.9).

> Prototype only — not affiliated with TerraFirma, and not for use with real
> heavy equipment. **Not compiled on the authoring VM** (Linux, no Unity
> Editor/license/GPU) — you build the `.exe` on Windows, steps below.

## Architecture

```
 Unity Operator Client (this project, Windows .exe)
   FleetOverviewUI + ExceptionQueueUI (uGUI, built in code)
   TeleopController (Input System: keyboard + gamepad)
   MachinePawn x4 (primitives, jointed excavator boom/arm/bucket)
   LidarVisualizer (simulated rotating point cloud, coloured by distance)
   CameraDirector (Overview / Chase / Bucket-Cab)
   HeartbeatWatchdog (250 ms heartbeat, >2 s missing -> E-STOP)
   WebRtcClient (com.unity.webrtc) + SignalingClient (WebSocket)
        │  WebRTC video (recvonly) + "control" data channel (commands/acks)
        │  WebSocket signaling / telemetry / control JSON
        ▼
 Rust v2 server (../terrafirma-teleop, `cargo run`)
   Axum + webrtc-rs SFU-style relay: machine PC -> RTP forward -> operator PC
   Server-side heartbeat watchdog (>2 s -> E-STOP), JSONL session recording
   ICE/TURN via env (ICE_SERVERS / TURN_URL / TURN_USERNAME / TURN_CREDENTIAL)
        │
        ▼
 Machines (real gateways in production; browser simulators in v2 demo)
```

Signaling note: `SignalingClient` defaults to `ws://localhost:8080/ws` and is
configurable in the HUD (`HudController.ServerUrl`, default
`ws://localhost:3000/ws` to match the Rust server's default `PORT=3000`).
Rust v2's canonical WebRTC signaling is HTTP POST
`/webrtc/operator/{id}/offer` (WHIP/WHEP-flavoured, no trickle ICE);
`WebRtcClient` sends its offer over the WebSocket in the same JSON spirit and
is structured so swapping that one send for the HTTP POST is a small change.

## Run guide (Windows 11)

### 1. Install
1. **Unity Hub** → install **Unity 2022.3 LTS** (project pins 2022.3.42f1 in
   `ProjectSettings/ProjectVersion.txt`; any 2022.3.x opens it) with the
   **Windows Build Support (IL2CPP)** module.
2. No other downloads: machines/site/UI are all built procedurally in code —
   there are no hand-wired prefabs, meshes, or scene objects to go missing.

### 2. Open + build the scene
1. Unity Hub → **Open** → select this folder (`terrafirma-teleop-unity`).
2. Let packages resolve (`Packages/manifest.json`: `com.unity.webrtc`
   3.0.0-pre.7, `com.unity.inputsystem` 1.7.0, `com.unity.textmeshpro`,
   `com.unity.ugui`).
3. Menu **TerraFirma → Build Scene** — creates `Assets/Scenes/Main.unity`
   with a single `Bootstrap` GameObject and registers it in Build Settings.
   (The checked-in `Main.unity` already contains that Bootstrap object, and
   an editor hook rebuilds it if the file is missing. At Play time,
   `Bootstrap.cs` builds the whole site, fleet, cameras, HUD and networking
   in code.)
4. Press **Play** to test in-editor: fleet runs autonomously, an exception
   fires every ~25–45 s, press `1`–`4` to take control.

### 3. Build the executable
Menu **TerraFirma → Build Windows EXE** →
`Builds/TerraFirmaTeleop.exe` (Standalone Windows x86_64).

### 4. (Optional) Run the Rust server first
```bat
cd ..\terrafirma-teleop
cargo run
```
Serves `http://localhost:3000` + `ws://localhost:3000/ws`. The Unity client
fails soft if the server is absent: it logs "signaling offline" and runs as a
standalone simulation. Start the server before the client if you want the
relay/telemetry link and the shared JSONL story.

## Controls

| Input | Action |
|---|---|
| `1` / `2` / `3` / `4` | Take control of EXC-01 / DOZ-02 / LDR-03 / RLR-04 (must be in exception) |
| `W`/`A`/`S`/`D` | Drive / turn (gamepad: left stick) |
| `↑`/`↓` | Boom (excavator) / blade (dozer) / lift arms (loader) |
| `←`/`→` | Excavator arm/stick |
| `Q` / `E` | Bucket curl / dump |
| `G` | Dig (sends `DIG` command + ack flow over data channel) |
| `C` | Cycle camera: Overview → Chase → Bucket/Cab |
| `Space` (gamepad: east button / X) | **E-STOP** |
| `R` | Resume autonomy |
| `L` | Simulate link loss — heartbeat stops, watchdog E-STOPs in ~2 s, banner shows |

Safety heartbeat (mirrors the Rust server exactly): in teleop the client
sends `{"type":"heartbeat"}` every **250 ms**; **>2 s** missing →
`HeartbeatWatchdog` E-STOPs the machine, records a `heartbeat_estop` JSONL
event, and shows **"HEARTBEAT LOST — E-STOP SENT"**.

Session recording: JSON Lines to
`Application.persistentDataPath/session.jsonl` (`takeover`, `command`,
`exception`, `estop`, `heartbeat_estop`, `resume`, … with `ts_ms` +
`machine_id`) — same event-log idea as the Rust server's
`recordings/session.jsonl`. Event log only, no media recording.

## How this maps to the job description

| Job bullet | Where it lives here |
|---|---|
| "Intuitive, high-performance UIs … Unity … for remote control" | uGUI fleet overview + exception queue + HUD, all built in code (`HudController`, `FleetOverviewUI`, `ExceptionQueueUI`); 3D machine pawns + camera director |
| "Real-time visualizations … LiDAR, 3D models, geospatial" | `LidarVisualizer` (rotating point cloud coloured by distance), procedural job site with cut/fill zones + haul road (`SiteMap`), jointed 3D machines |
| "WebRTC / low-latency protocols" (preferred) | `WebRtcClient` on `com.unity.webrtc`: recvonly video transceiver + `control` data channel to the Rust SFU relay; `SignalingClient` WebSocket |
| "Networking … routing and protocols" | Signaling vs media separation, ICE/STUN config in `WebRtcClient`, heartbeat/watchdog as an application-layer safety protocol |
| "Secure, scalable backend … Docker/Kubernetes, Linux" | Backend is the Rust v2 Axum server in `../terrafirma-teleop/` (Linux, env-configured ICE/TURN, no credentials in repo); this client is the frontend half of that full-stack split |
| "Rapid prototyping and iteration" | Everything procedural — no asset pipeline; one menu item rebuilds the scene, one builds the EXE |

## File map

```
Packages/manifest.json            webrtc 3.0.0-pre.7, inputsystem, textmeshpro, ugui
ProjectSettings/ProjectVersion.txt  2022.3.42f1
Assets/Scenes/Main.unity          Minimal scene: one Bootstrap GameObject
Assets/Editor/BuildTerraFirma.cs  TerraFirma > Build Scene / Build Windows EXE
Assets/Scripts/
  Bootstrap.cs                    Builds the entire runtime scene in code
  MachineState.cs                 Status/exception enums + wire names (match Rust)
  FleetManager.cs                 Fleet of 4, autonomy, exception rotation 25-45 s
  MachinePawn.cs + Excavator/Dozer/Loader/RollerPawn.cs  Primitive-built machines
  TeleopController.cs             Input System keyboard+gamepad, E-STOP, DIG
  WebRtcClient.cs                 Peer connection, video receiver, data channel
  SignalingClient.cs              WebSocket (ClientWebSocket) JSON signaling
  HeartbeatWatchdog.cs            250 ms heartbeat, >2 s -> E-STOP (mirrors Rust)
  LidarVisualizer.cs              Simulated LiDAR point cloud (ParticleSystem)
  SiteMap.cs                      Procedural terrain/zones/road/cones
  CameraDirector.cs               Overview / Chase / Bucket-Cab
  HudController.cs + FleetOverviewUI.cs + ExceptionQueueUI.cs  uGUI in code
  SessionRecorder.cs              JSONL log to persistentDataPath
```

## Known limits / likely first-build fixes

- **Not compiled here** — first build happens on your Windows machine.
  Expect possibly: (1) `com.unity.webrtc` pre-release version resolution —
  if 3.0.0-pre.7 is unavailable in your registry, pick the nearest 2022.3-
  compatible 3.x in Package Manager; (2) builtin font name
  (`LegacyRuntime.ttf`) differences across point releases — swap to your
  TextMeshPro font if a card renders blank; (3) minor Unity WebRTC API
  surface differences (`AddTransceiver` init / `OnVideoReceived`) between
  pre.7 and stable — each is a one-line fix in `WebRtcClient.cs`.
- Video is **simulated / receiver-ready**: the peer connection, transceiver
  and `OnVideoTexture` hook are real, but no live texture appears until a
  real machine (or the v2 browser simulator via the Rust relay) publishes.
- LiDAR, telemetry and exceptions are simulated (same stance as v2).
- No auth/TLS (`ws://` localhost/LAN demo), one operator / one teleop
  session at a time — matching the Rust v2 limitations.
- Machines are kinematic primitive stand-ins: no physics digging or terrain
  deformation.
