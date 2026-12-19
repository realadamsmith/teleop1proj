using System;
using System.Collections;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using UnityEngine.Networking;

[Serializable]
public class FleetTool
{
    public float boom, stick, curl, slew, blade, hoist, extension, load;
    public string load_site;
}

[Serializable]
public class FleetWorkerStep
{
    public string key, label, reason, phase, category;
    public bool ready;
    public int index, count;
    public float progress, distance;
}

[Serializable]
public class FleetManual
{
    public string unit, type, task, note, target_kind;
    public bool stopped, enabled, target, worker_steps, stockpile;
    public float tool_x, tool_y, tool_z, target_x, target_y, target_z, target_radius;
    public float stockpile_x, stockpile_z, stockpile_radius;
    public FleetWorkerStep work_step;
    public FieldTest sample_preview;
}

[Serializable]
class ManualRequestData
{
    public string action, token, unit, target, work_step;
    public int seq;
    public bool enable, work, vibration, sprint;
    public float forward, strafe, turn, lift, stick, curl, slew, heading;
}

public sealed partial class SiteOps
{
    string manualToken = "", controlledUnit = "", viewUnit = "";
    bool manualPosting, manualEnabled, manualFocused = true, manualStopPending;
    bool firstPerson, chaseView, showWorkers, showManualSchedule, vibration;
    int manualSequence;
    float lastManualSend, unitLookYaw, unitLookPitch, unitFieldOfView = 75f, chaseDistance = 10f;
    Vector2 assignmentScroll;
    LineRenderer toolMarker, targetMarker, stockpileMarker;
    Renderer[] hiddenUnitRenderers;
    bool followCameraInitialized;
    string manualAction = "", workerStepKey = "";
    ManualRequestData pendingManualCommand;

    bool OwnControl => state != null && state.manual != null && !string.IsNullOrEmpty(manualToken)
        && state.manual.unit == controlledUnit;
    bool ManualCommandBusy => pendingManualCommand != null || (manualPosting && manualAction != "input");
    public bool HasUnitView => !string.IsNullOrEmpty(viewUnit);
    public bool CanPanWithWasd => !OwnControl;
    public string ControlStatus => state != null && state.manual != null
        ? state.manual.unit + (state.manual.stopped ? "  MANUAL STOP / HOVER" : "  MANUAL CONTROL (SIM)")
        : "FLEET AUTONOMOUS / SIMULATED";
    Rect ManualPanel => new Rect(16, 84, 372, 700);
    Rect MachineActionButton(int index) => new Rect(ManualPanel.x + 14 + index * 176, ManualPanel.y + 344, 172, 30);

    int HeldMachineAction()
    {
        if (!OwnControl || state.manual.type == "worker" || !manualEnabled || state.manual.stopped
            || ManualCommandBusy || !manualFocused || Time.realtimeSinceStartup - lastFleetReceived >= 0.5f
            || !Input.GetMouseButton(0)) return -1;
        var mouse = new Vector2(Input.mousePosition.x / scale, (Screen.height - Input.mousePosition.y) / scale);
        for (int i = 0; i < 2; i++)
            if (MachineActionButton(i).Contains(mouse)) return i;
        return -1;
    }

    void OnApplicationFocus(bool focused)
    {
        manualFocused = focused;
        if (!focused) SuspendManual();
    }

    void OnApplicationPause(bool paused)
    {
        if (paused) SuspendManual();
    }

    void OnDisable()
    {
        RestoreUnitRenderers();
    }

    void SuspendManual()
    {
        manualEnabled = false;
        CancelWorkerStep();
        if (pendingManualCommand != null && pendingManualCommand.action != "release")
            pendingManualCommand = null;
        if (OwnControl) manualStopPending = true;
    }

    void CancelWorkerStep()
    {
        workerStepKey = "";
    }

    void QueueManualCommand(string action, string unit = "", string target = "")
    {
        if (ManualCommandBusy) return;
        CancelWorkerStep();
        manualEnabled = false;
        pendingManualCommand = new ManualRequestData { action = action, unit = unit, target = target };
    }

