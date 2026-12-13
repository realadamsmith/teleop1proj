# TerraOps

TerraOps is a **simulation-only** excavator teleoperation prototype. It is not
connected to, and must not be used to control, real machinery.

The demo pairs a Unity 6 operator console with a separate, local Python
simulation service. It demonstrates a 3D machine view, live telemetry, a
hold-to-operate control, a latched simulated emergency stop, a zone-selection and autonomous dig workflow, and a watchdog that stops simulated motion when commands stop arriving.

## Run

1. Install [Unity Hub](https://unity.com/download) and a Unity 6 Editor with
   Apple silicon support. Sign in and activate a Unity license. Unity's
   [requirements](https://docs.unity3d.com/6000.0/Documentation/Manual/system-requirements.html)
   also list Rosetta 2 as required on Apple silicon.
2. From this folder, run `python3 simulator/server.py`. The service listens
   only on `127.0.0.1:8765`; leave the terminal open.
3. In Unity Hub, add this folder as an existing project and open it with your
   installed Unity Editor. This project has been opened with Unity 6.7 LTS.
   Allow it to upgrade the project if prompted.
   The editor creates and opens the demo scene on first import. Press Play.

### Controls

Hold **Left Shift** to enable movement. Use **W/S** to drive, **A/D** to turn,
and **Q/E** to raise/lower the boom. Release Shift or leave the Unity window
to stop sending motion commands. Press **Space** or click **SIM E-STOP** to
latch the simulated stop; release Shift, then press **R** or click **RESET**
to clear it. Reset never starts motion by itself.

The console shows a disconnected state if telemetry is unavailable or stale.
The simulator expires commands after 350 ms even if the client disappears.
Restarting the Python service resets the simulation.

### Demonstration

1. Press Play and click inside the Game view. Verify the link says LINK OK.
2. Click **SELECT ZONE**, then click the ground to choose the dig site. The
   dump zone is placed 3.5 m beside it. Rings mark both; reach rings around
   the machine turn green when both zones are inside the 4-6 m reach band.
3. Hold Left Shift and drive until both zones are in reach, release Shift,
   then click **START DIG**. The machine autonomously swings, digs, dumps and
   repeats until the pile has moved to the adjacent zone, then stows.
4. Try **SIM E-STOP** or **Simulate 3 s link loss** mid-dig: autonomy pauses and
   resumes (**RESUME**) when the link and operator return.
5. Right-drag orbits the camera and the scroll wheel zooms. Press **V** for the
   cab view (right-drag to look around); the controls are unchanged.
   Press **H** to hide the side panels, **+/-** on a panel header to collapse it, and **F** to
   toggle the auto-framing camera. The dig now carves a crater and the tracks leave grooves in the soil.
6. Use **NETWORK LINK** presets (Fiber, LTE, Satellite, Congested) or the
   sliders. Latency, jitter and packet loss are applied by the console to every
   request, so commands arrive late or not at all, telemetry lags, and the
   server's 350 ms watchdog and 1 s autonomy timeout react as they would on a
   poor link. The graph shows round-trip time per sample (red bars are losses).
7. Press **T** (or **SITE OPS**) for the open-field planner. Enter a building's
   width, length (8-36 m each), and wall height (2-10 m), click **PLACE BUILDING**,
   then click the field. While placing, press **Q/E** to rotate in 15-degree
   increments. Repeat for up to four buildings. The outline is green when the
   simulator accepts the location, red when a
   placement rule fails, and amber while checking or if validation is unavailable;
   the planner displays the reason. The server checks again when you click.
   Use the arrow keys to pan, scroll to zoom, and right-drag to orbit. Plans must fit inside the marked
   180 m field, leave 16 m between footprints and 15 m from fleet staging. Wall
   work areas must also clear the staging area; large footprints may therefore
   need to be placed farther from staging and leave room for fewer buildings.
   Select a site by its **S1**-style button to see its schedule or remove it.
   You can add plans before starting or while work is running. **REMOVE** and
   **CLEAR** are available before starting or after resetting the job.
8. Click **START JOB**. The scheduler generates a task graph for each building,
   assigns available machines across sites when their work zones permit, and
   scales simplified task durations with footprint area and wall dimensions.
   New sites are scheduled automatically during an active job; available
   machines can work at different sites concurrently. Each site completes both
   excavation halves before grading, then compaction, sign-off and wall placement.
   Toggle **FAST FORWARD** between 1x and 4x on the schedule to speed up the fleet
   simulation without bypassing inspections or sign-off.
   Excavators dig the foundation halves, a dozer grades each half, a roller
   compacts the pad, then wall placers lower four walls in individual panels.
   The panels hang from simulated hoists and use Unity rigidbodies, gravity and
   collisions when released. The Gantt shows task
   dependencies and which machine holds each task. Click **BREAK** on a machine
   mid-task: its work is released with progress kept and reassigned to another
   capable machine (or waits if none exists, e.g. the roller). **DEGRADE**,
   **BREAK**, and **COMMS** inject a mechanical or communications fault and stop
   the affected machine. Five simulated workers automatically travel to stopped
   machines and repair them; additional faults wait for an available worker.
   **REPAIR** clears a fault immediately for testing. A worker may wait if its
   route is blocked. **RANDOM FAULTS** is off by default and can be toggled on
   in the schedule; reset turns it off. The fleet scheduler lives in `simulator/fleet.py`.
   Click a machine in the fleet panel for simulated position, speed, distance,
   fault, efficiency, task progress, clearance and estimated drive/work load.
   Loads are simplified estimates, not measured hydraulic pressure, torque,
   temperature, or physical sensor readings. A stale service link is marked
   **LINK STALE**; displayed readings may then be out of date.
   Finished machines drive back to staging, and compaction and walls wait until the
   pad is clear of machines and workers. Machines stow their booms for travel and route around
   other machines and workers using clearance envelopes; a blocked machine waits and reports
   the obstruction. Work areas are reserved, so nearby tasks may run sequentially.
   Workers return to staging after repair. Machine details show the assigned
   worker, repair progress and any blocked route.
9. After every step a survey drone (DR-1) flies over the work area and scans it. A
   heat-map overlay shows the simulated as-built error against design tolerance
   (green in tolerance, red out). Steps under 95% in tolerance fail and the same
   machine reworks them. **INJECT DEFECT**
   forces the next survey to fail. Click a step in the schedule to see its most
   recent simulated inspection result, sample count, tolerance, mean/max error,
   machine and simulation time. The scheduler advances dependent steps only
   after a passing inspection; a failed inspection triggers rework and reinspection.
   After each site's compaction passes, select
   that site and click **APPROVE SIGN-OFF** before its walls can start. **RESET**
   resets the job and speed but keeps the plans; use **CLEAR** afterward for an
   empty field. If a plan is added after the job has completed, click **RESUME**
   to start the new work without resetting completed sites.

The dig is a kinematic animation with volume bookkeeping, not soil physics.
Wall-panel motion is a simplified visual physics demonstration, not an engineered
lifting or structural model. The schedule and drone verdicts do not depend on
the panels' actual positions, collisions or stability; rework does not physically
reposition them. They must not be used to assess real construction safety.
Fleet avoidance uses simplified circular horizontal envelopes and treats a
building's footprint as blocked once wall placement starts. It is not real
vehicle dynamics, collision sensing, braking, or validated operating clearance;
it does not avoid terrain, suspended panels, the drone, or the separate
teleoperation excavator. Tasks and quantities are templates, not an engineering
plan or reachability analysis. Unity interpolates sampled simulator positions
where clearance permits, not a continuous vehicle-physics simulation. Fast
forward accelerates the fleet service, not Unity's wall-panel physics; the
placement animation may look less accurate at 4x.
Machine loads and inspections are synthetic demo values, not real telemetry or
sensor observations. Large buildings use the same simplified two-zone task
templates and four panels per wall; the animation does not model equipment reach,
lifting capacity, pass coverage, structural design or construction sequencing
in enough detail to validate a real project.
Worker movement, stand-off repair and isolation are abstractions using simple
clearance circles and a fixed repair timer. They do not model access, lockout,
actual repairs, pedestrian sensing, worker training or safe interaction with
equipment. They are not a real-world safety procedure or validated system.
The outage is simulated in the client, not a network benchmark. Unity
visuals use the Universal Render Pipeline (URP) with Linear color space, post-processing
and screen-space ambient occlusion; the URP asset is created automatically on first import.

## Test

Run `python3 -m unittest discover -s simulator -p 'test_*.py' -v`.

## Architecture and limitations

Unity polls `/state`, sends a fresh control snapshot to `/control`, and submits
task actions to `/task` over loopback HTTP. A monotonic-clock watchdog bounds the period for which a
command can move the simulation. The service rejects browser-origin requests
and binds to loopback, but has **no authentication, transport encryption,
operator arbitration, real sensor input, or production safety certification**.
It is a deliberately simplified simulation, not an engineering physics model,
LiDAR pipeline, video stream, or safe machinery-control system. The E-stop is
software-only and is not a substitute for an independent hardware safety
system. Do not expose this service to a network or connect it to hardware.
