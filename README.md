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

### URP visual presentation

The project stays on URP. Its visual assets ship locally; no asset account or
runtime download is required. Allow Unity to finish importing the new animation
module, worker FBX and soil normal map before entering Play mode.

- Machinery retains the original articulated control pivots, with cab frames,
  transparent glazing, seats, controls, engine louvres, steps, hubs and tool details.
  These are detailed procedural rigs, not imported photorealistic machine models.
- Soil uses ambientCG's CC0 Ground048 scanned color, normal and occlusion maps
  at approximately the scan's 1.4 m repeat scale.
- Each ground machine leaves independent visual grooves and dark contact patches
  while translating. Teleports do not draw connecting trails. The shared contact
  mesh recycles at 2,048 patches; reset clears impressions. These effects do not
  count as roller passes, change service terrain elevations or certify compaction.
- Workers use a CC0 Quaternius skinned humanoid with imported idle/walk/run clips,
  hard hats and reflective vest details. Work gestures remain procedural; no
  task-specific motion capture, hand/tool IK or lifting simulation is claimed.
- Directional sky/ground fill and soft sun shadows support the day/night cycle.
  Restrained bloom, tone mapping and color grading replace film grain and chromatic
  aberration. Ambient occlusion is downsampled to limit GPU cost.
- Drone/chase views smooth translation and sample ground, building and nearby
  machine envelopes for clearance. Cab/worker look remains immediate. Clearance
  is approximate, not mesh-accurate boom/prop collision detection.
- The perimeter staging yard adds an office, pallets, form-panel stacks, rebar
  bundles, pipes and barriers. Wall forms show stiffeners and rebar chairs.
  These are visual-only props, not a material delivery or access-safety system.