    void UpdateManualControl()
    {
        if (manualFocused && Input.GetKeyDown(KeyCode.F1)) ToggleUnitView();
        if (manualFocused && HasUnitView && Input.GetKeyDown(KeyCode.F2))
        {
            if (IsDrone(viewUnit)) ToggleUnitView();
            else
            {
                chaseView = !chaseView;
                firstPerson = false;
                SetUnitRenderers();
                if (!chaseView && Cam != null) { Cam.fieldOfView = 45f; Cam.nearClipPlane = 0.2f; }
            }
        }
        if (HasUnitView && manualFocused && Input.GetMouseButton(1))
        {
            unitLookYaw += Input.GetAxis("Mouse X") * 3f;
            unitLookPitch = Mathf.Clamp(unitLookPitch - Input.GetAxis("Mouse Y") * 2f, -70f, 70f);
        }
        if (OwnControl)
        {
            if (!manualFocused || state.manual.stopped || (state.schema >= 10 && !state.work_shift)) manualEnabled = false;
            if (manualFocused && Input.GetKeyDown(KeyCode.Space)) SuspendManual();
            if (manualFocused && !state.manual.stopped && !ManualCommandBusy && Input.GetKeyDown(KeyCode.G))
            {
                manualEnabled = !manualEnabled;
                if (!manualEnabled) CancelWorkerStep();
            }
            if (manualFocused && Input.GetKeyDown(KeyCode.B)) vibration = !vibration;
            var step = state.manual.work_step;
            if (!manualFocused || state.manual.stopped || step == null || step.key != workerStepKey || !step.ready
                || Time.realtimeSinceStartup - lastFleetReceived >= 0.5f
                || ManualAxis(KeyCode.W, KeyCode.S) != 0 || ManualAxis(KeyCode.D, KeyCode.A) != 0
                || !manualEnabled)
                CancelWorkerStep();
        }
        else CancelWorkerStep();
        if (manualPosting) return;
        if (manualStopPending && OwnControl)
        {
            manualStopPending = false;
            StartCoroutine(ManualRequest("stop"));
        }
        else if (pendingManualCommand != null)
        {
            if (pendingManualCommand.action == "rearm" && OwnControl && state.manual.enabled)
            {
                StartCoroutine(ManualRequest("input"));
                return;
            }
            var command = pendingManualCommand;
            pendingManualCommand = null;
            StartCoroutine(ManualRequest(command.action, command.unit, command.target));
        }
        else if (OwnControl && Time.realtimeSinceStartup - lastManualSend >= 0.08f)
            StartCoroutine(ManualRequest("input"));
    }

    float ManualAxis(KeyCode positive, KeyCode negative)
    {
        return (Input.GetKey(positive) ? 1f : 0f) - (Input.GetKey(negative) ? 1f : 0f);
    }

