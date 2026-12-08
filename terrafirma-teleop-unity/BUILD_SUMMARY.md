# Build Summary — TerraFirma Teleop (Unity)

Authored on a Linux VM **without Unity installed**. Structural verification only.

## Verified ✅
- `Packages/manifest.json` parses as JSON; includes com.unity.webrtc 3.0.0-pre.7,
  com.unity.inputsystem 1.7.0, com.unity.textmeshpro 3.0.6, com.unity.ugui 1.0.0.
- `Packages/packages-lock.json` parses as JSON.
- `ProjectSettings/ProjectVersion.txt` = 2022.3.42f1 (2022.3 LTS line), consistent
  with EditorBuildSettings pointing at Assets/Scenes/Main.unity.
- `Assets/Scenes/Main.unity` is YAML with a Bootstrap GameObject whose
  MonoBehaviour guid matches Bootstrap.cs.meta.
- C# consistency audit: every referenced type (FleetManager, TeleopController,
  WebRtcClient, SignalingClient, HeartbeatWatchdog, all Pawns, UIs, etc.) is
  defined exactly once — no duplicate classes/enums; brace balance OK in all
  20 .cs files (19 runtime + 1 editor). Wire strings (STUCK, PERSON_DETECTED,
  OBSTACLE, LOW_CONFIDENCE, TAKEOVER/RESUME/ESTOP, heartbeat) match the Rust
  v2 server in ../terrafirma-teleop/src/lib.rs.
- File count: 53 files in the project (incl. this summary); zip mirrors it.

## NOT verified ❌
- No Unity compilation, no Play test, no Windows build — impossible on this VM
  (no Unity Editor, license, or GPU). TerraFirmaTeleop.exe is produced on the
  user's Windows 11 machine via TerraFirma > Build Windows EXE.
- Unity WebRTC / Input System API calls were written against the documented
  2022.3 / webrtc 3.0.0-pre.7 surface but not compiler-checked; README lists
  the likely one-line first-build fixes.
- No live connection to the Rust server was tested from Unity.