Asset sources and redistribution terms are in
[the visual asset license file](Assets/Resources/Visuals/License.txt).
There is no verified 60 FPS guarantee: profile the actual Game view and resolution
on the target machine before increasing visual complexity.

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
   increments. Repeat for up to 15 buildings; use the arrows to select sites
   beyond the first four. The outline is green when the
   simulator accepts the location, red when a
   placement rule fails, and amber while checking or if validation is unavailable;
   the planner displays the reason. The server checks again when you click.
   Use **WASD** or the arrow keys to pan with gradual acceleration and braking,
   scroll to zoom, and right-drag to orbit. WASD controls the unit instead while
   manually controlling one; arrows remain available in the overhead view.
   The overhead view has a passive 50%-opacity virtual-drone HUD with framing
   brackets, a center reticle, heading tape, camera height above terrain, and
   position. It disappears in unit first-person/follow views; it is not a live feed.
   Plans must fit inside the marked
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
   excavation halves before grading, then compaction, sign-off and cast-in-place walls.
   Toggle **FAST FORWARD** between 1x and 4x on the schedule to speed up the fleet
   simulation without bypassing inspections or sign-off.
   Each site has a 0.5 m-resolution terrain grid. Excavation lowers cells in
   alternating raster strips toward a -0.90 m target, leaving small surface
   irregularities. Cut soil accumulates in a visible stockpile; grading cuts
   high cells and fills low ones from that inventory. Volume is conserved in
   this simplified model (no soil swelling). A roller model records three
   passes per cell, estimating density from passes and simulated moisture.
   Pass coverage alone does not accept compaction.
   Cyan lines show the active logical tool strip; machines still work from
   fixed task anchors, not physical coverage/reach paths. Excavators stage outside
   the west/east pad edges with their tracks clear of the footprint and face inward;
   this is not a validated reach, slope-stability or edge-setback model. The dozer's moving
   blade, soil and dust are illustrative grading effects, not a physical
   simulation of soil pushed along the strip.
   The bottom-center **SENSOR OVERLAYS** panel replaces the small SIM POINTS box.
   Select a building, then choose **LiDAR-STYLE** points, **ELEVATION**, **GRADE ERROR**
   or **ROLLER PASSES**. These persistent views follow the selected site's current
   grid, including rotated plans. Elevation/points use cyan at -0.90 m design and
   amber at 0 m original grade. Grade error is green within 50 mm, yellow within
   150 mm and red beyond; roller coverage is red at zero passes and green at three.
   These are model-truth visualizations, not measured LiDAR, historical inspection
   results, or proof of density. **VIEW GRADE ERROR** selects the latest survey's
   site but shows its current terrain. Sensor footprint/sweep lines appear during scans.
   The schedule's default review area shows cut/fill volume, stockpile inventory,
   pass counts and moisture. Select a step for its inspection details.
   Each wall proceeds through worker-built formwork, a simulated formwork check,
   worker-installed reinforcement, a simulated reinforcement check, concrete
   pumping in four sections, and a 20-second demo curing timer. Failed formwork
   or reinforcement checks require that phase to be redone. The pump truck is
   released during curing, and the wall step completes only after the timer.
   The same five workers share repairs, field tests, formwork/rebar and light setup.
   A worker must travel to each of four wall sections and assemble it before the
   phase advances; no worker means no assembly progress. Repairs and field tests
   dispatch before new wall work; active wall assignments finish before reassignment.
   Wall crews can interrupt lower-priority light setup. Forms, rising rebar grids,
   assembly gestures and filling concrete are schematic visuals. The Gantt shows task
   dependencies and which machine holds each task. Click **BREAK** on a machine
   mid-task: its work is released with progress kept and reassigned to another
   capable machine (or waits if none exists, e.g. the roller). **DEGRADE**,
   **BREAK**, and **COMMS** inject a mechanical or communications fault and stop
   the affected machine. Five simulated workers automatically travel to stopped
   machines and repair them; additional faults wait for an available worker.
   Workers animate travel, repair and field testing; roller drums turn with
   travel and vibrate during autonomous compaction. The shared clock shows a
   24-real-minute day (one real second per simulated minute), including while
   the job is unstarted or complete. Machines, workers and drones pause from
   19:00 until 07:00; autonomous work resumes at 07:00. Manual control stops
   at 19:00 and must be re-armed and enabled again after 07:00. During the
   night, **SKIP TO 07:00** advances the clock to morning without moving units;
   passive concrete curing continues if the job is running. The work schedule
   and clock are simulation-only and do not enforce real safety requirements.
   The job speed setting affects work and curing, not the day/night clock.
   After START JOB,
   available workers travel to four pre-staged portable floodlight bases outside
   the field and erect their 18 m masts. Repairs and field tests may interrupt
   setup; mast progress is retained. Erected towers automatically illuminate the
   field at dusk and switch off in daylight. This abstracts tower transport,
   electrical supply, lifting and anchoring; it is not an erection procedure.
   The schematic pump boom aims toward the active pour section.
   Building-plan arrows select the preceding or following site one at a time.
   Corner cones are decorative; they do not represent physical collision boundaries.
   The manual excavator bucket shows its modeled load; the drone's gimbal follows
   its simulated tilt. Use the scroll wheel in a first-person view to zoom;
   **F2** toggles a following camera for the selected ground unit.
   Both drones use a close third-person view, 3.6 m behind and 1.1 m above the
   aircraft, rather than a first-person/gimbal camera. F1/F2 returns to overview;
   right-drag sets manual flight heading, while R/F still operates the sensor gimbal.
   The fleet header shows the latest local HTTP round-trip time and warns when
   telemetry is stale; this is not end-to-end video or machinery latency.
   Machine details also show the nearest simulated ground unit's center-to-center
   distance, not a sensor measurement or a collision-warning system.
   Workers animate running while traveling to a repair. Worker and ground-machine
   travel speeds are 20% higher than the earlier prototype; work and repair
   durations are unchanged by this speed adjustment.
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
   other machines, workers and reserved stockpile envelopes using clearance checks; a blocked machine waits and reports
   the obstruction. Work areas are reserved, so nearby tasks may run sequentially.
   These same workers also serve as field technicians, carrying a cyan test kit;
   repair dispatch gets priority when an idle worker is available. Workers return
   to staging after repair or sampling. Machine details show the assigned
   worker, repair progress and any blocked route.