    IEnumerator ManualRequest(string action, string unit = "", string target = "")
    {
        if (manualPosting) yield break;
        bool carriedSoil = action == "release" && state != null && state.manual != null
            && state.machines != null && Array.Exists(state.machines,
                m => m.id == state.manual.unit && m.tool != null && m.tool.load > 0.00000001f);
        manualPosting = true;
        manualAction = action;
        lastManualSend = Time.realtimeSinceStartup;
        var data = new ManualRequestData { action = action, token = manualToken, unit = unit, target = target };
        if (action == "input")
        {
            bool enabled = manualFocused && manualEnabled && !manualStopPending && !ManualCommandBusy
                && !state.manual.stopped
                && Time.realtimeSinceStartup - lastFleetReceived < 0.5f;
            bool walker = state.manual.type == "worker" || state.manual.type == "drone";
            bool overHud = OverHud(new Vector2(Input.mousePosition.x / scale, (Screen.height - Input.mousePosition.y) / scale));
            data.seq = ++manualSequence;
            data.enable = enabled;
            data.heading = Mathf.Repeat(unitLookYaw, 360f);
            data.vibration = enabled && vibration;
            data.sprint = enabled && state.manual.type == "worker"
                && (Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift));
            if (enabled)
            {
                data.forward = ManualAxis(KeyCode.W, KeyCode.S);
                data.strafe = walker ? ManualAxis(KeyCode.D, KeyCode.A) : 0;
                data.turn = walker ? 0 : ManualAxis(KeyCode.D, KeyCode.A);
                data.lift = ManualAxis(KeyCode.Q, KeyCode.E);
                data.stick = ManualAxis(KeyCode.R, KeyCode.F);
                data.curl = ManualAxis(KeyCode.Z, KeyCode.X);
                data.slew = state.manual.type == "concrete_pump" ? ManualAxis(KeyCode.Z, KeyCode.X)
                    : ManualAxis(KeyCode.C, KeyCode.V);
                data.work = Input.GetMouseButton(0) && !overHud;
                int actionButton = HeldMachineAction();
                if (state.manual.type == "excavator" && actionButton >= 0)
                    data.curl = actionButton == 0 ? 1 : -1;
                else if (state.manual.type == "dozer" && actionButton >= 0)
                    data.lift = actionButton == 0 ? 1 : -1;
                else if ((state.manual.type == "concrete_pump" || state.manual.type == "drone") && actionButton == 0)
                    data.work = true;
                if (state.manual.type == "worker" && !string.IsNullOrEmpty(workerStepKey))
                {
                    data.work = true;
                    data.work_step = workerStepKey;
                }
            }
        }
        using (var request = new UnityWebRequest(Endpoint + "/fleet/manual", "POST"))
        {
            request.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(JsonUtility.ToJson(data)));
            request.downloadHandler = new DownloadHandlerBuffer();
            request.SetRequestHeader("Content-Type", "application/json");
            request.timeout = 1;
            yield return request.SendWebRequest();
            try
            {
                if (request.result != UnityWebRequest.Result.Success)
                {
                    var error = request.responseCode == 400
                        ? JsonUtility.FromJson<SiteError>(request.downloadHandler.text) : null;
                    message = "Manual control: " + (error != null && !string.IsNullOrEmpty(error.error) ? error.error : request.error);
                    manualEnabled = false;
                    CancelWorkerStep();
                    if (error != null && error.error != null && error.error.Contains("ownership"))
                    {
                        manualToken = "";
                        controlledUnit = "";
                        pendingManualCommand = null;
                    }
                }
                else
                {
                    var next = JsonUtility.FromJson<FleetState>(request.downloadHandler.text);
                    if (action == "take")
                    {
                        if (next == null || string.IsNullOrEmpty(next.control_token))
                            throw new ArgumentException("Missing takeover ownership token");
                        manualToken = next.control_token;
                        controlledUnit = unit;
                        manualSequence = 0;
                        manualEnabled = false;
                        manualStopPending = false;
                        vibration = false;
                        pickingSite = false;
                        showManualSchedule = false;
                    }
                    ApplyIncoming(next);
                    fleetRoundTripMs = (Time.realtimeSinceStartup - lastManualSend) * 1000f;
                    if (action == "take")
                    {
                        StartUnitView(unit);
                        message = "Manual takeover: press G to enable controls.";
                    }
                    else if (action == "release")
                    {
                        manualToken = "";
                        controlledUnit = "";
                        message = carriedSoil ? "Returned to auto. Soil unloads before work resumes."
                            : "Returned to autonomous scheduling.";
                    }
                    else if (action != "input") message = "Manual command: " + action;
                    else if (!string.IsNullOrEmpty(message) && message.StartsWith("Manual control: ", StringComparison.Ordinal))
                        message = state.manual != null && state.manual.stopped
                            ? "Manual link restored; RE-ARM, then press G." : "Manual link restored; press G.";
                }
            }
            catch (ArgumentException error)
            {
                message = "Invalid manual-control response: " + error.Message;
                manualEnabled = false;
            }
        }
        manualPosting = false;
        manualAction = "";
    }

    Transform UnitRoot(string id)
    {
        DroneVisual drone;
        if (droneVisuals.TryGetValue(id, out drone)) return drone.Root;
        Visual visual;
        return visuals.TryGetValue(id, out visual) || workerVisuals.TryGetValue(id, out visual) ? visual.Root : null;
    }

    static bool IsDrone(string id) { return id == "DR-1" || id == "DR-2"; }

    void StartUnitView(string id)
    {
        RestoreUnitRenderers();
        viewUnit = id;
        firstPerson = true;
        followCameraInitialized = false;
        chaseView = false;
        unitFieldOfView = 75f;
        var root = UnitRoot(id);
        unitLookYaw = root != null ? root.eulerAngles.y : 0;
        unitLookPitch = 0;
        if (!id.StartsWith("HW-", StringComparison.Ordinal) && !IsDrone(id)) unitLookYaw = 0;
        SetUnitRenderers();
    }

    public void ToggleUnitView()
    {
        if (!HasUnitView) return;
        firstPerson = !firstPerson;
        followCameraInitialized = false;
        chaseView = false;
        SetUnitRenderers();
        if (!firstPerson && Cam != null)
        {
            Cam.fieldOfView = 45;
            Cam.nearClipPlane = 0.2f;
        }
    }

    void ExitUnitView()
    {
        RestoreUnitRenderers();
        viewUnit = "";
        firstPerson = false;
        chaseView = false;
        if (Cam != null)
        {
            Cam.fieldOfView = 45;
            Cam.nearClipPlane = 0.2f;
        }
    }

    void RestoreUnitRenderers()
    {
        if (hiddenUnitRenderers == null) return;
        foreach (var renderer in hiddenUnitRenderers) if (renderer != null) renderer.enabled = true;
        hiddenUnitRenderers = null;
    }

    void SetUnitRenderers()
    {
        RestoreUnitRenderers();
        if (!firstPerson || !viewUnit.StartsWith("HW-", StringComparison.Ordinal)) return;
        var root = UnitRoot(viewUnit);
        if (root == null) return;
        Visual worker;
        var gauge = workerVisuals.TryGetValue(viewUnit, out worker) ? worker.TestKit : null;
        hiddenUnitRenderers = Array.FindAll(root.GetComponentsInChildren<Renderer>(),
            renderer => gauge == null || !renderer.transform.IsChildOf(gauge));
        foreach (var renderer in hiddenUnitRenderers) renderer.enabled = false;
    }

    public bool UpdateUnitCamera()
    {
        if ((!firstPerson && !chaseView) || !HasUnitView || state == null || Cam == null) return false;
        var root = UnitRoot(viewUnit);
        if (root == null) { ExitUnitView(); return false; }
        var mouse = new Vector2(Input.mousePosition.x / scale, (Screen.height - Input.mousePosition.y) / scale);
        if (IsDrone(viewUnit))
        {
            float heading = OwnControl && controlledUnit == viewUnit ? unitLookYaw : root.eulerAngles.y;
            var facing = Quaternion.Euler(0f, heading, 0f);
            var target = root.position + facing * new Vector3(0f, 0.25f, 2f);
            var positionBehind = root.position + facing * new Vector3(0f, 1.1f, -3.6f);
            PlaceFollowCamera(target, positionBehind, 65f);
            return true;
        }
        if (chaseView)
        {
            if (!OverHud(mouse) && Input.mouseScrollDelta.y != 0f)
                chaseDistance = Mathf.Clamp(chaseDistance - Input.mouseScrollDelta.y, 5f, 25f);
            float yaw = unitLookYaw + (viewUnit.StartsWith("HW-", StringComparison.Ordinal)
                ? 0f : root.eulerAngles.y);
            var chaseRotation = Quaternion.Euler(Mathf.Clamp(25f + unitLookPitch, 8f, 70f), yaw, 0f);
            var target = root.position + Vector3.up * 1.2f;
            PlaceFollowCamera(target, target - chaseRotation * Vector3.forward * chaseDistance, 50f);
            return true;
        }
        Vector3 position;
        Quaternion rotation;
        if (viewUnit.StartsWith("HW-", StringComparison.Ordinal))
        {
            position = root.position + Vector3.up * 1.64f;
            rotation = Quaternion.Euler(unitLookPitch, unitLookYaw, 0);
        }
        else
        {
            Visual visual;
            if (!visuals.TryGetValue(viewUnit, out visual)) return false;
            var mount = visual.Swing != null ? visual.Swing : root;
            var offset = visual.Type == "excavator" ? new Vector3(-0.72f, 1.15f, -0.05f)
                : visual.Type == "concrete_pump" ? new Vector3(-0.4f, 1.95f, 1.5f) : new Vector3(0, 2.12f, -0.35f);
            position = mount.TransformPoint(offset);
            rotation = mount.rotation * Quaternion.Euler(unitLookPitch, unitLookYaw, 0);
        }
        if (!OverHud(mouse) && Input.mouseScrollDelta.y != 0f)
            unitFieldOfView = Mathf.Clamp(unitFieldOfView - Input.mouseScrollDelta.y * 5f, 35f, 90f);
        Cam.fieldOfView = unitFieldOfView;
        Cam.nearClipPlane = 0.05f;
        Cam.transform.SetPositionAndRotation(position, rotation);
        return true;
    }

    float CameraSurface(Vector3 point)
    {
        float height = Ground != null ? Ground.HeightAt(point) : 0f;
        foreach (var site in state.sites)
        {
            var local = Unrotate(site, new Vector2(point.x, point.z));
            if (Mathf.Abs(local.x - site.x) > site.width / 2f + 0.35f
                || Mathf.Abs(local.y - site.z) > site.length / 2f + 0.35f) continue;
            if (Array.Exists(state.tasks, task => task.site == site.id && task.kind == "wall" && task.progress > 0f))
                height = Mathf.Max(height, site.height);
        }
        foreach (var machine in state.machines)
        {
            if (machine.id == viewUnit) continue;
            if (Vector2.Distance(new Vector2(point.x, point.z), new Vector2(machine.x, machine.z)) < 1.8f)
                height = Mathf.Max(height, machine.y + 3f);
        }
        return height;
    }

    void PlaceFollowCamera(Vector3 target, Vector3 desired, float fieldOfView)
    {
        // Most scene props intentionally have no physics colliders.
        // Sample the modeled terrain/building envelopes instead of relying on raycasts.
        for (int i = 1; i <= 12; i++)
        {
            float fraction = i / 12f;
            var point = Vector3.Lerp(target, desired, fraction);
            float clearance = CameraSurface(point) + 0.45f;
            if (point.y < clearance) desired.y += (clearance - point.y) / fraction;
        }
        float blend = 1f - Mathf.Exp(-10f * Time.unscaledDeltaTime);
        var position = followCameraInitialized ? Vector3.Lerp(Cam.transform.position, desired, blend) : desired;
        position.y = Mathf.Max(position.y, CameraSurface(position) + 0.45f);
        var rotation = Quaternion.LookRotation(target - position);
        Cam.transform.SetPositionAndRotation(position, rotation);
        Cam.fieldOfView = followCameraInitialized ? Mathf.Lerp(Cam.fieldOfView, fieldOfView, blend) : fieldOfView;
        Cam.nearClipPlane = 0.1f;
        followCameraInitialized = true;
    }

    void UpdateUnitPicking()
    {
        if (!manualFocused || OwnControl || pickingSite || Cam == null || !Input.GetMouseButtonDown(0)) return;
        var mouse = new Vector2(Input.mousePosition.x / scale, (Screen.height - Input.mousePosition.y) / scale);
        if (OverHud(mouse) || mouse.y < 75) return;
        var ray = Cam.ScreenPointToRay(Input.mousePosition);
        string closest = "";
        float distance = float.PositiveInfinity;
        var units = new List<string>(visuals.Keys);
        units.AddRange(workerVisuals.Keys);
        units.AddRange(droneVisuals.Keys);
        foreach (var id in units)
        {
            if (firstPerson && id == viewUnit) continue;
            var root = UnitRoot(id);
            if (root == null || !root.gameObject.activeInHierarchy) continue;
            foreach (var renderer in root.GetComponentsInChildren<Renderer>())
            {
                float hit;
                if (renderer.enabled && renderer.bounds.IntersectRay(ray, out hit) && hit < distance)
                {
                    closest = id;
                    distance = hit;
                }
            }
        }
        if (closest != "") selectedMachine = closest;
    }

    void DrawTakeoverButtons(Rect r, Color amber)
    {
        GUI.enabled = true;
        if (GUI.Button(new Rect(r.x + 14, r.yMax - 32, 164, 26), IsDrone(selectedMachine) ? "VIEW BEHIND DRONE" : "VIEW FIRST PERSON", button))
            StartUnitView(selectedMachine);
        GUI.enabled = !ManualCommandBusy && !OwnControl && state.schema >= 5
            && (state.manual == null || (state.manual.stopped && state.manual.unit == selectedMachine));
        if (GUI.Button(new Rect(r.x + 188, r.yMax - 32, 174, 26), "TAKE CONTROL", button))
            QueueManualCommand("take", selectedMachine);
        GUI.enabled = true;
        if (!string.IsNullOrEmpty(message))
            Text(new Rect(r.x + 14, r.yMax - 78, 350, 20), message, amber, false, TextAnchor.UpperLeft, 10);
        if (state.schema < 5)
            Text(new Rect(r.x + 14, r.yMax - 55, 350, 20), "Restart simulator for manual control (schema 5).", amber, false, TextAnchor.UpperLeft, 10);
        else if (state.manual != null && state.manual.unit != selectedMachine)
            Text(new Rect(r.x + 14, r.yMax - 55, 350, 20), state.manual.unit + " is under manual control.", amber, false, TextAnchor.UpperLeft, 10);
    }

    void DrawWorkerRoster(Rect r, Color muted)
    {
        if (GUI.Button(new Rect(r.x + 14, r.y + 38, 180, 26), "< BACK TO MACHINES", button)) showWorkers = false;
        if (state.workers == null) return;
        float y = r.y + 80;
        foreach (var worker in state.workers)
        {
            if (GUI.Button(new Rect(r.x + 14, y, 348, 28), worker.id + "  " + worker.state.ToUpper(), selectButton))
                selectedMachine = worker.id;
            Text(new Rect(r.x + 14, y + 30, 348, 20),
                !string.IsNullOrEmpty(worker.test_task) ? TaskName(worker.test_task)
                : !string.IsNullOrEmpty(worker.machine) ? "Repair " + worker.machine
                : !string.IsNullOrEmpty(worker.crew_task) ? "Formwork / rebar: " + TaskName(worker.crew_task)
                : !string.IsNullOrEmpty(worker.light) ? "Erecting floodlight " + worker.light : "Available / returning",
                muted, false, TextAnchor.UpperLeft, 11);
            y += 68;
        }
    }

    void DrawOtherUnitDetails(Rect r, Color muted, Color amber)
    {
        if (GUI.Button(new Rect(r.x + 14, r.y + 38, 170, 26), "< BACK TO FLEET", button))
        {
            selectedMachine = "";
            return;
        }
        string detail;
        if (IsDrone(selectedMachine))
        {
            var drone = Array.Find(state.drones, item => item.id == selectedMachine);
            if (drone == null) { Text(new Rect(r.x + 14, r.y + 80, 340, 24), "Drone unavailable; restart service.", amber); return; }
            detail = drone.id + " " + drone.role + "\n\n" + drone.sensors + "\nOnly checks: " + drone.inspection_kind
                + "\n\nState: " + drone.state + "\nAltitude: " + drone.alt.ToString("0.0")
                + (string.IsNullOrEmpty(drone.blocked_by) ? "" : "\n" + drone.blocked_by)
                + " m\nAssignment: " + TaskName(drone.task) + "\nCoverage: " + (drone.scan * 100).ToString("0")
                + "%\n\nManual scans: 8-16 m, downward gimbal.\nView follows right behind the drone.\nNo subsurface/density/strength certification.";
        }
        else
        {
            var worker = state.workers == null ? null : Array.Find(state.workers, w => w.id == selectedMachine);
            if (worker == null) { Text(new Rect(r.x + 14, r.y + 80, 340, 24), "Worker unavailable", amber); return; }
            detail = worker.id + " FIELD WORKER\n\nState: " + worker.state + "\nRepair: " + worker.machine
                + "\nRepair progress: " + (worker.repair * 100).ToString("0") + "%\nField tests: " + TaskName(worker.test_task)
                + "\nLight tower: " + worker.light
                + "\nFormwork / rebar: " + TaskName(worker.crew_task)
                + "\nPosition: " + worker.x.ToString("0.0") + ", " + worker.z.ToString("0.0")
                + "\n\nWalk to the highlighted work target.\nEnable controls and use the step button.";
        }
        Text(new Rect(r.x + 14, r.y + 80, 348, 300), detail, muted, false, TextAnchor.UpperLeft, 12);
    }

    void DrawManualPanel(Color panel, Color muted, Color amber)
    {
        var r = ManualPanel;
        Fill(r, panel);
        var manual = state.manual;
        Text(new Rect(r.x + 14, r.y + 10, 348, 24), manual.unit + "  MANUAL / SIMULATION", null, true);
        if (Time.realtimeSinceStartup - lastFleetReceived > 2f)
            Text(new Rect(r.x + 190, r.y + 10, 172, 24), "LINK STALE", amber, true, TextAnchor.UpperRight, 11);
        Text(new Rect(r.x + 14, r.y + 38, 348, 42), state.schema >= 10 && !state.work_shift
            ? "OFF SHIFT: WORK PAUSED UNTIL 07:00."
            : manual.stopped ? "STOPPED / HOVERING\nRE-ARM, then press G."
            : manualEnabled ? "CONTROLS ON: G toggles off; Space stops."
            : "CONTROLS OFF: press G to enable.", amber, true, TextAnchor.UpperLeft, 11);
        GUI.enabled = !ManualCommandBusy;
        if (GUI.Button(new Rect(r.x + 14, r.y + 86, 164, 28), "RETURN TO AUTO", button))
            QueueManualCommand("release");
        GUI.enabled = !ManualCommandBusy && manual.stopped && (state.schema < 10 || state.work_shift);
        if (GUI.Button(new Rect(r.x + 188, r.y + 86, 174, 28), "RE-ARM", button))
            QueueManualCommand("rearm");
        GUI.enabled = true;
        if (GUI.Button(new Rect(r.x + 14, r.y + 122, 164, 26), firstPerson ? "OVERVIEW (F1)"
            : manual.type == "drone" ? "FOLLOW DRONE (F1)" : "FIRST PERSON (F1)", button))
            ToggleUnitView();
        if (GUI.Button(new Rect(r.x + 188, r.y + 122, 174, 26), showManualSchedule ? "HIDE SCHEDULE" : "SHOW SCHEDULE", button))
            showManualSchedule = !showManualSchedule;
        string controls = "W/S drive; A/D steer; right-drag look\n";
        switch (manual.type)
        {
            case "excavator": controls += "Q/E boom; R/F stick; Z/X bucket; C/V slew\nCurl in ground to dig; uncurl above stockpile."; break;
            case "dozer": controls += "Q/E blade height\nDrive with blade at target elevation to grade."; break;
            case "roller": controls += "B vibration: " + (vibration ? "ON" : "OFF") + "\nDrive overlapping lanes; parking adds no passes."; break;
            case "concrete_pump": controls += "Q/E nozzle height; R/F reach; Z/X slew\nAim at green marker; hold left mouse to pump."; break;
            case "worker": controls = "WASD walk; Shift sprint; right-drag sets facing\nReach the marker; click a step to work.\nEach click starts only one section / sample / job."; break;
            case "drone": controls = "WASD fly; Q/E altitude; right-drag sets heading\nR/F gimbal tilt; hold left mouse to scan\nScan at 8-16 m with gimbal tilted down."; break;
        }
        Text(new Rect(r.x + 14, r.y + 160, 348, 68), controls, muted, false, TextAnchor.UpperLeft, 11);
        Text(new Rect(r.x + 14, r.y + 232, 348, 38), "Task: " + (string.IsNullOrEmpty(manual.task) ? "none / drive freely" : TaskName(manual.task))
            + "\n" + manual.note, amber, false, TextAnchor.UpperLeft, 10);
        var machine = Array.Find(state.machines, m => m.id == manual.unit);
        string tool = machine == null || machine.tool == null ? "" : manual.type == "excavator"
            ? "Bucket " + machine.tool.load.ToString("0.00") + "/1.50 m3; tip Y " + manual.tool_y.ToString("0.00") + " m"
            : manual.type == "dozer" ? "Blade world Y " + manual.tool_y.ToString("0.00") + " m; target -0.90 m"
            : manual.type == "concrete_pump" ? "Nozzle Y " + manual.tool_y.ToString("0.00")
                + " m; target " + manual.target_y.ToString("0.00") + " m" : "Vibration / coverage tracked by drum travel";
        if (manual.type == "drone")
        {
            var drone = Array.Find(state.drones, item => item.id == manual.unit);
            tool = drone == null ? "Drone telemetry unavailable" : "Altitude " + drone.alt.ToString("0.0")
                + " m; gimbal " + drone.gimbal.ToString("0") + " deg; " + drone.inspection_kind + " only";
        }
        Text(new Rect(r.x + 14, r.y + 276, 348, 20), tool, muted, false, TextAnchor.UpperLeft, 10);
        float extra = 140;
        if (manual.type == "worker") DrawWorkerStep(new Rect(r.x + 14, r.y + 302, 348, 134), manual, muted, amber);
        else DrawMachineActions(new Rect(r.x + 14, r.y + 302, 348, 134), manual, muted, amber);
        Text(new Rect(r.x + 14, r.y + 302 + extra, 348, 20), "AVAILABLE ASSIGNMENTS", muted, true, TextAnchor.UpperLeft, 11);
        DrawManualAssignments(new Rect(r.x + 14, r.y + 326 + extra, 350, 155), manual);
        Text(new Rect(r.x + 14, r.y + 490 + extra, 348, 32), manual.type == "drone"
            ? "F1/F2 follow/overview; camera stays behind the drone.\nManual control uses 1x and a 350 ms command watchdog."
            : "F1 first-person/overview; F2 chase view; scroll zooms.\nManual control uses 1x and a 350 ms command watchdog.", muted, false, TextAnchor.UpperLeft, 10);
        Text(new Rect(r.x + 14, r.y + 526 + extra, 348, 28), state.schema < 12
            ? "Restart simulator for repair steps and auto handback.\nRestarting resets the current job."
            : message, amber, false, TextAnchor.UpperLeft, 10);
    }

    void DrawMachineActions(Rect r, FleetManual manual, Color muted, Color amber)
    {
        Text(new Rect(r.x, r.y, r.width, 20), "MANUAL TASK ACTIONS", muted, true, TextAnchor.UpperLeft, 11);
        string first = "", second = "", hint = "";
        switch (manual.type)
        {
            case "excavator":
                first = "HOLD TO DIG / CURL"; second = "HOLD TO DUMP / OPEN";
                hint = "Green: unfinished cut. Cyan: stockpile.\nPosition bucket; raise and aim before dumping.";
                break;
            case "dozer":
                first = "HOLD BLADE UP"; second = "HOLD BLADE DOWN";
                hint = "Green: unfinished grade. Drive with blade\nat target height; only moving contact grades.";
                break;
            case "roller":
                first = vibration ? "VIBRATION: ON" : "VIBRATION: OFF";
                hint = "Green: unfinished passes. Toggle vibration;\ndrive overlapping lanes to compact.";
                break;
            case "concrete_pump":
                first = "HOLD TO PUMP";
                hint = "Green: current wall section. Aim nozzle\nat marker and wall-top height before pumping.";
                break;
            case "drone":
                first = "HOLD TO SCAN";
                hint = "Green: nearest unscanned surface. Fly at\n8-16 m, gimbal down; cover the entire area.";
                break;
        }
        bool fresh = Time.realtimeSinceStartup - lastFleetReceived < 0.5f;
        GUI.enabled = manualEnabled && !manual.stopped && !ManualCommandBusy && manualFocused && fresh;
        if (manual.type == "roller")
        {
            if (GUI.Button(MachineActionButton(0), first, button)) vibration = !vibration;
        }
        else if (!string.IsNullOrEmpty(first)) GUI.RepeatButton(MachineActionButton(0), first, button);
        if (!string.IsNullOrEmpty(second)) GUI.RepeatButton(MachineActionButton(1), second, button);
        GUI.enabled = true;
        Text(new Rect(r.x, r.y + 79, r.width, 48), manual.stopped ? "RE-ARM, then press G to operate."
            : !fresh ? "Waiting for fresh manual-control telemetry."
            : !manualEnabled ? "Press G to enable manual controls."
            : hint, amber, false, TextAnchor.UpperLeft, 10);
    }

    void DrawWorkerStep(Rect r, FleetManual manual, Color muted, Color amber)
    {
        Text(new Rect(r.x, r.y, r.width, 20), "CURRENT WORK STEP", muted, true, TextAnchor.UpperLeft, 11);
        var step = manual.work_step;
        if (step == null || string.IsNullOrEmpty(step.key))
        {
            Text(new Rect(r.x, r.y + 24, r.width, 64), manual.worker_steps
                ? "No current worker assignment.\nChoose ready work below, or return to auto."
                : "Restart the simulator to enable worker step buttons.\nRestarting resets the current job.", amber, false, TextAnchor.UpperLeft, 10);
            return;
        }
        bool sample = !string.IsNullOrEmpty(step.phase);
        bool repair = step.category == "repair";
        string title = step.label + (step.count > 1 ? " " + step.index + "/" + step.count : "");
        string heading = sample ? "GAUGE " + (step.phase == "setup" ? "1/3" : step.phase == "reading" ? "2/3" : "3/3")
            + "  SAMPLE " + step.index + "/" + step.count : repair ? "REPAIR " + step.index + "/" + step.count + " - " + step.label : title;
        Text(new Rect(r.x, r.y + 22, r.width, 20), heading + " - " + (step.progress * 100).ToString("0") + "%", null, true, TextAnchor.UpperLeft, 11);
        Fill(new Rect(r.x, r.y + 46, r.width, 6), new Color(0.2f, 0.25f, 0.27f));
        Fill(new Rect(r.x, r.y + 46, r.width * Mathf.Clamp01(step.progress), 6), new Color(0.45f, 0.95f, 0.55f));
        bool armed = workerStepKey == step.key;
        bool moving = ManualAxis(KeyCode.W, KeyCode.S) != 0 || ManualAxis(KeyCode.D, KeyCode.A) != 0;
        bool fresh = Time.realtimeSinceStartup - lastFleetReceived < 0.5f;
        GUI.enabled = !ManualCommandBusy && !manual.stopped && manualEnabled && step.ready && !armed
            && fresh && !moving;
        string buttonText = sample ? (step.phase == "reading" ? "START READING" : step.label)
            : repair ? step.label : "START " + title;
        if (GUI.Button(new Rect(r.x, r.y + 62, 226, 28), armed ? "STEP ARMED" : buttonText, button))
        {
            workerStepKey = step.key;
        }
        GUI.enabled = armed;
        if (GUI.Button(new Rect(r.x + 234, r.y + 62, 114, 28), "CANCEL STEP", button)) CancelWorkerStep();
        GUI.enabled = true;
        Text(new Rect(r.x, r.y + 98, r.width, 36), manual.stopped ? "RE-ARM, then press G to work."
            : !fresh ? "Waiting for fresh manual-control telemetry."
            : !manualEnabled ? "Press G to enable controls before starting."
            : moving ? "Stop walking before arming a work step."
            : !step.ready ? step.reason
            : sample && step.phase == "record" && manual.sample_preview != null
                && manual.sample_preview.verdict == "UNKNOWN"
                ? "SIMULATED: UNKNOWN - reading unavailable.\nClick RECORD RESULT."
            : sample && step.phase == "record" && manual.sample_preview != null
                ? "SIMULATED: " + manual.sample_preview.relative_density_pct.ToString("0.0") + "% MDD; moisture "
                    + manual.sample_preview.moisture_pct.ToString("0.0") + "%\n" + manual.sample_preview.verdict + " - click RECORD RESULT."
            : sample ? "Click each gauge step; remain stationary.\nGame only: no real device or radiation is involved."
            : repair ? "Click each simulated repair step separately.\nNot real repair or safety procedures."
            : "Stay stationary; move, press G or cancel to stop.\nFinishing this step does not start the next.", amber, false, TextAnchor.UpperLeft, 10);
    }

    void DrawManualAssignments(Rect area, FleetManual manual)
    {
        var choices = new List<KeyValuePair<string, string>>();
        if (manual.type == "worker")
        {
            foreach (var machine in state.machines)
                if (machine.fault > 0 && !Array.Exists(state.workers, w => w.machine == machine.id))
                    choices.Add(new KeyValuePair<string, string>(machine.id, "Repair " + machine.id));
            foreach (var task in state.tasks)
                if (task.status == "field_test" && !Array.Exists(state.workers, w => w.test_task == task.id))
                    choices.Add(new KeyValuePair<string, string>(task.id, "Sample " + task.name));
                else if (task.kind == "wall" && task.status == "crew"
                    && Array.FindAll(state.workers, w => w.crew_task == task.id).Length
                        < (task.phase == "reinforcement" ? 2 : 1))
                    choices.Add(new KeyValuePair<string, string>(task.id, "Assemble " + task.name));
        }
        else
            foreach (var task in state.tasks)
                if (task.status == "ready" && ((manual.type == "excavator" && task.kind == "excavate")
                    || (manual.type == "dozer" && task.kind == "grade") || (manual.type == "roller" && task.kind == "compact")
                    || (manual.type == "concrete_pump" && task.kind == "wall" && task.phase == "pour")))
                    choices.Add(new KeyValuePair<string, string>(task.id, task.name));
        assignmentScroll = GUI.BeginScrollView(area, assignmentScroll, new Rect(0, 0, 326, Mathf.Max(130, choices.Count * 28)));
        GUI.enabled = !ManualCommandBusy && !manual.stopped;
        for (int i = 0; i < choices.Count; i++)
            if (GUI.Button(new Rect(0, i * 28, 322, 25), choices[i].Value, selectButton))
                QueueManualCommand("assign", target: choices[i].Key);
        GUI.enabled = true;
        if (choices.Count == 0) Text(new Rect(0, 0, 322, 60), manual.type == "drone"
            ? "Surface inspections are selected from the queue."
            : "No unassigned ready work.\nYour current assignment is preserved on takeover.",
            null, false, TextAnchor.UpperLeft, 10);
        GUI.EndScrollView();
    }

    void ApplyManualTool(Visual visual, FleetTool tool)
    {
        float k = 1 - Mathf.Exp(-18 * Time.deltaTime);
        if (visual.Type == "excavator")
        {
            visual.Swing.localRotation = Quaternion.Slerp(visual.Swing.localRotation, Quaternion.Euler(0, tool.slew, 0), k);
            visual.Boom.localRotation = Quaternion.Slerp(visual.Boom.localRotation, Quaternion.Euler(-tool.boom, 0, 0), k);
            visual.Stick.localRotation = Quaternion.Slerp(visual.Stick.localRotation, Quaternion.Euler(tool.stick, 0, 0), k);
            visual.Bucket.localRotation = Quaternion.Slerp(visual.Bucket.localRotation, Quaternion.Euler(tool.curl, 0, 0), k);
        }
        else if (visual.Type == "dozer")
            visual.Blade.localPosition = Vector3.Lerp(visual.Blade.localPosition, new Vector3(0, tool.blade + 0.475f, 2.1f), k);
        else if (visual.Type == "concrete_pump")
        {
            visual.Boom.localRotation = Quaternion.Euler(0, tool.slew, 0);
            visual.Boom.localScale = new Vector3(1, 1, tool.extension / 3.8f);
            visual.Cable.positionCount = 0;
        }
    }

    void UpdateManualMarkers()
    {
        if (toolMarker == null)
        {
            toolMarker = MakeLine("Manual tool contact", new Color(1, 0.8f, 0.2f), 0.06f);
            targetMarker = MakeLine("Manual work target", new Color(0.3f, 1, 0.5f), 0.08f);
        }
        if (stockpileMarker == null)
            stockpileMarker = MakeLine("Manual stockpile", new Color(0.2f, 0.9f, 1f), 0.08f);
        var manual = state.manual;
        toolMarker.positionCount = targetMarker.positionCount = stockpileMarker.positionCount = 0;
        if (manual == null) return;
        if (manual.type != "worker" && manual.type != "drone")
            DrawMarker(toolMarker, manual.tool_x, manual.tool_z, manual.tool_y, 0.4f);
        if (manual.stockpile)
            DrawMarker(stockpileMarker, manual.stockpile_x, manual.stockpile_z,
                Ground == null ? 0.08f : Ground.HeightAt(new Vector3(manual.stockpile_x, 0, manual.stockpile_z)) + 0.08f,
                Mathf.Max(1, manual.stockpile_radius));
        if (manual.target)
            DrawMarker(targetMarker, manual.target_x, manual.target_z, manual.type == "concrete_pump" ? manual.target_y
                : Ground == null ? 0.05f
                : Ground.HeightAt(new Vector3(manual.target_x, 0, manual.target_z)) + 0.08f,
                Mathf.Max(0.75f, manual.target_radius));
    }

    void DrawMarker(LineRenderer line, float x, float z, float y, float radius)
    {
        line.positionCount = 25;
        for (int i = 0; i <= 24; i++)
        {
            float angle = i * Mathf.PI * 2 / 24;
            line.SetPosition(i, new Vector3(x + Mathf.Cos(angle) * radius, y, z + Mathf.Sin(angle) * radius));
        }
    }
}