9. **DR-1 TOPO SURVEY** carries a simulated LiDAR/RGB payload and only takes
   excavation/topographic checks. **DR-2 GRADE CHECK** carries a simulated RGB
   gimbal and RTK antenna and only takes precision-grade checks. Their queues,
   flights, manual takeover and handback are independent, but only one unit can
   be manually controlled at a time. Neither payload certifies subsurface density,
   moisture, reinforcement, or concrete strength. These are terrain-derived
   simulated readings, not real sensor pipelines. Surface reviews use actual terrain cells with
   bounded simulated noise, plus five virtual RTK-rover checkpoints with separate
   noise. The rover checks are evidence records, not another physically animated
   operator or a real device integration. Surface steps require complete work
   coverage, at least 95% of cells in tolerance, and all checkpoints passing;
   missing/non-finite measurements produce **UNKNOWN**, never a pass.
   Wall-phase checks are synthetic workflow checks, not drone observations.
10. Compaction first checks complete roller-pass coverage, then releases the
   roller and reserves the work area for a technician. An available worker walks
   to five distributed sample locations plus the weakest modeled-density cell
   (deduplicated), carrying a simulated nuclear density gauge and pausing for
   modeled density/moisture readings. In manual control, reach each marker and
   click **PLACE GAUGE**, **START READING**, then **RECORD RESULT**. Stay still;
   moving away resets an unfinished reading, and returning to auto discards it
   while keeping recorded samples. The gauge is a visual game prop: there is no
   radioactive source, real instrument operation, or actual measurement.
   The drone never certifies subsurface density. All spot tests must pass before
   compaction completes. Sample records include coordinates, technician,
   simulation time, terrain revision, dry density, percent of laboratory maximum
   dry density (MDD), moisture and verdict. Terrain changes during sampling
   invalidate the evidence; supervisor approval rechecks its revision.
   The **demo-only** profile uses MDD 2,000 kg/m3, minimum 95% MDD, optimum
   moisture 12% with +/- 2 percentage points, and three roller passes. These are
   assumptions, not universal specifications or a calibrated soil/lab result.
   A moisture failure holds rework: select the site and use **CONDITION SOIL**.
   This testing shortcut instantly sets modeled moisture to optimum, resets
   passes and requires recompaction and new spot tests; it does not simulate
   watering, mixing, drying or curing.
11. Select a step to review its latest evidence, including scrollable RTK or
   density/moisture records. The schedule shows the simulated earthwork handoff
   as **EVIDENCE REQUIRED**, **AWAITING SUPERVISOR**, or **ACCEPTED**.
   Failed terrain steps rework only unfinished/out-of-tolerance cells.
   **INJECT DEFECT** leaves a real unfinished terrain strip (or removes roller
   passes) before the next inspection; a formwork/reinforcement defect and its
   check are synthetic.
   Click a step in the schedule to see its most
   recent simulated inspection result, sample count, tolerance, mean/max error,
   machine and simulation time. The scheduler advances dependent steps only
   after a passing inspection; a failed inspection triggers rework and reinspection.
   After each site's surface reviews, roller coverage and field tests pass, select
   that site and click **APPROVE SIGN-OFF** before its walls can start. **RESET**
   resets the job and speed but keeps the plans; use **CLEAR** afterward for an
   empty field. If a plan is added after the job has completed, click **RESUME**
   to start the new work without resetting completed sites.

### Site Ops manual takeover

Select a machine, worker, or drone by clicking its world model/label or selecting
it in the fleet panel (use **WORKERS** for the worker roster). **VIEW FIRST
PERSON** watches without changing automation; **TAKE CONTROL** pauses that
unit's automation and enters its cab/worker view or close trailing drone view. Only one unit may be
controlled at once; other units continue working. Start the job first if you
want an assignment. The unit keeps its existing assignment, or an idle
controlled unit can choose a compatible ready assignment in the manual panel.
Each drone picks up only its specialized inspection queue; workers can select an unassigned
repair, field-test or formwork/rebar job. Wait for equipment and workers to clear each other's
work envelopes.

After takeover, press **G** to toggle manual inputs on or off. Right-drag
to look, **F1** switches unit-view/overview, **Space** latches a simulated
stop, and **RETURN TO AUTO** hands the unfinished work back to the scheduler.
An excavator carrying soil will travel to a clear stockpile approach and unload
before resuming its assignment. If the route is obstructed it waits and reports
the blockage; the soil remains in the bucket. This is a simplified autonomous
unload, not a physical bucket-cycle simulation. The simulation changes to 1x during takeover. Losing focus or
commands for 350 ms stops the controlled unit (the drone holds position); it
does not stop other units. Click **RE-ARM** after a stop, then press G to enable
inputs again. Inputs default to off on takeover, re-arm, focus loss and request
errors. If the owner disconnects, the stopped unit can be reclaimed after two
seconds by selecting it again. Reset clears control. These are demo controls,
not an actual machinery emergency-stop system.

Manual-panel commands queue behind any in-flight input heartbeat; normal
heartbeats do not disable **RETURN TO AUTO**, assignment buttons, or view controls.
**RE-ARM** is available only while stopped; inputs remain off after re-arming. While you own
a unit, its input responses supply fleet telemetry instead of a second concurrent
polling stream; the 350 ms command watchdog is unchanged.

Workers have a **CURRENT WORK STEP** panel with a proximity/blocking explanation
and progress bar. At the green marker, click the displayed action with inputs
enabled while stationary. Repairs require **REVIEW FAULT**, **SERVICE FAULT**
(or **SERVICE COMMS**), and **VERIFY REPAIR** in order, each with a separate
click. They are simulated workflow stages, not real repair or safety instructions.
Gauge readings also use separate buttons for each stage. Each click starts only
the displayed stage, section, sample, or tower, not the entire workflow. Toggle inputs off, move, lose focus,
or click **CANCEL STEP** to cancel; partial assembly/repair/tower progress remains,
but an interrupted sample must restart. After a step finishes, walk to the next
marker and click its button. Failed simulated assembly checks require a fresh
click for rework. Worker takeover now retains floodlight assignments, and workers
can walk outside the planning boundary to reach perimeter towers. Viewing a worker
without taking control does not allow work commands. These buttons require the
updated simulator; restarting it resets the in-memory job.

Each wall's reinforcement requires two assigned workers at separate section
markers. Work waits if either worker is missing or out of position; a manually
controlled crew member must actively work that section. Formwork still needs one
worker. After jobs, machines and workers use nearby collision-checked staging
points instead of returning to their initial positions; returning workers can be
reassigned en route. Concrete pumps remain staged near their last site. Floodlight
crews run at twice normal walking speed and then stage near the closest site.
Drones use simplified site-adjacent landing points. If no staging point is clear,
the unit waits and reports the blockage. These are simulated clearances, not
validated construction-site or flight-safety procedures.

The machine manual panel has task-action buttons: hold to curl/open an excavator
bucket, raise/lower a dozer blade, pump concrete, or scan with a drone; the roller
button toggles vibration. These operate the same simulated controls as the
keyboard/mouse and do not move or aim the unit. Continue to drive, steer and
position tools manually. Green rings mark the nearest unfinished earthwork or
drone-scan cell, or the current concrete section; excavators also show a cyan
stockpile ring and a yellow bucket-tip ring. These are guidance, not automatic
navigation. Existing tool-position, contact, clearance, movement and inspection
checks still determine whether work advances. Machine work markers require the
updated simulator.

| Unit | Manual controls and modeled work |
| --- | --- |
| All ground machines | **W/S** drive, **A/D** steer. Travel uses the simulator's simplified clearance circles and field boundary. |
| Excavator | **Q/E** boom, **R/F** stick, **Z/X** curl/uncurl bucket, **C/V** slew. Lower the yellow tip marker into the assigned terrain and curl to excavate; swing toward the green stockpile marker and uncurl above ground to dump. Bucket capacity is 1.5 m3; cutting and dumping conserve modeled volume. Empty the bucket to finish excavation. |
| Dozer | **Q/E** raises/lowers the blade. Drive over the assigned area with blade world height near the -0.90 m target shown in the panel. Only contacted cells are graded, using the modeled stockpile for fill. |
| Roller | **B** toggles vibration. Drive overlapping lanes over the assigned pad: only cells crossed by the engaged moving drum receive passes, and parking does not add passes. |
| Concrete pump | After formwork and reinforcement checks pass, take over an assigned **CP-1/CP-2** or select a ready pour. **Q/E** changes nozzle height, **R/F** reach, **Z/X** slew. With inputs enabled, aim the yellow nozzle marker at the green wall-top marker and hold left mouse outside the HUD to pump that section; repeat at the next marker until all four sections are filled. |
| Worker | **WASD** walk relative to view heading; hold **Shift** to sprint at 2x walking speed; right-drag sets facing. Reach the repair, density-test, wall-section or floodlight marker and click the current-step button while stationary. Left mouse outside the HUD remains an alternative continuous interaction except for the sequential repair and gauge buttons. For formwork/rebar, visit all four section markers in each phase; reinforcement requires two workers. Completed assembly is retained on handback. Pouring stays blocked until both simulated checks pass. |
| Drone | **WASD** fly horizontally relative to heading, **Q/E** altitude, **R/F** gimbal tilt. Right-drag sets flight heading; hold left mouse to scan at 8-16 m with the gimbal angled down. Fly over the whole assigned surface: hovering only scans a local patch. The drone does not certify concrete or reinforcement. |

Manual actions change the same terrain cells, inventories, pass counts, field
samples and task state as the rest of the simulator. The yellow marker is the
modeled tool tip, not a physics collision probe. Task dependencies, work-area
reservations and simulated inspection/sign-off gates still apply; control
handoff cannot approve a step. The drone's simulated camera coverage and virtual
RTK checks are not real photogrammetry. The manual tools, blade displacement,
soil, roller coverage, drone, worker repairs and concrete placement remain simplified
kinematics/rules, not a validated physical or safety model.

The dig is a kinematic animation with volume bookkeeping, not soil physics.
The cast-in-place wall workflow is an illustrative sequence, not an engineered
structural model. Worker travel and assembly gestures are kinematic abstractions;
materials are assumed staged, and lifting, access platforms, tying and bracing are not engineered.
the formwork and reinforcement checks are synthetic, not measured inspections.
The 20-second curing timer is an accelerated demo placeholder, not a strength
test or stripping criterion. There is no footing design, concrete delivery,
mix design, consolidation, form pressure, laboratory testing, or structural
certification. Do not use this simulation for real construction or safety decisions.
Fleet avoidance uses simplified circular horizontal envelopes and treats a
building's footprint as blocked once wall work starts. It is not real
vehicle dynamics, collision sensing, braking, or validated operating clearance;
it does not avoid terrain, pump booms, the drone, or the separate
teleoperation excavator. Tasks and quantities are templates, not an engineering
plan or reachability analysis. Unity interpolates sampled simulator positions
where clearance permits, not a continuous vehicle-physics simulation.
Machine loads and measurement noise are synthetic demo values, not real telemetry
or sensor observations. Terrain quality comes from modeled work; wall
workflow checks do not represent physical measurements.
Density and technician readings come from a simplified pass/moisture estimate,
not actual nuclear-gauge, sand-cone, oven-moisture or laboratory testing.
There is no physical subsurface/lift model or calibrated roller stiffness sensor.
Sampling locations/counts, test durations and acceptance thresholds are demo
assumptions; actual methods and frequencies depend on project specifications,
soil, applicable standards and qualified geotechnical review. Evidence is
in-memory for the current simulator session, not a persistent audit record.
An accepted handoff is a simulated earthwork gate, not foundation or building
certification.
The raster strips are logical tool coverage, not actual machine driving lanes,
bucket cycles, equipment reach or validated compaction procedures.
Large buildings use the same simplified two-zone task
templates and four pour sections per wall; the animation does not model pump
capacity, pass coverage, structural design or construction sequencing
in enough detail to validate a real project.
Worker movement, stand-off repair and isolation are abstractions using simple
clearance circles and timed simulated steps. They do not model access, lockout,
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
