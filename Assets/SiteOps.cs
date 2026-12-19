using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using UnityEngine;
using UnityEngine.Networking;

[Serializable]
public class FleetSite
{
    public string id;
    public float x, z, width, length, height, rotation;
}

[Serializable]
public class FleetTerrain
{
    public string site;
    public int cols, rows, revision;
    public float[] elevations;
    public int[] passes;
    public float stockpile_m3, cut_m3, fill_m3, moisture_pct;
}

[Serializable]
public class MachineTelemetry
{
    public float sample_time, speed_mps, distance_m, drive_load_pct, work_load_pct, clearance_radius_m, task_progress;
    public string task_status;
}

[Serializable]
public class FleetMachine
{
    public string id, type, label, status, task, blocked_by, fault_kind;
    public float x, y, z, yaw, fault, eff;
    public MachineTelemetry telemetry;
    public FleetTool tool;
}

[Serializable]
public class FleetWorker
{
    public string id, state, machine, blocked_by, test_task, light, crew_task, sample_phase;
    public float x, z, yaw, repair;
}

[Serializable]
public class FieldTest
{
    public int cell, terrain_revision;
    public float x, z, relative_density_pct, dry_density_kg_m3, moisture_pct, sample_time;
    public string technician, verdict, method;
}

[Serializable]
public class SurveyCheckpoint
{
    public float x, z, error_mm;
    public string verdict, method;
}

[Serializable]
public class AcceptanceProfile
{
    public string name;
    public float relative_density_min_pct, lab_max_dry_density_kg_m3, optimum_moisture_pct, moisture_tolerance_pct;
    public int roller_passes_min;
}

[Serializable]
public class SiteHandoff
{
    public string site, status;
    public int terrain_revision, field_tests;
    public float approved_at;
}

[Serializable]
public class FleetReview
{
    public string verdict, unit, machine, source, phase;
    public int attempt, samples, in_tolerance;
    public float sample_time, tolerance, within, mean_abs, max_abs, coverage, measurement_coverage;
    public bool defect;
    public int field_required, field_passed, terrain_revision;
    public FieldTest[] field_tests;
    public SurveyCheckpoint[] checkpoints;
}

[Serializable]
public class FleetTask
{
    public string id, site, part, name, kind, status, machine, note, phase;
    public int attempts;
    public string[] deps;
    public float x, z, duration, progress, start, end, shown, work_x, work_z, phase_progress, concrete_m3;
    public float[] poured_sections;
    public FleetReview review;
    public FleetReview[] phase_reviews;
}

[Serializable]
public class FleetDrone
{
    public string id, role, sensors, inspection_kind, state, task, blocked_by;
    public float x, z, alt, yaw, gimbal, scan, x0, z0, x1, z1;
}

[Serializable]
public class FleetLight
{
    public string id, status, worker;
    public float x, z, height, progress;
}

[Serializable]
public class FleetSurvey
{
    public int id, attempt, cols, rows, field_required, field_passed;
    public string task, site, name, unit, verdict;
    public float tolerance, within;
    public bool defect;
    public int[] cells;
}

[Serializable]
public class FleetState
{
    public bool running, complete, random_faults, work_shift;
    public string session;
    public float elapsed, clock_minutes;
    public int done, total, reassignments, revision, speed, schema, max_sites;
    public FleetSite[] sites;
    public FleetTerrain[] terrain;
    public string[] events;
    public FleetMachine[] machines;
    public FleetWorker[] workers;
    public FleetTask[] tasks;
    public FleetDrone drone;
    public FleetDrone[] drones;
    public FleetLight[] lights;
    public FleetSurvey survey;
    public AcceptanceProfile acceptance_profile;
    public SiteHandoff[] handoffs;
    public FleetManual manual;
    public string control_token;
}

[Serializable] class JobRequest { public string action, site; }
[Serializable] class SpeedRequest { public string action = "speed"; public int speed; }
[Serializable] class RandomFaultRequest { public string action = "random_faults"; public bool enabled; }
[Serializable] class MachineFaultRequest { public string machine, kind; public float severity; }
[Serializable] class SitePlanRequest { public string action, site; public float x, z, width, length, height, rotation; }
[Serializable] class SiteError { public string error; }
[Serializable] class SiteValidation { public bool valid; }

// Multi-machine construction view: fleet, building pad stages, Gantt schedule and operator fault tools.
public sealed partial class SiteOps : MonoBehaviour
{
    const string Endpoint = "http://127.0.0.1:8765";
    const float PitDepth = 0.9f;

    public bool Active { get; private set; }
    public Action<bool> OnToggled;
    public GroundPatch Ground;
    public Camera Cam;
    public bool PlanTextFocused { get; private set; }

    FleetState state;
    float lastPoll;
    string message = "";
    bool busy;

    sealed class Visual
    {
        public Transform Root, Swing, Boom, Stick, Bucket, Blade, Hazard, TestKit;
        public SiteWorker Worker;
        public Transform[] BladeArms, Treads, Drums, Wheels;
        public Transform Soil, BucketLoad;
        public ParticleSystem Dust;
        public Renderer HazardRenderer;
        public LineRenderer Cable;
        public string Type;
        public Vector3 From, To;
        public float FromYaw, ToYaw, TreadDistance, DrumRotation;
    }

    sealed class WallPanel
    {
        public Transform Root, Forms, Rebar, Concrete;
    }

    sealed class DroneVisual
    {
        public Transform Root, Gimbal;
        public readonly List<Transform> Rotors = new List<Transform>();
        public LineRenderer Footprint, Scan;
        public bool Positioned;
    }

    sealed class LightVisual
    {
        public Transform Root, Mast, Head;
        public Light Lamp;
        public Material Glow;
    }

    const int PanelsPerWall = 4;
    readonly Dictionary<string, Visual> visuals = new Dictionary<string, Visual>();
    readonly Dictionary<string, Visual> workerVisuals = new Dictionary<string, Visual>();
    readonly Dictionary<string, Transform> stages = new Dictionary<string, Transform>();
    readonly Dictionary<string, WallPanel[]> wallPanels = new Dictionary<string, WallPanel[]>();
    readonly Dictionary<string, Transform> siteRoots = new Dictionary<string, Transform>();
    readonly Dictionary<string, Transform> stockpiles = new Dictionary<string, Transform>();
    readonly Dictionary<string, LineRenderer> workStrips = new Dictionary<string, LineRenderer>();
    Transform visualRoot;
    Material wallMaterial, formMaterial, reinforcementMaterial, gradedMaterial, compactedMaterial, stakeMaterial, coneStripeMaterial;
    float lastElapsed = -1f;
    bool built;
    readonly Dictionary<string, DroneVisual> droneVisuals = new Dictionary<string, DroneVisual>();
    readonly Dictionary<string, LightVisual> lightVisuals = new Dictionary<string, LightVisual>();
    Mesh terrainPoints;
    GameObject terrainPointsObject;
    int overlayMode = 2;
    int renderedOverlayMode = -1;
    string terrainPointsSite = "";
    FleetSite terrainPointsShape;
    int terrainPointsRevision = -1;
    float motionStart, motionDuration = 0.2f, lastSnapshotTime;
    float lastFleetReceived = -100f;
    public bool HasSiteClock => state != null && state.schema >= 10;
    public float SiteClockMinutes => HasSiteClock
        ? Mathf.Repeat(state.clock_minutes + Mathf.Max(0f, Time.realtimeSinceStartup - lastFleetReceived), 1440f)
        : Mathf.Repeat(420f + Time.realtimeSinceStartup, 1440f);
    public bool SiteOnShift => SiteClockMinutes >= 420f && SiteClockMinutes < 1140f;
    public bool CanSkipMorning => Active && HasSiteClock && !SiteOnShift && !busy;
    public void SkipMorning() { if (CanSkipMorning) SendJob("morning", "Skipped to 07:00."); }
    float fleetRoundTripMs = -1f;
    bool motionReady, pickingSite;
    int sitePage;
    float planRotation;
    string selectedSite = "", selectedTask = "", selectedMachine = "", widthText = "12", lengthText = "8", heightText = "2.4";
    LineRenderer planPreview;
    Vector2 evidenceScroll;
    enum PreviewStatus { Checking, Valid, Invalid, Unavailable }
    PreviewStatus previewStatus = PreviewStatus.Checking;
    string previewKey = "", previewMessage = "";
    bool previewRequestPending;
    float lastPreviewRequest, previewCheckedAt;

    GUIStyle label, bold, button, faultButton, selectButton;
    Texture2D white;
    float scale = 1f, vw, vh;

    Rect FleetPanel => new Rect(16, 84, 372, 510);
    Rect PlanPanel => new Rect(16, FleetPanel.yMax + 8, 372, 220);
    Rect SchedulePanel => new Rect(vw - 396, 84, 380, 664);
    Rect SensorPanel => new Rect(402, vh - 194, Mathf.Max(220f, vw - 804f), 124);

    public bool OverHud(Vector2 p)
    {
        if (Active && SensorPanel.Contains(p)) return true;
        if (Active && OwnControl) return ManualPanel.Contains(p) || (showManualSchedule && SchedulePanel.Contains(p));
        return Active && (FleetPanel.Contains(p) || PlanPanel.Contains(p) || SchedulePanel.Contains(p));
    }

    public void Toggle()
    {
        Active = !Active;
        if (Active) Build();
        else
        {
            SuspendManual();
            ExitUnitView();
            pickingSite = false;
            if (Ground != null)
            {
                Ground.ClearTerrain();
                for (int i = 0; i < 8; i++) Ground.SetPad(i, new Rect(), 0f);
            }
        }
        if (visualRoot != null) visualRoot.gameObject.SetActive(Active);
        if (OnToggled != null) OnToggled(Active);
    }

    // ---------- Networking ----------

    void Update()
    {
        if (!Active) return;
        UpdateManualControl();
        // Manual input responses already contain fleet snapshots; do not contend with them by polling too.
        if (!OwnControl && !manualPosting && Time.realtimeSinceStartup - lastPoll > 0.2f)
        {
            lastPoll = Time.realtimeSinceStartup;
            StartCoroutine(Poll());
        }
        UpdateSitePicking();
        UpdateUnitPicking();
        if (state != null) ApplyState(state);
        if (Ground != null) Ground.Apply();
    }

    IEnumerator Poll()
    {
        float started = Time.realtimeSinceStartup;
        using (var request = UnityWebRequest.Get(Endpoint + "/fleet"))
        {
            request.timeout = 1;
            yield return request.SendWebRequest();
            if (request.result != UnityWebRequest.Result.Success) yield break;
            try
            {
                ApplyIncoming(JsonUtility.FromJson<FleetState>(request.downloadHandler.text));
                fleetRoundTripMs = (Time.realtimeSinceStartup - started) * 1000f;
            }
            catch (ArgumentException e) { message = "Invalid fleet data: " + e.Message; }
        }
    }

    IEnumerator Post(string path, string json, string success, bool finishPlacement = false)
    {
        busy = true;
        using (var request = new UnityWebRequest(Endpoint + path, "POST"))
        {
            request.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(json));
            request.downloadHandler = new DownloadHandlerBuffer();
            request.SetRequestHeader("Content-Type", "application/json");
            request.timeout = 1;
            yield return request.SendWebRequest();
            if (request.result == UnityWebRequest.Result.Success)
            {
                message = success;
                if (finishPlacement) { pickingSite = false; previewKey = ""; }
                try { ApplyIncoming(JsonUtility.FromJson<FleetState>(request.downloadHandler.text)); }
                catch (ArgumentException e) { message = "Invalid fleet data: " + e.Message; }
            }
            else
            {
                if (finishPlacement) previewKey = "";
                var response = request.downloadHandler.text;
                try
                {
                    var error = JsonUtility.FromJson<SiteError>(response);
                    message = error != null && !string.IsNullOrEmpty(error.error) ? error.error : request.error;
                }
                catch (ArgumentException) { message = request.error; }
            }
        }
        busy = false;
    }

    void SendJob(string action, string success)
    {
        StartCoroutine(Post("/fleet/job", JsonUtility.ToJson(new JobRequest { action = action, site = selectedSite }), success));
    }

    void SendFault(string machine, float severity, string success, string kind = "mechanical")
    {
        StartCoroutine(Post("/fleet/fault",
            JsonUtility.ToJson(new MachineFaultRequest { machine = machine, severity = severity, kind = kind }), success));
    }

    void SendPlan(SitePlanRequest plan)
    {
        StartCoroutine(Post("/fleet/plan", JsonUtility.ToJson(plan), "Plan updated.", plan.action == "add"));
    }

    IEnumerator ValidatePreview(string key, string json)
    {
        previewRequestPending = true;
        lastPreviewRequest = Time.realtimeSinceStartup;
        using (var request = new UnityWebRequest(Endpoint + "/fleet/validate-plan", "POST"))
        {
            request.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(json));
            request.downloadHandler = new DownloadHandlerBuffer();
            request.SetRequestHeader("Content-Type", "application/json");
            request.timeout = 1;
            yield return request.SendWebRequest();
            if (key == previewKey && pickingSite)
            {
                previewCheckedAt = Time.realtimeSinceStartup;
                if (request.result == UnityWebRequest.Result.Success)
                {
                    try
                    {
                        var result = JsonUtility.FromJson<SiteValidation>(request.downloadHandler.text);
                        previewStatus = result != null && result.valid ? PreviewStatus.Valid : PreviewStatus.Unavailable;
                        previewMessage = previewStatus == PreviewStatus.Valid ? "Valid placement." : "Invalid validation response.";
                    }
                    catch (ArgumentException e)
                    {
                        previewStatus = PreviewStatus.Unavailable;
                        previewMessage = "Invalid validation response: " + e.Message;
                    }
                }
                else if (request.responseCode == 400)
                {
                    try
                    {
                        var error = JsonUtility.FromJson<SiteError>(request.downloadHandler.text);
                        previewStatus = error != null && !string.IsNullOrEmpty(error.error)
                            ? PreviewStatus.Invalid : PreviewStatus.Unavailable;
                        previewMessage = previewStatus == PreviewStatus.Invalid ? error.error : "Invalid validation response.";
                    }
                    catch (ArgumentException e)
                    {
                        previewStatus = PreviewStatus.Unavailable;
                        previewMessage = "Invalid validation response: " + e.Message;
                    }
                }
                else
                {
                    previewStatus = PreviewStatus.Unavailable;
                    previewMessage = "Placement check unavailable: " + request.error;
                }
            }
        }
        previewRequestPending = false;
    }

    string PreviewKey(string json)
    {
        var key = new StringBuilder(state.session).Append(json);
        foreach (var site in state.sites) key.Append(JsonUtility.ToJson(site));
        return key.ToString();
    }

    static float Radius(FleetMachine machine)
    {
        if (machine.telemetry != null && machine.telemetry.clearance_radius_m > 0f)
            return machine.telemetry.clearance_radius_m;
        bool working = machine.status == "working" || machine.status == "waiting";
        switch (machine.type)
        {
            case "excavator": return working ? 6.9f : 2.5f;
            case "dozer": return 3.1f;
            case "roller": return 2.8f;
            case "concrete_pump": return working ? 8f : 2.6f;
            default: throw new ArgumentException("Unknown machine type: " + machine.type);
        }
    }

    static float SegmentDistance(Vector2 a, Vector2 b)
    {
        var delta = b - a;
        float u = delta.sqrMagnitude > 1e-8f ? Mathf.Clamp01(-Vector2.Dot(a, delta) / delta.sqrMagnitude) : 0f;
        return (a + delta * u).magnitude;
    }

    static bool CrossesRect(Vector2 a, Vector2 b, Rect rect)
    {
        float low = 0f, high = 1f;
        var delta = b - a;
        for (int axis = 0; axis < 2; axis++)
        {
            float origin = axis == 0 ? a.x : a.y, d = axis == 0 ? delta.x : delta.y;
            float min = axis == 0 ? rect.xMin : rect.yMin, max = axis == 0 ? rect.xMax : rect.yMax;
            if (Mathf.Abs(d) < 1e-7f)
            {
                if (origin <= min || origin >= max) return false;
                continue;
            }
            float t0 = (min - origin) / d, t1 = (max - origin) / d;
            low = Mathf.Max(low, Mathf.Min(t0, t1));
            high = Mathf.Min(high, Mathf.Max(t0, t1));
            if (low >= high) return false;
        }
        return low < high;
    }

    void ApplyIncoming(FleetState next)
    {
        if (next == null || next.machines == null || next.sites == null || next.tasks == null)
            throw new ArgumentException("Incomplete fleet snapshot");
        // JsonUtility materializes a JSON null class as an object with null fields.
        if (next.manual != null && next.manual.unit == null) next.manual = null;
        if (next.manual != null && next.manual.unit.Length == 0)
            throw new ArgumentException("Invalid manual-control unit");
        if (next.schema >= 7 && (next.drones == null || next.drones.Length != 2 || next.lights == null))
            throw new ArgumentException("Missing specialized drones or light towers");
        if (next.schema < 7)
        {
            next.drone.id = "DR-1";
            next.drone.role = "SURVEY (restart service)";
            next.drones = new[] { next.drone };
            next.lights = new FleetLight[0];
        }
        if (next.schema >= 3)
        {
            if (next.terrain == null || next.terrain.Length != next.sites.Length)
                throw new ArgumentException("Missing terrain snapshot");
            foreach (var terrain in next.terrain)
            {
                if (terrain.cols <= 0 || terrain.rows <= 0 || terrain.cols > 72 || terrain.rows > 72
                    || terrain.elevations == null || terrain.passes == null
                    || terrain.elevations.Length != terrain.cols * terrain.rows
                    || terrain.passes.Length != terrain.elevations.Length
                    || !Array.Exists(next.sites, site => site.id == terrain.site))
                    throw new ArgumentException("Invalid terrain grid");
                foreach (float elevation in terrain.elevations)
                    if (float.IsNaN(elevation) || float.IsInfinity(elevation))
                        throw new ArgumentException("Invalid terrain elevation");
            }
        }
        bool sameSession = state != null && state.session == next.session;
        if (sameSession && next.revision <= state.revision) return;
        lastFleetReceived = Time.realtimeSinceStartup;
        if (state != null && !sameSession)
        {
            EnsureSites(new FleetSite[0]);
            lastElapsed = -1f;
        }
        bool reset = !sameSession || (state != null && next.elapsed + 0.25f < state.elapsed);
        if (reset) terrainPointsRevision = -1;
        if (reset && Ground != null) Ground.ClearTerrain();
        bool safe = motionReady && !reset && state != null;
        foreach (var m in next.machines)
        {
            Visual visual;
            if (!visuals.TryGetValue(m.id, out visual)) continue;
            visual.From = visual.Root.position;
            visual.FromYaw = visual.Root.eulerAngles.y;
            visual.To = new Vector3(m.x, next.schema >= 5 ? m.y : 0f, m.z);
            visual.ToYaw = m.yaw;
        }
        if (next.workers != null)
            foreach (var worker in next.workers)
            {
                Visual visual;
                if (!workerVisuals.TryGetValue(worker.id, out visual)) continue;
                visual.From = visual.Root.position;
                visual.FromYaw = visual.Root.eulerAngles.y;
                visual.To = new Vector3(worker.x, 0f, worker.z);
                visual.ToYaw = worker.yaw;
            }
        if (safe)
        {
            for (int i = 0; i < next.machines.Length && safe; i++)
            {
                var a = next.machines[i];
                Visual av;
                if (!visuals.TryGetValue(a.id, out av)) continue;
                FleetMachine oldA = Array.Find(state.machines, m => m.id == a.id);
                float ar = Mathf.Max(Radius(a), oldA == null ? Radius(a) : Radius(oldA));
                for (int j = i + 1; j < next.machines.Length; j++)
                {
                    var b = next.machines[j];
                    Visual bv;
                    if (!visuals.TryGetValue(b.id, out bv)) continue;
                    FleetMachine oldB = Array.Find(state.machines, m => m.id == b.id);
                    float br = Mathf.Max(Radius(b), oldB == null ? Radius(b) : Radius(oldB));
                    var start = new Vector2(av.From.x - bv.From.x, av.From.z - bv.From.z);
                    var end = new Vector2(av.To.x - bv.To.x, av.To.z - bv.To.z);
                    if (SegmentDistance(start, end) + 0.001f < ar + br + 0.2f) { safe = false; break; }
                }
                float travelRadius = a.type == "excavator" ? 2.5f : a.type == "dozer" ? 3.1f
                    : a.type == "roller" ? 2.8f : 2.6f;
                foreach (var site in next.sites)
                {
                    if (next.schema >= 3)
                    {
                        var pile = Rotate(site, new Vector3(site.x + site.width / 2 + 6f, 0f, site.z + site.length / 2 + 6f));
                        float pileRadius = Mathf.Pow(site.width * site.length * 0.96f * 3f / Mathf.PI, 1f / 3f);
                        var start = new Vector2(av.From.x - pile.x, av.From.z - pile.z);
                        var end = new Vector2(av.To.x - pile.x, av.To.z - pile.z);
                        if (SegmentDistance(start, end) + 0.001f < pileRadius + travelRadius + 0.2f)
                        { safe = false; break; }
                    }
                    bool walls = Array.Exists(next.tasks, task => task.site == site.id && task.kind == "wall"
                        && (task.shown > 0f || task.status == "crew" || task.status == "assigned" || task.status == "running"));
                    if (!walls) continue;
                    float r = travelRadius + 0.2f;
                    var rect = Rect.MinMaxRect(site.x - site.width / 2 - r, site.z - site.length / 2 - r,
                        site.x + site.width / 2 + r, site.z + site.length / 2 + r);
                    var aLocal = Unrotate(site, new Vector2(av.From.x, av.From.z));
                    var bLocal = Unrotate(site, new Vector2(av.To.x, av.To.z));
                    if (CrossesRect(aLocal, bLocal, rect))
                    { safe = false; break; }
                }
            }
            if (safe && next.workers != null)
            {
                foreach (var worker in next.workers)
                {
                    Visual w;
                    if (!workerVisuals.TryGetValue(worker.id, out w)) continue;
                    foreach (var machine in next.machines)
                    {
                        Visual m;
                        if (!visuals.TryGetValue(machine.id, out m)) continue;
                        var old = Array.Find(state.machines, item => item.id == machine.id);
                        float radius = Mathf.Max(Radius(machine), old == null ? Radius(machine) : Radius(old));
                        var start = new Vector2(w.From.x - m.From.x, w.From.z - m.From.z);
                        var end = new Vector2(w.To.x - m.To.x, w.To.z - m.To.z);
                        if (SegmentDistance(start, end) + 0.001f < radius + 0.7f) { safe = false; break; }
                    }
                    if (!safe) break;
                    foreach (var other in next.workers)
                    {
                        if (other.id == worker.id) continue;
                        Visual v;
                        if (!workerVisuals.TryGetValue(other.id, out v)) continue;
                        var start = new Vector2(w.From.x - v.From.x, w.From.z - v.From.z);
                        var end = new Vector2(w.To.x - v.To.x, w.To.z - v.To.z);
                        if (SegmentDistance(start, end) + 0.001f < 1.2f) { safe = false; break; }
                    }
                    if (!safe) break;
                    foreach (var site in next.sites)
                    {
                        if (next.schema >= 3)
                        {
                            var pile = Rotate(site, new Vector3(site.x + site.width / 2 + 6f, 0f, site.z + site.length / 2 + 6f));
                            float pileRadius = Mathf.Pow(site.width * site.length * 0.96f * 3f / Mathf.PI, 1f / 3f);
                            var start = new Vector2(w.From.x - pile.x, w.From.z - pile.z);
                            var end = new Vector2(w.To.x - pile.x, w.To.z - pile.z);
                            if (SegmentDistance(start, end) + 0.001f < pileRadius + 0.7f)
                            { safe = false; break; }
                        }
                        bool walls = Array.Exists(next.tasks, task => task.site == site.id && task.kind == "wall"
                            && (task.shown > 0f || task.status == "crew" || task.status == "assigned" || task.status == "running"));
                        if (!walls) continue;
                        var rect = Rect.MinMaxRect(site.x - site.width / 2 - 0.7f, site.z - site.length / 2 - 0.7f,
                            site.x + site.width / 2 + 0.7f, site.z + site.length / 2 + 0.7f);
                        if (CrossesRect(Unrotate(site, new Vector2(w.From.x, w.From.z)),
                                        Unrotate(site, new Vector2(w.To.x, w.To.z)), rect))
                        { safe = false; break; }
                    }
                    if (!safe) break;
                }
            }
        }
        float now = Time.realtimeSinceStartup;
        motionDuration = Mathf.Clamp(now - lastSnapshotTime, 0.08f, 0.4f);
        lastSnapshotTime = now;
        motionStart = safe ? now : now - motionDuration;
        motionReady = true;
        string stateSelectedSite = selectedSite;
        if (next.sites.Length > 0 && !Array.Exists(next.sites, s => s.id == selectedSite))
            selectedSite = next.sites[next.sites.Length - 1].id;
        if (next.sites.Length == 0) selectedSite = "";
        else if (state != null && next.sites.Length > state.sites.Length)
            selectedSite = next.sites[next.sites.Length - 1].id;
        if (state == null || next.sites.Length > state.sites.Length
            || !Array.Exists(next.sites, s => s.id == stateSelectedSite))
            sitePage = Mathf.Max(0, Array.FindIndex(next.sites, s => s.id == selectedSite) / 4);
        state = next;
        if (!string.IsNullOrEmpty(controlledUnit) && (state.manual == null || state.manual.unit != controlledUnit))
        {
            manualToken = "";
            controlledUnit = "";
            pendingManualCommand = null;
            CancelWorkerStep();
            ExitUnitView();
        }
    }

    // ---------- Scene ----------

    static Transform Part(PrimitiveType type, Transform parent, Vector3 position, Vector3 size, Material material,
        Vector3? euler = null)
    {
        var go = GameObject.CreatePrimitive(type);
        UnityEngine.Object.Destroy(go.GetComponent<Collider>());
        go.transform.SetParent(parent, false);
        go.transform.localPosition = position;
        go.transform.localScale = size;
        if (euler.HasValue) go.transform.localRotation = Quaternion.Euler(euler.Value);
        go.GetComponent<Renderer>().sharedMaterial = material;
        return go.transform;
    }

    void Build()
    {
        if (built) return;
        built = true;
        visualRoot = new GameObject("Site Ops").transform;
        SiteBuilder.BuildSiteYard(visualRoot);
        var orange = SiteBuilder.Mat(new Color(0.95f, 0.45f, 0.08f), 0.1f, 0.55f);
        var steel = SiteBuilder.Mat(new Color(0.18f, 0.19f, 0.2f), 0.6f, 0.4f);
        var rubber = SiteBuilder.Mat(new Color(0.06f, 0.06f, 0.065f), 0f, 0.12f);
        var glass = SiteBuilder.Glass();
        var yellow = SiteBuilder.Mat(new Color(0.96f, 0.8f, 0.1f), 0.1f, 0.6f);
        var teal = SiteBuilder.Mat(new Color(0.1f, 0.5f, 0.6f), 0.1f, 0.6f);
        wallMaterial = SiteBuilder.Mat(new Color(0.72f, 0.72f, 0.7f), 0f, 0.2f);
        formMaterial = SiteBuilder.Mat(new Color(0.57f, 0.38f, 0.19f), 0f, 0.15f);
        reinforcementMaterial = SiteBuilder.Mat(new Color(0.3f, 0.31f, 0.3f), 0.45f, 0.4f);
        var hazard = SiteBuilder.Mat(new Color(1f, 0.2f, 0.1f), 0f, 0.8f);

        // Excavators reuse the hero rig.
        foreach (var id in new[] { "EX-1", "EX-2" })
        {
            var rig = SiteBuilder.BuildExcavator();
            rig.Root.SetParent(visualRoot, false);
            var earth = SiteBuilder.Mat(new Color(0.43f, 0.31f, 0.2f), 0f, 0.1f);
            var load = Part(PrimitiveType.Sphere, rig.Bucket, new Vector3(0f, -0.1f, 0.5f),
                new Vector3(0.75f, 0.2f, 0.7f), earth);
            load.gameObject.SetActive(false);
            var v = new Visual { Root = rig.Root, Swing = rig.Swing, Boom = rig.Boom, Stick = rig.Stick,
                Bucket = rig.Bucket, BucketLoad = load, Type = "excavator" };
            visuals[id] = v;
        }
        visuals["DZ-1"] = BuildDozer(yellow, steel, rubber, glass);
        visuals["RL-1"] = BuildRoller(orange, steel, glass);
        visuals["CP-1"] = BuildConcretePump(teal, steel, rubber, glass);
        visuals["CP-2"] = BuildConcretePump(teal, steel, rubber, glass);
        visuals["CP-1"].Cable = MakeLine("CP-1 concrete hose", new Color(0.12f, 0.12f, 0.13f), 0.12f);
        visuals["CP-2"].Cable = MakeLine("CP-2 concrete hose", new Color(0.12f, 0.12f, 0.13f), 0.12f);
        foreach (var v in visuals.Values)
        {
            var lamp = Part(PrimitiveType.Sphere, v.Root, new Vector3(0, v.Type == "excavator" ? 3.1f : 2.9f, 0),
                Vector3.one * 0.5f, hazard);
            lamp.gameObject.SetActive(false);
            v.Hazard = lamp;
            v.HazardRenderer = lamp.GetComponent<Renderer>();
        }

        BuildDrone("DR-1", steel, new Color(0.1f, 0.9f, 1f));
        BuildDrone("DR-2", steel, new Color(1f, 0.6f, 0.15f));
        BuildSurveyOverlays();
        for (int i = 1; i <= 5; i++)
        {
            workerVisuals["HW-" + i] = BuildWorker(i, orange, yellow, teal);
        }

        // Pad stages: subgrade, compaction, walls, and corner stakes.
        gradedMaterial = SiteBuilder.Mat(new Color(0.62f, 0.5f, 0.36f), 0f, 0.1f);
        compactedMaterial = SiteBuilder.Mat(new Color(0.4f, 0.37f, 0.34f), 0f, 0.3f);
        stakeMaterial = orange;
        coneStripeMaterial = SiteBuilder.Mat(new Color(0.9f, 0.9f, 0.85f), 0f, 0.2f);
        var fieldBoundary = MakeLine("Planning field boundary", new Color(0.9f, 0.75f, 0.3f, 0.6f), 0.08f);
        SetRectangle(fieldBoundary, 0f, 0f, 180f, 180f);
        planPreview = MakeLine("Building preview", new Color(0.4f, 0.9f, 1f, 0.9f), 0.12f);
    }

    Visual BuildWorker(int index, Material orange, Material yellow, Material teal)
    {
        const string path = "Visuals/Workers/Male_LongSleeve";
        var prefab = Resources.Load<GameObject>(path);
        if (prefab == null) throw new InvalidOperationException("CC0 worker model unavailable; reimport Visuals/Workers");
        var root = new GameObject("Field worker HW-" + index).transform;
        root.SetParent(visualRoot, false);
        var normalized = new GameObject("Worker model scale").transform;
        normalized.SetParent(root, false);
        var model = Instantiate(prefab, normalized).transform;
        model.name = "CC0 Quaternius animated worker";
        var clips = Resources.LoadAll<AnimationClip>(path);
        var idle = Array.Find(clips, clip => clip.name.EndsWith("Man_Idle", StringComparison.Ordinal));
        if (idle == null) throw new InvalidOperationException("Worker idle pose unavailable");
        idle.SampleAnimation(model.gameObject, 0f);
        var renderers = model.GetComponentsInChildren<Renderer>();
        if (renderers.Length == 0) throw new InvalidOperationException("Worker model contains no renderers");
        Transform head = null, torso = null, leftFoot = null, rightFoot = null;
        foreach (var bone in model.GetComponentsInChildren<Transform>())
        {
            if (bone.name == "Head") head = bone;
            if (bone.name == "Torso") torso = bone;
            if (bone.name == "Foot.L") leftFoot = bone;
            if (bone.name == "Foot.R") rightFoot = bone;
        }
        if (head == null || torso == null || leftFoot == null || rightFoot == null)
            throw new InvalidOperationException("Worker attachment bones unavailable");
        float feet = Mathf.Min(leftFoot.position.y, rightFoot.position.y);
        float height = head.position.y - feet;
        if (height < 0.001f) throw new InvalidOperationException("Worker skeleton has invalid height");
        // Use the skeleton, not FBX bounds inflated by the bundled jump/death clips.
        float factor = 1.56f / height;
        normalized.localScale = Vector3.one * factor;
        normalized.localPosition = Vector3.down * feet * factor;
        var materials = new Dictionary<Material, Material>();
        foreach (var renderer in renderers)
        {
            var converted = renderer.sharedMaterials;
            for (int i = 0; i < converted.Length; i++)
            {
                var source = converted[i];
                if (source == null) throw new InvalidOperationException("Worker material missing");
                Material material;
                if (!materials.TryGetValue(source, out material))
                {
                    var color = source.HasProperty("_BaseColor") ? source.GetColor("_BaseColor") : source.color;
                    if (source.name == "Shirt") color = orange.color;
                    if (source.name == "Pants") color = new Color(0.14f, 0.2f, 0.27f);
                    material = SiteBuilder.Mat(color, 0f, 0.2f);
                    material.name = source.name + " URP";
                    materials.Add(source, material);
                }
                converted[i] = material;
            }
            renderer.sharedMaterials = converted;
            var skinned = renderer as SkinnedMeshRenderer;
            if (skinned != null) skinned.updateWhenOffscreen = true;
        }
        var hatPosition = head.position - root.position + Vector3.up * 0.28f;
        var helmet = Part(PrimitiveType.Sphere, root, hatPosition,
            new Vector3(0.32f, 0.18f, 0.32f), yellow);
        helmet.name = "Hard hat crown";
        helmet.SetParent(head, true);
        var brim = Part(PrimitiveType.Cylinder, root, hatPosition + new Vector3(0f, -0.04f, 0.025f),
            new Vector3(0.38f, 0.018f, 0.4f), yellow);
        brim.SetParent(head, true);
        var reflective = SiteBuilder.Mat(new Color(0.88f, 0.92f, 0.78f), 0.15f, 0.3f);
        for (int side = -1; side <= 1; side += 2)
            for (int face = -1; face <= 1; face += 2)
            {
                var tape = Part(PrimitiveType.Cube, root, new Vector3(side * 0.085f, 1.2f, face * 0.105f),
                    new Vector3(0.035f, 0.3f, 0.012f), reflective);
                tape.name = "Reflective jacket stripe";
                tape.SetParent(torso, true);
            }
        var kit = new GameObject("Simulated density gauge").transform;
        kit.SetParent(root, false);
        var dark = SiteBuilder.Mat(new Color(0.12f, 0.14f, 0.15f), 0.2f, 0.25f);
        Part(PrimitiveType.Cube, kit, new Vector3(0f, 0.12f, 0f), new Vector3(0.34f, 0.24f, 0.42f), yellow);
        Part(PrimitiveType.Cube, kit, new Vector3(0f, 0.25f, -0.02f), new Vector3(0.24f, 0.03f, 0.16f), dark);
        Part(PrimitiveType.Cube, kit, new Vector3(0f, 0.268f, -0.03f), new Vector3(0.18f, 0.008f, 0.08f), teal);
        for (int side = -1; side <= 1; side += 2)
            Part(PrimitiveType.Cube, kit, new Vector3(side * 0.12f, 0.34f, 0.12f),
                new Vector3(0.025f, 0.22f, 0.025f), dark);
        Part(PrimitiveType.Cube, kit, new Vector3(0f, 0.45f, 0.12f), new Vector3(0.265f, 0.03f, 0.03f), dark);
        kit.gameObject.SetActive(false);
        var worker = root.gameObject.AddComponent<SiteWorker>();
        worker.Initialize(model, clips);
        root.gameObject.SetActive(false);
        return new Visual { Root = root, TestKit = kit, Worker = worker };
    }

    void EnsureSites(FleetSite[] sites)
    {
        var removed = new List<string>();
        foreach (var entry in siteRoots)
            if (!Array.Exists(sites, s => s.id == entry.Key)) removed.Add(entry.Key);
        foreach (string id in removed)
        {
            foreach (string part in new[] { "wall-north", "wall-south", "wall-east", "wall-west" })
            {
                string key = id + "/" + part;
                foreach (var panel in wallPanels[key])
                {
                    if (panel == null) continue;
                    Destroy(panel.Root.gameObject);
                }
                wallPanels.Remove(key);
            }
            foreach (string part in new[] { "grade-west", "grade-east", "compact" }) stages.Remove(id + "/" + part);
            stockpiles.Remove(id);
            foreach (string part in new[] { "exc-west", "exc-east", "grade-west", "grade-east", "compact" })
            {
                var key = id + "/" + part;
                Destroy(workStrips[key].gameObject);
                workStrips.Remove(key);
            }
            siteRoots[id].gameObject.SetActive(false);
            Destroy(siteRoots[id].gameObject);
            siteRoots.Remove(id);
        }
        foreach (var site in sites)
        {
            if (siteRoots.ContainsKey(site.id)) continue;
            var root = new GameObject("Building " + site.id).transform;
            root.SetParent(visualRoot, false);
            siteRoots.Add(site.id, root);
            var pile = SiteBuilder.Mound("Stockpile " + site.id, gradedMaterial);
            pile.SetParent(root, false);
            pile.position = Rotate(site, new Vector3(site.x + site.width / 2 + 6f, 0f, site.z + site.length / 2 + 6f));
            stockpiles[site.id] = pile;
            foreach (string part in new[] { "exc-west", "exc-east", "grade-west", "grade-east", "compact" })
                workStrips[site.id + "/" + part] = MakeLine("Tool strip " + site.id + "/" + part,
                    new Color(0.2f, 0.95f, 1f, 0.9f), 0.15f);
            foreach (string part in new[] { "grade-west", "grade-east", "compact" })
                stages[site.id + "/" + part] = Part(PrimitiveType.Cube, root, Vector3.zero, Vector3.zero,
                    part == "compact" ? compactedMaterial : gradedMaterial);
            foreach (string part in new[] { "wall-north", "wall-south", "wall-east", "wall-west" })
                wallPanels[site.id + "/" + part] = new WallPanel[PanelsPerWall];
            var support = new GameObject("Panel ground");
            support.transform.SetParent(root, false);
            support.transform.position = new Vector3(site.x, 0f, site.z);
            support.transform.rotation = Quaternion.Euler(0f, site.rotation, 0f);
            var collider = support.AddComponent<BoxCollider>();
            collider.center = new Vector3(0f, -0.1f, 0f);
            collider.size = new Vector3(site.width + 4f, 0.2f, site.length + 4f);
            var outline = MakeLine("Footprint " + site.id, new Color(1f, 0.72f, 0.2f, 0.8f), 0.08f);
            outline.transform.SetParent(root, false);
            SetRectangle(outline, site.x, site.z, site.width, site.length, site.rotation);
            for (int sx = -1; sx <= 1; sx += 2)
                for (int sz = -1; sz <= 1; sz += 2)
                {
                    Part(PrimitiveType.Cube, root,
                        Rotate(site, new Vector3(site.x + sx * (site.width / 2 + 0.5f), 0.6f,
                                    site.z + sz * (site.length / 2 + 0.5f))),
                        new Vector3(0.1f, 1.2f, 0.1f), stakeMaterial);
                    var cone = Rotate(site, new Vector3(site.x + sx * (site.width / 2 + 1.2f), 0f,
                        site.z + sz * (site.length / 2 + 1.2f)));
                    Part(PrimitiveType.Cube, root, cone + Vector3.up * 0.04f, new Vector3(0.6f, 0.08f, 0.6f), stakeMaterial);
                    Part(PrimitiveType.Cylinder, root, cone + Vector3.up * 0.3f, new Vector3(0.35f, 0.3f, 0.35f), stakeMaterial);
                    Part(PrimitiveType.Cylinder, root, cone + Vector3.up * 0.38f, new Vector3(0.36f, 0.045f, 0.36f), coneStripeMaterial);
                }
        }
    }

    static Vector3 Rotate(FleetSite site, Vector3 point)
    {
        var center = new Vector3(site.x, 0f, site.z);
        return center + Quaternion.Euler(0f, site.rotation, 0f) * (point - center);
    }

    static Vector2 Unrotate(FleetSite site, Vector2 point)
    {
        var center = new Vector3(site.x, 0f, site.z);
        var local = center + Quaternion.Euler(0f, -site.rotation, 0f)
            * (new Vector3(point.x, 0f, point.y) - center);
        return new Vector2(local.x, local.z);
    }

    static void SetRectangle(LineRenderer line, float x, float z, float width, float length, float rotation = 0f)
    {
        float hx = width / 2f, hz = length / 2f;
        var site = new FleetSite { x = x, z = z, rotation = rotation };
        line.positionCount = 5;
        line.SetPositions(new[] { Rotate(site, new Vector3(x - hx, 0.08f, z - hz)),
            Rotate(site, new Vector3(x + hx, 0.08f, z - hz)), Rotate(site, new Vector3(x + hx, 0.08f, z + hz)),
            Rotate(site, new Vector3(x - hx, 0.08f, z + hz)), Rotate(site, new Vector3(x - hx, 0.08f, z - hz)) });
    }

    bool TryDimensions(out float width, out float length, out float height)
    {
        bool ok = float.TryParse(widthText, NumberStyles.Float, CultureInfo.InvariantCulture, out width)
            & float.TryParse(lengthText, NumberStyles.Float, CultureInfo.InvariantCulture, out length)
            & float.TryParse(heightText, NumberStyles.Float, CultureInfo.InvariantCulture, out height);
        return ok && !float.IsNaN(width) && !float.IsInfinity(width) && width >= 8f && width <= 36f
            && !float.IsNaN(length) && !float.IsInfinity(length) && length >= 8f && length <= 36f
            && !float.IsNaN(height) && !float.IsInfinity(height) && height >= 2f && height <= 10f;
    }

    void UpdateSitePicking()
    {
        if (planPreview == null) return;
        planPreview.positionCount = 0;
        if (!pickingSite || state == null || Cam == null) { previewKey = ""; return; }
        if (Input.GetKeyDown(KeyCode.Escape)) { pickingSite = false; previewKey = ""; return; }
        if (Input.GetKeyDown(KeyCode.Q)) planRotation = (planRotation + 345f) % 360f;
        if (Input.GetKeyDown(KeyCode.E)) planRotation = (planRotation + 15f) % 360f;
        float width, length, height;
        if (!TryDimensions(out width, out length, out height)) { previewKey = ""; return; }
        var mouse = new Vector2(Input.mousePosition.x / scale, (Screen.height - Input.mousePosition.y) / scale);
        if (OverHud(mouse) || mouse.y < 64f || mouse.y > vh - 64f) { previewKey = ""; return; }
        var ray = Cam.ScreenPointToRay(Input.mousePosition);
        if (Mathf.Abs(ray.direction.y) < 1e-4f) { previewKey = ""; return; }
        float distance = -ray.origin.y / ray.direction.y;
        if (distance < 0f) { previewKey = ""; return; }
        var point = ray.origin + ray.direction * distance;
        var plan = new SitePlanRequest { action = "add", x = point.x, z = point.z,
            width = width, length = length, height = height, rotation = planRotation };
        string json = JsonUtility.ToJson(plan);
        string key = PreviewKey(json);
        if (key != previewKey)
        {
            previewKey = key;
            previewStatus = PreviewStatus.Checking;
            previewMessage = "Checking placement...";
        }
        if ((previewStatus == PreviewStatus.Valid || previewStatus == PreviewStatus.Invalid)
            && Time.realtimeSinceStartup - previewCheckedAt > 2f)
        {
            previewStatus = PreviewStatus.Checking;
            previewMessage = "Checking placement...";
        }
        if (!previewRequestPending && (previewStatus == PreviewStatus.Checking
            || Time.realtimeSinceStartup - previewCheckedAt > 1f)
            && Time.realtimeSinceStartup - lastPreviewRequest >= 0.05f)
            StartCoroutine(ValidatePreview(key, json));
        SetRectangle(planPreview, point.x, point.z, width, length, planRotation);
        var color = previewStatus == PreviewStatus.Valid ? new Color(0.25f, 1f, 0.4f, 0.95f)
            : previewStatus == PreviewStatus.Invalid ? new Color(1f, 0.22f, 0.18f, 0.95f)
            : new Color(1f, 0.78f, 0.25f, 0.9f);
        planPreview.startColor = planPreview.endColor = color;
        if (Input.GetMouseButtonDown(0) && !busy)
        {
            if (previewStatus == PreviewStatus.Invalid) message = previewMessage;
            else SendPlan(plan);
        }
    }

    void BuildDrone(string id, Material body, Color sensorColor)
    {
        var droneRoot = new GameObject(id + " specialized drone").transform;
        droneRoot.SetParent(visualRoot, false);
        var visual = new DroneVisual { Root = droneRoot };
        droneVisuals.Add(id, visual);
        var shell = SiteBuilder.Mat(new Color(0.9f, 0.92f, 0.95f), 0.3f, 0.7f);
        var cyan = SiteBuilder.Mat(sensorColor, 0f, 0.9f);
        Part(PrimitiveType.Cube, droneRoot, Vector3.zero, new Vector3(0.7f, 0.18f, 0.7f), shell);
        var droneGimbal = new GameObject("Drone camera gimbal").transform;
        visual.Gimbal = droneGimbal;
        droneGimbal.SetParent(droneRoot, false);
        droneGimbal.localPosition = new Vector3(0f, -0.13f, 0.12f);
        Part(PrimitiveType.Cube, droneGimbal, new Vector3(0f, -0.08f, 0.12f), new Vector3(0.3f, 0.22f, 0.3f), body);
        Part(PrimitiveType.Sphere, droneGimbal, new Vector3(0f, -0.08f, 0.28f), Vector3.one * 0.17f, cyan);
        if (id == "DR-1")
            Part(PrimitiveType.Cylinder, droneRoot, new Vector3(0f, -0.25f, -0.18f),
                new Vector3(0.28f, 0.14f, 0.28f), cyan);
        else
        {
            Part(PrimitiveType.Cube, droneRoot, new Vector3(0f, 0.2f, 0f), new Vector3(0.08f, 0.35f, 0.08f), body);
            Part(PrimitiveType.Cylinder, droneRoot, new Vector3(0f, 0.4f, 0f),
                new Vector3(0.25f, 0.04f, 0.25f), cyan);
        }
        for (int side = -1; side <= 1; side += 2)
            Part(PrimitiveType.Cube, droneRoot, new Vector3(side * 0.3f, -0.24f, 0f),
                new Vector3(0.08f, 0.08f, 0.9f), body);
        for (int i = 0; i < 4; i++)
        {
            var dir = new Vector3(i % 2 == 0 ? 1 : -1, 0, i < 2 ? 1 : -1);
            Part(PrimitiveType.Cube, droneRoot, dir * 0.45f, new Vector3(0.9f, 0.05f, 0.08f), body, new Vector3(0, i % 2 == 0 ? -45 : 45, 0) * (i < 2 ? 1 : 1));
            visual.Rotors.Add(Part(PrimitiveType.Cube, droneRoot, dir * 0.8f + Vector3.up * 0.08f, new Vector3(0.7f, 0.025f, 0.08f), body));
        }
        visual.Footprint = MakeLine(id + " sensor footprint", sensorColor, 0.06f);
        visual.Scan = MakeLine(id + " scan sweep", Color.white, 0.1f);
    }

    LineRenderer MakeLine(string name, Color color, float width)
    {
        var go = new GameObject(name);
        go.transform.SetParent(visualRoot, false);
        var line = go.AddComponent<LineRenderer>();
        line.material = new Material(Shader.Find("Sprites/Default"));
        line.startColor = line.endColor = color;
        line.startWidth = line.endWidth = width;
        line.useWorldSpace = true;
        line.positionCount = 0;
        return line;
    }

    void BuildSurveyOverlays()
    {
        terrainPointsObject = new GameObject("Simulated terrain sample points");
        terrainPointsObject.transform.SetParent(visualRoot, false);
        terrainPoints = new Mesh { name = "Simulated terrain samples" };
        terrainPoints.MarkDynamic();
        terrainPointsObject.AddComponent<MeshFilter>().sharedMesh = terrainPoints;
        terrainPointsObject.AddComponent<MeshRenderer>().sharedMaterial = new Material(Shader.Find("Sprites/Default"));
        terrainPointsObject.SetActive(false);
    }

    void UpdateTerrainPoints(FleetState snapshot)
    {
        var site = Array.Find(snapshot.sites, item => item.id == selectedSite);
        var grid = snapshot.terrain == null ? null : Array.Find(snapshot.terrain, item => item.site == selectedSite);
        bool visible = overlayMode != 0 && site != null && grid != null;
        terrainPointsObject.SetActive(visible);
        if (!visible) return;
        if (renderedOverlayMode == overlayMode && terrainPointsSite == selectedSite && terrainPointsRevision == grid.revision && terrainPointsShape != null
            && terrainPointsShape.x == site.x && terrainPointsShape.z == site.z
            && terrainPointsShape.width == site.width && terrainPointsShape.length == site.length
            && terrainPointsShape.rotation == site.rotation) return;
        terrainPointsSite = selectedSite;
        terrainPointsRevision = grid.revision;
        terrainPointsShape = site;
        renderedOverlayMode = overlayMode;
        int count = grid.cols * grid.rows;
        var vertices = new Vector3[count * 4];
        var colors = new Color32[count * 4];
        var triangles = new int[count * 6];
        for (int row = 0; row < grid.rows; row++)
            for (int col = 0; col < grid.cols; col++)
            {
                int cell = row * grid.cols + col, v = cell * 4, k = cell * 6;
                float x = site.x - site.width / 2f + (col + 0.5f) * site.width / grid.cols;
                float z = site.z - site.length / 2f + (row + 0.5f) * site.length / grid.rows;
                float y = grid.elevations[cell] + 0.12f;
                float rx = overlayMode == 1 ? 0.07f : site.width / grid.cols / 2f;
                float rz = overlayMode == 1 ? 0.07f : site.length / grid.rows / 2f;
                vertices[v] = Rotate(site, new Vector3(x - rx, y, z - rz));
                vertices[v + 1] = Rotate(site, new Vector3(x - rx, y, z + rz));
                vertices[v + 2] = Rotate(site, new Vector3(x + rx, y, z + rz));
                vertices[v + 3] = Rotate(site, new Vector3(x + rx, y, z - rz));
                Color color = Color.Lerp(new Color(0.15f, 0.9f, 0.8f), new Color(1f, 0.7f, 0.2f),
                    Mathf.Clamp01((grid.elevations[cell] + 0.9f) / 0.9f));
                if (overlayMode == 3)
                {
                    float error = Mathf.Abs(grid.elevations[cell] + 0.9f);
                    color = error <= 0.05f ? new Color(0.2f, 0.9f, 0.4f)
                        : error <= 0.15f ? new Color(1f, 0.8f, 0.2f) : new Color(1f, 0.25f, 0.2f);
                }
                else if (overlayMode == 4)
                    color = Color.Lerp(new Color(0.9f, 0.25f, 0.2f), new Color(0.2f, 0.85f, 0.4f),
                        Mathf.Clamp01(grid.passes[cell] / 3f));
                color.a = overlayMode == 1 ? 1f : 0.65f;
                colors[v] = colors[v + 1] = colors[v + 2] = colors[v + 3] = color;
                triangles[k] = v; triangles[k + 1] = v + 1; triangles[k + 2] = v + 2;
                triangles[k + 3] = v; triangles[k + 4] = v + 2; triangles[k + 5] = v + 3;
            }
        terrainPoints.Clear();
        terrainPoints.vertices = vertices;
        terrainPoints.colors32 = colors;
        terrainPoints.triangles = triangles;
        terrainPoints.RecalculateBounds();
    }

    void UpdateDrone(FleetDrone drone)
    {
        DroneVisual visual;
        if (!droneVisuals.TryGetValue(drone.id, out visual)) return;
        float k = 1f - Mathf.Exp(-10f * Time.deltaTime);
        var target = new Vector3(drone.x, drone.alt + 0.3f + 0.05f * Mathf.Sin(Time.time * 3f), drone.z);
        visual.Root.position = !visual.Positioned ? target : Vector3.Lerp(visual.Root.position, target, k);
        visual.Positioned = true;
        visual.Root.rotation = Quaternion.Euler(0, drone.yaw, 0);
        if (drone.alt > 0.1f || drone.state == "flying" || drone.state == "scanning")
            foreach (var rotor in visual.Rotors) rotor.Rotate(0, 1800f * Time.deltaTime, 0);
        visual.Gimbal.localRotation = Quaternion.Euler(-drone.gimbal, 0f, 0f);
        bool surveying = !string.IsNullOrEmpty(drone.task) && drone.alt > 1f
            && (drone.state == "scanning" || (state.manual != null && state.manual.unit == drone.id && state.manual.enabled));
        var footprint = visual.Footprint;
        var scanLine = visual.Scan;
        if (!surveying)
        {
            footprint.positionCount = 0;
            scanLine.positionCount = 0;
            return;
        }
        var c0 = new Vector3(drone.x0, -0.7f, drone.z0);
        var c1 = new Vector3(drone.x1, -0.7f, drone.z0);
        var c2 = new Vector3(drone.x1, -0.7f, drone.z1);
        var c3 = new Vector3(drone.x0, -0.7f, drone.z1);
        var task = Array.Find(state.tasks, item => item.id == drone.task);
        var site = task == null ? null : Array.Find(state.sites, item => item.id == task.site);
        if (site != null) { c0 = Rotate(site, c0); c1 = Rotate(site, c1); c2 = Rotate(site, c2); c3 = Rotate(site, c3); }
        if (Ground != null)
        {
            c0.y = Ground.HeightAt(c0) + 0.18f; c1.y = Ground.HeightAt(c1) + 0.18f;
            c2.y = Ground.HeightAt(c2) + 0.18f; c3.y = Ground.HeightAt(c3) + 0.18f;
        }
        var d = visual.Root.position;
        footprint.positionCount = 11;
        footprint.SetPositions(new[] { c0, c1, c2, c3, c0, d, c1, d, c2, d, c3 });
        if (drone.state == "scanning")
        {
            float x = Mathf.Lerp(drone.x0, drone.x1, drone.scan);
            scanLine.positionCount = 2;
            var start = new Vector3(x, -0.68f, drone.z0);
            var end = new Vector3(x, -0.68f, drone.z1);
            if (site != null) { start = Rotate(site, start); end = Rotate(site, end); }
            if (Ground != null) { start.y = Ground.HeightAt(start) + 0.2f; end.y = Ground.HeightAt(end) + 0.2f; }
            scanLine.SetPositions(new[] { start, end });
        }
        else scanLine.positionCount = 0;
    }

    void UpdateLights(FleetLight[] lights)
    {
        float elevation = RenderSettings.sun != null ? Vector3.Dot(-RenderSettings.sun.transform.forward, Vector3.up) : 1f;
        float darkness = Mathf.InverseLerp(0.2f, -0.08f, elevation);
        foreach (var light in lights)
        {
            LightVisual visual;
            if (!lightVisuals.TryGetValue(light.id, out visual))
            {
                var root = new GameObject(light.id + " portable floodlight tower").transform;
                root.SetParent(visualRoot, false);
                root.position = new Vector3(light.x, 0f, light.z);
                var steel = SiteBuilder.Mat(new Color(0.24f, 0.26f, 0.28f), 0.6f, 0.3f);
                var paint = SiteBuilder.Mat(new Color(0.95f, 0.65f, 0.1f), 0.15f, 0.4f);
                Part(PrimitiveType.Cube, root, new Vector3(0f, 0.6f, 0f), new Vector3(2f, 1.2f, 2.8f), paint);
                for (int side = -1; side <= 1; side += 2)
                    Part(PrimitiveType.Cube, root, new Vector3(0f, 0.15f, side * 1.4f),
                        new Vector3(4f, 0.2f, 0.25f), steel);
                var mast = Part(PrimitiveType.Cylinder, root, Vector3.up, Vector3.one, steel);
                var head = new GameObject("Floodlight head").transform;
                head.SetParent(root, false);
                head.rotation = Quaternion.LookRotation(new Vector3(-light.x, -light.height + 1f, -light.z));
                var glow = SiteBuilder.Mat(new Color(0.95f, 0.95f, 0.8f), 0f, 0.2f);
                glow.EnableKeyword("_EMISSION");
                for (int i = -1; i <= 1; i++)
                {
                    Part(PrimitiveType.Cube, head, new Vector3(i * 1.1f, 0f, 0f), new Vector3(1f, 0.8f, 0.25f), steel);
                    Part(PrimitiveType.Cube, head, new Vector3(i * 1.1f, 0f, 0.15f), new Vector3(0.85f, 0.65f, 0.05f), glow);
                }
                var lamp = head.gameObject.AddComponent<Light>();
                lamp.type = LightType.Spot;
                lamp.color = new Color(1f, 0.94f, 0.8f);
                lamp.range = 210f;
                lamp.spotAngle = 110f;
                lamp.innerSpotAngle = 75f;
                lamp.shadows = LightShadows.None;
                lamp.renderMode = LightRenderMode.ForcePixel;
                lamp.enabled = false;
                visual = new LightVisual { Root = root, Mast = mast, Head = head, Lamp = lamp, Glow = glow };
                lightVisuals.Add(light.id, visual);
            }
            float height = Mathf.Lerp(2.5f, light.height, light.progress);
            visual.Mast.localPosition = new Vector3(0f, height / 2f, 0f);
            visual.Mast.localScale = new Vector3(0.25f, height / 2f, 0.25f);
            visual.Head.localPosition = new Vector3(0f, height, 0f);
            bool on = light.status == "deployed" && darkness > 0.01f;
            visual.Lamp.enabled = on;
            visual.Lamp.intensity = 12000f * darkness;
            visual.Glow.SetColor("_EmissionColor", new Color(1f, 0.94f, 0.8f) * (on ? 5f * darkness : 0f));
        }
    }

    Visual BuildDozer(Material paint, Material steel, Material rubber, Material glass)
    {
        var root = new GameObject("Dozer").transform;
        root.SetParent(visualRoot, false);
        var treads = new Transform[18];
        for (int side = -1; side <= 1; side += 2)
        {
            Part(PrimitiveType.Cube, root, new Vector3(side * 1.05f, 0.4f, 0), new Vector3(0.55f, 0.75f, 3.0f), rubber);
            for (int i = 0; i < 9; i++)
                treads[(side + 1) / 2 * 9 + i] = Part(PrimitiveType.Cube, root,
                    new Vector3(side * 1.05f, 0.79f, -1.35f + i * 0.3f),
                    new Vector3(0.58f, 0.06f, 0.075f), steel);
        }
        Part(PrimitiveType.Cube, root, new Vector3(0, 0.95f, -0.1f), new Vector3(1.8f, 0.8f, 2.4f), paint);
        Part(PrimitiveType.Cube, root, new Vector3(0, 1.8f, -0.5f), new Vector3(1.3f, 1.0f, 1.1f), glass);
        Part(PrimitiveType.Cube, root, new Vector3(0, 2.35f, -0.5f), new Vector3(1.5f, 0.1f, 1.3f), paint);
        SiteBuilder.DetailCab(root, new Vector3(0f, 1.8f, -0.5f), new Vector3(1.3f, 1f, 1.1f), paint, steel);
        SiteBuilder.DetailEngine(root, new Vector3(0f, 0.95f, 0.6f), new Vector3(1.8f, 0.8f, 1.1f), steel);
        for (int side = -1; side <= 1; side += 2)
            for (int wheel = 0; wheel < 5; wheel++)
                Part(PrimitiveType.Cylinder, root, new Vector3(side * 1.05f, 0.4f, -1.2f + wheel * 0.6f),
                    new Vector3(0.48f, 0.3f, 0.48f), steel, new Vector3(0f, 0f, 90f));
        var blade = Part(PrimitiveType.Cube, root, new Vector3(0, 0.7f, 2.1f), new Vector3(3.0f, 0.95f, 0.2f), steel);
        Part(PrimitiveType.Cube, blade, new Vector3(0f, -0.46f, 0.6f), new Vector3(1.02f, 0.08f, 0.15f), paint);
        for (int bolt = 0; bolt < 10; bolt++)
            Part(PrimitiveType.Sphere, blade, new Vector3(-0.45f + bolt * 0.1f, -0.36f, 0.54f),
                new Vector3(0.018f, 0.055f, 0.1f), paint);
        var arms = new Transform[2];
        for (int side = -1; side <= 1; side += 2)
            arms[(side + 1) / 2] = Part(PrimitiveType.Cube, root, Vector3.zero, Vector3.one, steel);

        var soil = new GameObject("Illustrative soil at blade").transform;
        soil.SetParent(root, false);
        var earth = SiteBuilder.Mat(new Color(0.43f, 0.31f, 0.2f), 0f, 0.1f);
        for (int i = -1; i <= 1; i++)
            Part(PrimitiveType.Sphere, soil, new Vector3(i * 0.8f, 0, 0),
                new Vector3(1.1f, 0.45f + (i == 0 ? 0.12f : 0f), 0.8f), earth);
        soil.gameObject.SetActive(false);

        var dustObject = new GameObject("Dozer grading dust");
        dustObject.transform.SetParent(root, false);
        var dust = dustObject.AddComponent<ParticleSystem>();
        var main = dust.main;
        main.playOnAwake = false;
        main.loop = true;
        main.startLifetime = 1.2f;
        main.startSpeed = 0.5f;
        main.startSize = new ParticleSystem.MinMaxCurve(0.3f, 0.65f);
        main.startColor = new Color(0.72f, 0.63f, 0.5f, 0.4f);
        main.simulationSpace = ParticleSystemSimulationSpace.World;
        var emission = dust.emission;
        emission.rateOverTime = 0;
        var shape = dust.shape;
        shape.shapeType = ParticleSystemShapeType.Box;
        shape.scale = new Vector3(2.4f, 0.1f, 0.35f);
        shape.rotation = new Vector3(-90f, 0f, 0f);
        var fade = dust.colorOverLifetime;
        fade.enabled = true;
        var gradient = new Gradient();
        gradient.SetKeys(new[] { new GradientColorKey(Color.white, 0f), new GradientColorKey(Color.white, 1f) },
            new[] { new GradientAlphaKey(0f, 0f), new GradientAlphaKey(1f, 0.2f), new GradientAlphaKey(0f, 1f) });
        fade.color = gradient;
        dust.GetComponent<ParticleSystemRenderer>().sharedMaterial = new Material(Shader.Find("Sprites/Default"))
            { mainTexture = SiteBuilder.SoftCircle() };
        dust.Play();
        return new Visual { Root = root, Blade = blade, BladeArms = arms, Treads = treads, Soil = soil, Dust = dust, Type = "dozer" };
    }

    void AnimateDozer(Visual visual, bool working, float travelled, float t)
    {
        visual.TreadDistance += travelled;
        float offset = Mathf.Repeat(visual.TreadDistance, 0.3f);
        for (int i = 0; i < visual.Treads.Length; i++)
        {
            var position = visual.Treads[i].localPosition;
            position.z = -1.35f + Mathf.Repeat((i % 9) * 0.3f - offset, 2.7f);
            visual.Treads[i].localPosition = position;
        }
        for (int side = 0; side < 2; side++)
        {
            float x = side == 0 ? -1.2f : 1.2f;
            var start = new Vector3(x, 0.65f, 0.55f);
            var end = new Vector3(x, visual.Blade.localPosition.y, 2.05f);
            var arm = visual.BladeArms[side];
            arm.localPosition = (start + end) * 0.5f;
            arm.localRotation = Quaternion.LookRotation(end - start);
            arm.localScale = new Vector3(0.14f, 0.14f, Vector3.Distance(start, end));
        }
        visual.Soil.gameObject.SetActive(working);
        if (working)
        {
            visual.Soil.localPosition = new Vector3(0f, visual.Blade.localPosition.y - 0.3f, 2.48f);
            visual.Soil.localScale = Vector3.one * (0.95f + 0.05f * Mathf.Sin(t * 4f));
        }
        visual.Dust.transform.localPosition = new Vector3(0f, visual.Blade.localPosition.y - 0.35f, 2.45f);
        var emission = visual.Dust.emission;
        emission.rateOverTime = working ? 12f : 0f;
        if (working && !visual.Dust.isPlaying) visual.Dust.Play();
    }

    Visual BuildRoller(Material paint, Material steel, Material glass)
    {
        var root = new GameObject("Roller").transform;
        root.SetParent(visualRoot, false);
        Part(PrimitiveType.Cube, root, new Vector3(0, 1.2f, 0), new Vector3(1.6f, 0.9f, 2.2f), paint);
        Part(PrimitiveType.Cube, root, new Vector3(0, 2.0f, -0.4f), new Vector3(1.2f, 0.9f, 1.0f), glass);
        Part(PrimitiveType.Cube, root, new Vector3(0, 2.5f, -0.4f), new Vector3(1.4f, 0.1f, 1.2f), paint);
        SiteBuilder.DetailCab(root, new Vector3(0f, 2f, -0.4f), new Vector3(1.2f, 0.9f, 1f), paint, steel);
        SiteBuilder.DetailEngine(root, new Vector3(0f, 1.2f, 0.5f), new Vector3(1.6f, 0.9f, 0.8f), steel);
        var drums = new Transform[2];
        for (int end = -1; end <= 1; end += 2)
        {
            drums[(end + 1) / 2] = Part(PrimitiveType.Cylinder, root, new Vector3(0, 0.75f, end * 1.45f),
                new Vector3(1.5f, 1.0f, 1.5f), steel, new Vector3(0, 0, 90));
            for (int side = -1; side <= 1; side += 2)
            {
                Part(PrimitiveType.Cube, root, new Vector3(side * 1.1f, 0.95f, end * 1.05f),
                    new Vector3(0.16f, 0.22f, 1.1f), paint);
                Part(PrimitiveType.Cylinder, root, new Vector3(side * 1.05f, 0.75f, end * 1.45f),
                    new Vector3(0.5f, 0.12f, 0.5f), paint, new Vector3(0f, 0f, 90f));
            }
        }
        return new Visual { Root = root, Drums = drums, Type = "roller" };
    }

    Visual BuildConcretePump(Material paint, Material steel, Material rubber, Material glass)
    {
        var root = new GameObject("Concrete pump truck").transform;
        root.SetParent(visualRoot, false);
        var wheels = new Transform[6];
        for (int side = -1; side <= 1; side += 2)
            for (int axle = -1; axle <= 1; axle++)
                wheels[(side + 1) / 2 * 3 + axle + 1] = Part(PrimitiveType.Cylinder, root,
                    new Vector3(side * 0.95f, 0.45f, axle * 1.3f),
                    new Vector3(0.8f, 0.28f, 0.8f), rubber, new Vector3(0, 0, 90));
        Part(PrimitiveType.Cube, root, new Vector3(0, 1.0f, 0), new Vector3(2f, 0.65f, 4.2f), steel);
        Part(PrimitiveType.Cube, root, new Vector3(0, 1.32f, 1.35f), new Vector3(1.9f, 0.45f, 1.3f), paint);
        Part(PrimitiveType.Cube, root, new Vector3(0, 2.24f, 1.35f), new Vector3(1.98f, 0.1f, 1.4f), paint);
        Part(PrimitiveType.Cube, root, new Vector3(0, 1.9f, 2.02f), new Vector3(1.5f, 0.55f, 0.05f), glass);
        SiteBuilder.DetailCab(root, new Vector3(0f, 1.7f, 1.35f), new Vector3(1.9f, 1f, 1.3f), paint, steel);
        Part(PrimitiveType.Cube, root, new Vector3(0f, 1.18f, 2.05f), new Vector3(1.9f, 0.22f, 0.1f), steel);
        for (int side = -1; side <= 1; side += 2)
        {
            Part(PrimitiveType.Cube, root, new Vector3(side * 0.96f, 1.87f, 1.35f),
                new Vector3(0.03f, 0.6f, 1.1f), glass);
            Part(PrimitiveType.Cube, root, new Vector3(side * 1.02f, 0.9f, -0.7f),
                new Vector3(0.12f, 0.15f, 2f), paint);
            for (int axle = -1; axle <= 1; axle++)
                Part(PrimitiveType.Cylinder, root, new Vector3(side * 1.11f, 0.45f, axle * 1.3f),
                    new Vector3(0.4f, 0.04f, 0.4f), steel, new Vector3(0f, 0f, 90f));
        }
        Part(PrimitiveType.Cube, root, new Vector3(0, 1.65f, -0.75f), new Vector3(1.7f, 0.8f, 2f), paint);
        Part(PrimitiveType.Cube, root, new Vector3(0, 2.15f, -0.7f), new Vector3(0.65f, 0.35f, 0.65f), steel);
        var boom = new GameObject("Boom").transform;
        boom.SetParent(root, false);
        boom.localPosition = new Vector3(0, 2.35f, -0.7f);
        Part(PrimitiveType.Cube, boom, new Vector3(0, 0, 1.8f), new Vector3(0.3f, 0.3f, 3.8f), paint);
        Part(PrimitiveType.Cylinder, boom, new Vector3(0.19f, 0.12f, 1.8f),
            new Vector3(0.075f, 1.9f, 0.075f), steel, new Vector3(90f, 0f, 0f));
        return new Visual { Root = root, Boom = boom, Wheels = wheels, Type = "concrete_pump" };
    }

    void ApplyState(FleetState s)
    {
        if (!built) return;
        if (lastElapsed >= 0f && s.elapsed + 0.25f < lastElapsed) ClearWallPanels();
        lastElapsed = s.elapsed;
        EnsureSites(s.sites);
        if (Ground != null && s.schema >= 3) Ground.SetTerrain(s.sites, s.terrain);
        float motion = Mathf.Clamp01((Time.realtimeSinceStartup - motionStart) / motionDuration);
        float t = Time.time;
        foreach (var m in s.machines)
        {
            Visual v;
            if (!visuals.TryGetValue(m.id, out v)) continue;
            bool working = m.status == "working";
            Vector3 previousPosition = v.Root.position;
            v.Root.position = Vector3.Lerp(v.From, v.To, motion);
            v.Root.rotation = Quaternion.Euler(0, Mathf.LerpAngle(v.FromYaw, v.ToYaw, motion), 0);
            if (Ground != null)
            {
                float spacing = v.Type == "excavator" ? 1.15f : v.Type == "dozer" ? 1.05f : 0.95f;
                float depth = v.Type == "roller" ? 0.008f : v.Type == "concrete_pump" ? 0.015f : 0.035f;
                Ground.StampTracks(m.id, v.Root.position, v.Root.eulerAngles.y, spacing,
                    v.Type == "concrete_pump" ? 0.18f : 0.3f, depth);
            }

            bool manual = s.manual != null && s.manual.unit == m.id && m.tool != null;
            if (manual)
                ApplyManualTool(v, m.tool);
            else if (v.Type == "excavator")
            {
                v.Swing.localRotation = Quaternion.identity;
                float swing = working ? Mathf.Sin(t * 2f) : 0f;
                v.Boom.localRotation = Quaternion.Euler(-(working ? 22f + 8f * swing : 75f), 0, 0);
                v.Stick.localRotation = Quaternion.Euler(working ? 60f + 22f * Mathf.Sin(t * 2f + 1f) : 150f, 0, 0);
                v.Bucket.localRotation = Quaternion.Euler(working ? 40f + 25f * Mathf.Sin(t * 2f + 2f) : 60f, 0, 0);
            }
            else if (v.Type == "dozer")
            {
                float height = working && s.running ? 0.42f + 0.12f * (0.5f + 0.5f * Mathf.Sin(t * 2f)) : 0.9f;
                var target = new Vector3(0f, height, 2.1f);
                v.Blade.localPosition = Vector3.Lerp(v.Blade.localPosition, target, 1f - Mathf.Exp(-4f * Time.deltaTime));
            }
            else if (v.Type == "concrete_pump")
            {
                    v.Boom.localScale = Vector3.one;
                v.Boom.localRotation = Quaternion.Euler(working ? -8f : -75f, 0, 0);
                v.Cable.positionCount = 0;
            }

            if (v.Type == "dozer")
            {
                var displacement = v.Root.position - previousPosition;
                displacement.y = 0f;
                AnimateDozer(v, !manual && working && s.running, Vector3.Dot(displacement, v.Root.forward), t);
            }
            else if (v.Type == "roller")
            {
                var displacement = v.Root.position - previousPosition;
                displacement.y = 0f;
                v.DrumRotation += Vector3.Dot(displacement, v.Root.forward) / 0.75f * Mathf.Rad2Deg;
                foreach (var drum in v.Drums)
                {
                    drum.localRotation = Quaternion.Euler(v.DrumRotation, 0f, 0f) * Quaternion.Euler(0f, 0f, 90f);
                    var position = drum.localPosition;
                    position.y = 0.75f + (working && s.running ? 0.025f * Mathf.Sin(t * 30f) : 0f);
                    drum.localPosition = position;
                }
            }
            else if (v.Type == "excavator")
            {
                float load = manual ? Mathf.Clamp01(m.tool.load / 1.5f) : 0f;
                v.BucketLoad.gameObject.SetActive(load > 0.001f);
                v.BucketLoad.localScale = new Vector3(0.75f, Mathf.Max(0.01f, 0.32f * load), 0.7f);
            }
            else if (v.Type == "concrete_pump")
            {
                v.DrumRotation += Vector3.Dot(v.Root.position - previousPosition, v.Root.forward) / 0.4f * Mathf.Rad2Deg;
                foreach (var wheel in v.Wheels)
                    wheel.localRotation = Quaternion.Euler(v.DrumRotation, 0f, 0f) * Quaternion.Euler(0f, 0f, 90f);
            }

            bool alert = m.fault > 0f;
            v.Hazard.gameObject.SetActive(alert && (m.status != "broken" || (int)(t * 3f) % 2 == 0));
            if (alert) v.HazardRenderer.material.color = m.status == "broken" ? new Color(1f, 0.15f, 0.1f) : new Color(1f, 0.7f, 0.1f);
        }
        foreach (var visual in workerVisuals.Values) visual.Root.gameObject.SetActive(s.workers != null);
        if (s.workers != null)
            foreach (var worker in s.workers)
            {
                Visual visual;
                if (!workerVisuals.TryGetValue(worker.id, out visual)) continue;
                visual.Root.position = Vector3.Lerp(visual.From, visual.To, motion);
                var position = visual.Root.position;
                position.y = Ground != null ? Ground.HeightAt(position) : 0f;
                bool shiftActive = s.schema < 10 || s.work_shift;
                bool repairing = (worker.state == "repairing" || worker.state == "deploying_light") && s.running && shiftActive;
                bool testing = worker.state == "testing" && s.running && shiftActive;
                bool assembling = worker.state == "assembling" && s.running && shiftActive;
                visual.Root.position = position;
                visual.Root.rotation = Quaternion.Euler(0f, Mathf.LerpAngle(visual.FromYaw, visual.ToYaw, motion), 0f);
                visual.TestKit.gameObject.SetActive(!string.IsNullOrEmpty(worker.test_task));
                bool gaugePlaced = testing || (s.manual != null && s.manual.unit == worker.id
                    && (worker.sample_phase == "reading" || worker.sample_phase == "record"));
                visual.TestKit.localPosition = gaugePlaced ? new Vector3(0.25f, 0f, 0.7f) : new Vector3(0.48f, 0.7f, 0.1f);
                if (gaugePlaced && Ground != null)
                {
                    var gaugePosition = visual.TestKit.position;
                    gaugePosition.y = Ground.HeightAt(gaugePosition);
                    visual.TestKit.position = gaugePosition;
                }
                bool moving = string.IsNullOrEmpty(worker.blocked_by)
                    && Vector2.Distance(new Vector2(visual.From.x, visual.From.z), new Vector2(visual.To.x, visual.To.z)) > 0.01f
                    && motion < 1f;
                float speed = Vector3.Distance(visual.From, visual.To) / Mathf.Max(0.01f, motionDuration);
                bool runningToRepair = (worker.state == "travelling" && !string.IsNullOrEmpty(worker.machine))
                    || worker.state == "light_travel" || speed > 2.2f;
                visual.Worker.SetMotion(moving, runningToRepair, assembling || repairing, testing, speed);
            }

        foreach (var entry in droneVisuals)
            entry.Value.Root.gameObject.SetActive(Array.Exists(s.drones, drone => drone.id == entry.Key));
        foreach (var drone in s.drones) UpdateDrone(drone);
        UpdateLights(s.lights);
        UpdateTerrainPoints(s);
        for (int i = 0; i < s.sites.Length; i++)
        {
            var site = s.sites[i];
            bool terrainDriven = s.schema >= 3;
            var terrain = s.terrain == null ? null : Array.Find(s.terrain, item => item.site == site.id);
            stockpiles[site.id].gameObject.SetActive(terrain != null && terrain.stockpile_m3 > 0.01f);
            if (terrain != null)
            {
                float radius = Mathf.Pow(Mathf.Max(0.001f, terrain.stockpile_m3) * 3f / Mathf.PI, 1f / 3f);
                stockpiles[site.id].localScale = new Vector3(radius, radius, radius);
            }
            float west = 0f, east = 0f;
            float hx = site.width / 2f, hz = site.length / 2f;
            foreach (var task in s.tasks)
            {
                if (task.site != site.id) continue;
                LineRenderer strip;
                if (workStrips.TryGetValue(task.id, out strip))
                {
                    strip.positionCount = terrainDriven && task.status == "running"
                        && (s.manual == null || s.manual.unit != task.machine) ? 2 : 0;
                    if (strip.positionCount > 0)
                    {
                        var work = Unrotate(site, new Vector2(task.work_x, task.work_z));
                        float minX = task.part.EndsWith("east", StringComparison.Ordinal) ? site.x : site.x - hx;
                        float maxX = task.part.EndsWith("west", StringComparison.Ordinal) ? site.x : site.x + hx;
                        strip.SetPositions(new[] { Rotate(site, new Vector3(minX, 0.1f, work.y)),
                            Rotate(site, new Vector3(maxX, 0.1f, work.y)) });
                    }
                }
                if (terrainDriven && stages.ContainsKey(task.id))
                    stages[task.id].gameObject.SetActive(false);
                switch (task.part)
                {
                    case "exc-west": west = task.shown; break;
                    case "exc-east": east = task.shown; break;
                    case "grade-west": if (!terrainDriven) Sweep(site, task.id, site.x - hx, site.x, site.z, site.length, -PitDepth + 0.03f, task.shown); break;
                    case "grade-east": if (!terrainDriven) Sweep(site, task.id, site.x, site.x + hx, site.z, site.length, -PitDepth + 0.03f, task.shown); break;
                    case "compact": if (!terrainDriven) Sweep(site, task.id, site.x - hx, site.x + hx, site.z, site.length, -PitDepth + 0.06f, task.shown); break;
                    case "wall-north": Wall(site, task, site.x, site.z + hz + 0.2f, site.width, 0.4f, site.height); break;
                    case "wall-south": Wall(site, task, site.x, site.z - hz - 0.2f, site.width, 0.4f, site.height); break;
                    case "wall-east": Wall(site, task, site.x + hx + 0.2f, site.z, 0.4f, site.length, site.height); break;
                    case "wall-west": Wall(site, task, site.x - hx - 0.2f, site.z, 0.4f, site.length, site.height); break;
                }
            }
            if (Ground != null && !terrainDriven)
            {
                var center = new Vector2(site.x, site.z);
                Ground.SetPad(i * 2, Rect.MinMaxRect(site.x - hx, site.z - hz, site.x + 0.6f, site.z + hz), PitDepth * west, center, site.rotation);
                Ground.SetPad(i * 2 + 1, Rect.MinMaxRect(site.x - 0.6f, site.z - hz, site.x + hx, site.z + hz), PitDepth * east, center, site.rotation);
            }
        }
        if (Ground != null && s.schema < 3)
            for (int i = s.sites.Length * 2; i < 8; i++) Ground.SetPad(i, new Rect(), 0f);
        UpdateManualMarkers();
    }

    void Sweep(FleetSite site, string id, float minX, float maxX, float z, float depth, float y, float progress)
    {
        var box = stages[id];
        box.gameObject.SetActive(progress > 0.01f);
        float length = (maxX - minX) * progress;
        box.localPosition = Rotate(site, new Vector3(minX + length * 0.5f, y, z));
        box.localRotation = Quaternion.Euler(0f, site.rotation, 0f);
        box.localScale = new Vector3(Mathf.Max(0.01f, length), 0.04f, depth);
    }

    void ClearWallPanels()
    {
        foreach (var panels in wallPanels.Values)
        {
            for (int i = 0; i < panels.Length; i++)
            {
                var panel = panels[i];
                if (panel == null) continue;
                panel.Root.gameObject.SetActive(false);
                Destroy(panel.Root.gameObject);
                panels[i] = null;
            }
        }
    }

    WallPanel CreateWallPanel(Vector3 position, Vector3 size, float rotation, bool alongX)
    {
        var root = new GameObject("Cast-in-place wall section").transform;
        root.SetParent(visualRoot, false);
        root.position = position;
        root.rotation = Quaternion.Euler(0f, rotation, 0f);
        var forms = new GameObject("Formwork").transform;
        forms.SetParent(root, false);
        var rebar = new GameObject("Reinforcement").transform;
        rebar.SetParent(root, false);
        for (int side = -1; side <= 1; side += 2)
        {
            for (int row = 0; row < 3; row++)
            {
                float y = size.y * (row + 0.5f) / 3f;
                var offset = alongX ? new Vector3(0, y, side * 0.2f) : new Vector3(side * 0.2f, y, 0);
                var board = alongX ? new Vector3(size.x, size.y / 6f, 0.07f) : new Vector3(0.07f, size.y / 6f, size.z);
                Part(PrimitiveType.Cube, forms, offset, board, formMaterial);
            }
            for (int support = -1; support <= 1; support += 2)
            {
                var location = alongX ? new Vector3(support * size.x * 0.35f, size.y * 0.5f, side * 0.25f)
                    : new Vector3(side * 0.25f, size.y * 0.5f, support * size.z * 0.35f);
                Part(PrimitiveType.Cube, forms, location, new Vector3(0.08f, size.y, 0.08f), reinforcementMaterial);
            }
        }
        for (int bar = 0; bar < 4; bar++)
        {
            float offset = (bar + 0.5f) / 4f - 0.5f;
            var point = alongX ? new Vector3(size.x * offset, size.y / 2f, 0)
                               : new Vector3(0, size.y / 2f, size.z * offset);
            Part(PrimitiveType.Cube, rebar, point, new Vector3(0.06f, size.y, 0.06f), reinforcementMaterial);
        }
        for (int row = 0; row < 6; row++)
        {
            float y = size.y * (row + 0.5f) / 6f;
            Part(PrimitiveType.Cube, rebar, new Vector3(0f, y, 0f),
                alongX ? new Vector3(size.x, 0.05f, 0.05f) : new Vector3(0.05f, 0.05f, size.z),
                reinforcementMaterial);
        }
        for (int chair = -1; chair <= 1; chair += 2)
            Part(PrimitiveType.Cube, rebar,
                alongX ? new Vector3(chair * size.x * 0.3f, 0.05f, 0f)
                    : new Vector3(0f, 0.05f, chair * size.z * 0.3f),
                new Vector3(0.15f, 0.1f, 0.15f), wallMaterial);
        var concrete = Part(PrimitiveType.Cube, root, Vector3.zero, size, wallMaterial);
        return new WallPanel { Root = root, Forms = forms, Rebar = rebar, Concrete = concrete };
    }

    void Wall(FleetSite site, FleetTask task, float x, float z, float sx, float sz, float height)
    {
        if (state.schema < 6) return;
        var panels = wallPanels[task.id];
        bool alongX = sx > sz;
        var size = alongX ? new Vector3(sx / PanelsPerWall - 0.03f, height, 0.3f)
                          : new Vector3(0.3f, height, sz / PanelsPerWall - 0.03f);
        float formProgress = task.phase == "formwork" ? task.phase_progress : 1f;
        float rebarProgress = task.phase == "formwork" ? 0f : task.phase == "reinforcement" ? task.phase_progress : 1f;
        bool complete = task.phase == "complete";
        for (int i = 0; i < PanelsPerWall; i++)
        {
            float offset = (i + 0.5f) / PanelsPerWall - 0.5f;
            var basePosition = Rotate(site, new Vector3(x + (alongX ? sx * offset : 0f), 0f,
                                           z + (alongX ? 0f : sz * offset)));
            if (panels[i] == null)
                panels[i] = CreateWallPanel(basePosition, size, site.rotation, alongX);
            var panel = panels[i];
            panel.Forms.gameObject.SetActive(!complete && formProgress * PanelsPerWall > i);
            float installedRebar = Mathf.Clamp01(rebarProgress * PanelsPerWall - i);
            panel.Rebar.gameObject.SetActive(!complete && installedRebar > 0f);
            panel.Rebar.localScale = new Vector3(1f, installedRebar, 1f);
            float fill = task.poured_sections != null && i < task.poured_sections.Length
                ? Mathf.Clamp01(task.poured_sections[i]) : 0f;
            panel.Concrete.gameObject.SetActive(fill > 0f);
            panel.Concrete.localScale = new Vector3(size.x, Mathf.Max(0.001f, size.y * fill), size.z);
            panel.Concrete.localPosition = new Vector3(0f, size.y * fill / 2f, 0f);
        }
        bool manual = state.manual != null && state.manual.unit == task.machine;
        Visual machine;
        if (task.phase == "pour" && task.status == "running" && visuals.TryGetValue(task.machine, out machine))
        {
            var target = manual ? new Vector3(state.manual.tool_x, state.manual.tool_y, state.manual.tool_z)
                : new Vector3(task.work_x, height + 0.5f, task.work_z);
            if (!manual)
            {
                var boomTarget = machine.Root.InverseTransformPoint(target + Vector3.up * 1.5f);
                var direction = boomTarget - machine.Boom.localPosition;
                if (direction.sqrMagnitude > 0.001f)
                {
                    machine.Boom.localRotation = Quaternion.LookRotation(direction);
                    machine.Boom.localScale = new Vector3(1f, 1f, direction.magnitude / 3.8f);
                }
            }
            machine.Cable.positionCount = 2;
            machine.Cable.SetPositions(new[] { machine.Boom.TransformPoint(0f, 0f, 3.8f), target });
        }
    }

    // ---------- HUD ----------

    static Color StatusColor(string status)
    {
        switch (status)
        {
            case "working": return new Color(0.45f, 0.95f, 0.55f);
            case "travelling":
            case "returning": return new Color(0.45f, 0.75f, 1f);
            case "broken": return new Color(1f, 0.38f, 0.33f);
            case "faulted": return new Color(1f, 0.72f, 0.2f);
            case "scanning":
            case "flying":
            case "waiting": return new Color(0.3f, 0.95f, 1f);
            case "blocked": return new Color(1f, 0.72f, 0.2f);
            default: return new Color(0.62f, 0.68f, 0.7f);
        }
    }

    void Fill(Rect r, Color c)
    {
        var old = GUI.color;
        GUI.color = c;
        GUI.DrawTexture(r, white);
        GUI.color = old;
    }

    void Text(Rect r, string s, Color? color = null, bool strong = false, TextAnchor anchor = TextAnchor.UpperLeft, int size = 14)
    {
        var style = strong ? bold : label;
        style.alignment = anchor;
        style.fontSize = size;
        var old = style.normal.textColor;
        if (color.HasValue) style.normal.textColor = color.Value;
        GUI.Label(r, s, style);
        style.normal.textColor = old;
        style.fontSize = 14;
    }

    void OnGUI()
    {
        if (!Active) return;
        PlanTextFocused = false;
        if (label == null)
        {
            white = Texture2D.whiteTexture;
            label = new GUIStyle(GUI.skin.label) { fontSize = 14, wordWrap = false };
            label.normal.textColor = Color.white;
            bold = new GUIStyle(label) { fontStyle = FontStyle.Bold };
            button = new GUIStyle(GUI.skin.button) { fontSize = 12, fontStyle = FontStyle.Bold };
            faultButton = new GUIStyle(button) { fontSize = 11, padding = new RectOffset(2, 2, 2, 2) };
            selectButton = new GUIStyle(GUI.skin.button) { fontSize = 11, fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleLeft, padding = new RectOffset(4, 2, 1, 1) };
        }
        scale = Mathf.Max(0.5f, Mathf.Min(Screen.width / 1440f, Screen.height / 900f));
        vw = Screen.width / scale;
        vh = Screen.height / scale;
        GUI.matrix = Matrix4x4.Scale(new Vector3(scale, scale, 1));
        var panel = new Color(0.06f, 0.08f, 0.09f, 0.72f);
        var muted = new Color(0.62f, 0.68f, 0.7f);
        var green = new Color(0.45f, 0.95f, 0.55f);
        var amber = new Color(1f, 0.72f, 0.2f);
        if (state == null)
        {
            Text(new Rect(0, vh * 0.45f, vw, 30), "Connecting to fleet service...", amber, true, TextAnchor.MiddleCenter);
            return;
        }

        if (!firstPerson && !chaseView && Cam != null) DrawOverheadDroneHud();
        if (OwnControl)
        {
            DrawManualPanel(panel, muted, amber);
            if (showManualSchedule) DrawSchedule(panel, muted, green, amber);
        }
        else
        {
            DrawFleet(panel, muted, green, amber);
            DrawPlan(panel, muted, amber);
            DrawSchedule(panel, muted, green, amber);
        }
        DrawLabels();
        DrawSensors(panel, muted);
    }

    void DrawOverheadDroneHud()
    {
        var area = new Rect(414f, 112f, vw - 828f, vh - 332f);
        if (area.width < 220f || area.height < 180f) return;
        var tint = new Color(0.7f, 0.95f, 0.9f, 0.5f);
        const float bracket = 22f;
        foreach (float x in new[] { area.x, area.xMax })
            foreach (float y in new[] { area.y, area.yMax })
            {
                Fill(new Rect(x == area.x ? x : x - bracket, y, bracket, 1f), tint);
                Fill(new Rect(x, y == area.y ? y : y - bracket, 1f, bracket), tint);
            }

        float centerX = area.center.x, centerY = area.center.y;
        Fill(new Rect(centerX - 18f, centerY, 12f, 1f), tint);
        Fill(new Rect(centerX + 6f, centerY, 12f, 1f), tint);
        Fill(new Rect(centerX, centerY - 18f, 1f, 12f), tint);
        Fill(new Rect(centerX, centerY + 6f, 1f, 12f), tint);
        Text(new Rect(area.x, area.y + 8f, area.width, 20f), "OVERHEAD / VIRTUAL DRONE", tint,
            true, TextAnchor.UpperCenter, 11);

        float heading = Cam.transform.eulerAngles.y;
        float compassWidth = Mathf.Min(300f, area.width - 48f);
        float compassY = area.y + 53f;
        for (int offset = -60; offset <= 60; offset += 15)
        {
            float x = centerX + offset / 120f * compassWidth;
            int bearing = Mathf.RoundToInt(Mathf.Repeat(heading + offset, 360f));
            Fill(new Rect(x, compassY, 1f, offset % 30 == 0 ? 8f : 4f), tint);
            if (offset % 30 == 0)
                Text(new Rect(x - 20f, compassY - 18f, 40f, 16f), bearing.ToString("000"), tint,
                    false, TextAnchor.UpperCenter, 10);
        }
        Fill(new Rect(centerX - 3f, compassY + 12f, 6f, 2f), tint);

        var position = Cam.transform.position;
        float ground = Ground != null ? Ground.HeightAt(position) : 0f;
        Text(new Rect(area.x + 10f, area.yMax - 48f, area.width - 20f, 20f),
            "HDG " + heading.ToString("000") + "   AGL " + Mathf.Max(0f, position.y - ground).ToString("0.0")
            + " m   FOV " + Cam.fieldOfView.ToString("0") + " deg", tint, false, TextAnchor.UpperCenter, 11);
        Text(new Rect(area.x + 10f, area.yMax - 26f, area.width - 20f, 20f),
            "X " + position.x.ToString("0.0") + "   Z " + position.z.ToString("0.0")
            + "   SIMULATED VIEW / NOT A LIVE FEED", tint, false, TextAnchor.UpperCenter, 10);
    }

    void DrawSensors(Color panel, Color muted)
    {
        var r = SensorPanel;
        Fill(r, panel);
        Text(new Rect(r.x + 12, r.y + 6, r.width - 24, 20), "SENSOR OVERLAYS / " + selectedSite + " / SIMULATED", null, true, TextAnchor.UpperLeft, 12);
        string[] names = { "OFF", "LiDAR-STYLE", "ELEVATION", "GRADE ERROR", "ROLLER PASSES" };
        float width = (r.width - 24) / names.Length;
        for (int i = 0; i < names.Length; i++)
            if (GUI.Button(new Rect(r.x + 12 + i * width, r.y + 30, width - 4, 26),
                (overlayMode == i ? "> " : "") + names[i], faultButton)) overlayMode = i;
        string legend = overlayMode == 1 || overlayMode == 2 ? "Cyan: -0.90 m design | amber: original grade (0 m)"
            : overlayMode == 3 ? "Green: <=50 mm | yellow: <=150 mm | red: >150 mm from design"
            : overlayMode == 4 ? "Red: 0 passes | green: >=3 passes; NOT density acceptance"
            : "Select an overlay; change the selected building in BUILDING PLAN.";
        Text(new Rect(r.x + 12, r.y + 62, r.width - 24, 18), legend, muted, false, TextAnchor.UpperLeft, 11);
        Text(new Rect(r.x + 12, r.y + 82, r.width - 24, 18), "Live terrain-derived demo; not real LiDAR or measured sensor data.", muted, false, TextAnchor.UpperLeft, 10);
        int ready = state.lights == null ? 0 : Array.FindAll(state.lights, light => light.status == "deployed").Length;
        Text(new Rect(r.x + 12, r.y + 101, r.width - 24, 18),
            "DR-1: excavation/topo | DR-2: precision grade | towers " + ready + "/4 erected", muted, false, TextAnchor.UpperLeft, 10);
    }

    void DrawFleet(Color panel, Color muted, Color green, Color amber)
    {
        var r = FleetPanel;
        Fill(r, panel);
        bool stale = Time.realtimeSinceStartup - lastFleetReceived > 2f;
        Text(new Rect(r.x + 14, r.y + 8, 210, 24), "FLEET  (" + state.machines.Length + " machines)", null, true);
        string link = stale ? "LINK STALE" : fleetRoundTripMs < 0f ? "SIMULATED"
            : "HTTP " + fleetRoundTripMs.ToString("0") + " ms";
        Text(new Rect(r.x + 228, r.y + 8, 130, 24), link, stale || fleetRoundTripMs > 250f ? amber : muted,
            true, TextAnchor.UpperRight, 11);
        if (state.schema < 7)
            Text(new Rect(r.x + 14, r.yMax - 52, 350, 20), "Restart simulator for drones and light towers.", amber, true, TextAnchor.UpperLeft, 10);
        if (!string.IsNullOrEmpty(selectedMachine))
        {
            if (IsDrone(selectedMachine) || selectedMachine.StartsWith("HW-", StringComparison.Ordinal))
                DrawOtherUnitDetails(r, muted, amber);
            else DrawMachineDetails(r, muted, amber);
            DrawTakeoverButtons(r, amber);
            return;
        }
        if (showWorkers)
        {
            DrawWorkerRoster(r, muted);
            return;
        }
        float y = r.y + 40;
        foreach (var m in state.machines)
        {
            var color = StatusColor(m.status);
            Fill(new Rect(r.x + 14, y + 2, 6, 40), color);
            if (GUI.Button(new Rect(r.x + 26, y, 185, 20), m.id + "  " + m.label, selectButton))
                selectedMachine = m.id;
            string task = string.IsNullOrEmpty(m.task) ? "" : TaskName(m.task);
            string detail = m.status == "blocked" ? "BLOCKED: " + m.blocked_by
                : m.status.ToUpper() + (task != "" ? "  " + task : "");
            Text(new Rect(r.x + 26, y + 20, 190, 20), detail, color, false,
                TextAnchor.UpperLeft, 11);
            float bx = r.x + 222;
            GUI.enabled = !busy && state.schema >= 2;
            if (m.fault <= 0f)
            {
                if (GUI.Button(new Rect(bx, y + 2, 140, 20), "DEGRADE", faultButton)) SendFault(m.id, 0.5f, m.id + " stopped for repair.");
                if (GUI.Button(new Rect(bx, y + 23, 68, 20), "BREAK", faultButton)) SendFault(m.id, 1f, m.id + " broke down.");
                if (GUI.Button(new Rect(bx + 72, y + 23, 68, 20), "COMMS", faultButton)) SendFault(m.id, 1f, m.id + " comms fault.", "comms");
            }
            else if (GUI.Button(new Rect(bx, y + 8, 140, 26), "REPAIR", button)) SendFault(m.id, 0f, m.id + " repaired.");
            GUI.enabled = true;
            y += 50;
        }
        foreach (var drone in state.drones)
        {
            var droneColor = StatusColor(drone.state);
            Fill(new Rect(r.x + 14, y + 2, 6, 36), droneColor);
            if (GUI.Button(new Rect(r.x + 26, y, 330, 20), drone.id + "  " + drone.role, selectButton)) selectedMachine = drone.id;
            Text(new Rect(r.x + 26, y + 20, 330, 20), drone.state.ToUpper() + (string.IsNullOrEmpty(drone.task) ? "" : "  " + TaskName(drone.task))
                + (drone.alt > 1f ? "  alt " + drone.alt.ToString("0") + " m" : ""), droneColor, false, TextAnchor.UpperLeft, 10);
            y += 46;
        }
        GUI.enabled = !busy;
        if (GUI.Button(new Rect(r.x + 14, y, 170, 28), "INJECT DEFECT", button))
            SendJob("defect", "Next survey will find a defect.");
        GUI.enabled = state.survey != null && state.survey.id > 0;
        if (GUI.Button(new Rect(r.x + 192, y, 170, 28), "VIEW GRADE ERROR", button))
        {
            selectedSite = state.survey.site;
            sitePage = Mathf.Max(0, Array.FindIndex(state.sites, site => site.id == selectedSite) / 4);
            overlayMode = 3;
        }
        GUI.enabled = true;
        int available = state.workers == null ? 0 : Array.FindAll(state.workers, w => w.state == "idle").Length;
        if (GUI.Button(new Rect(r.x + 14, r.yMax - 30, 170, 24), "WORKERS  " + available + "/5 idle", selectButton))
            showWorkers = true;
        Text(new Rect(r.x + 192, r.yMax - 28, 170, 22), "Click any unit to view/control", muted, false, TextAnchor.UpperLeft, 10);
    }

    void DrawMachineDetails(Rect r, Color muted, Color amber)
    {
        if (GUI.Button(new Rect(r.x + 14, r.y + 38, 150, 26), "< BACK TO FLEET", faultButton))
        {
            selectedMachine = "";
            return;
        }
        var m = Array.Find(state.machines, machine => machine.id == selectedMachine);
        if (m == null)
        {
            Text(new Rect(r.x + 14, r.y + 78, 340, 24), "Machine unavailable", amber, true);
            return;
        }
        float y = r.y + 78;
        Text(new Rect(r.x + 14, y, 340, 22), m.id + "  " + m.label + "  " + m.status.ToUpper(), StatusColor(m.status), true);
        y += 30;
        Text(new Rect(r.x + 14, y, 340, 22), "Task: " + (string.IsNullOrEmpty(m.task) ? "none" : TaskName(m.task)), null, false);
        y += 27;
        Text(new Rect(r.x + 14, y, 340, 22), "Position: " + m.x.ToString("0.0") + ", " + m.z.ToString("0.0")
            + " m    Heading: " + m.yaw.ToString("0") + " deg", null, false);
        y += 27;
        Text(new Rect(r.x + 14, y, 340, 22), "Fault: " + (m.fault * 100f).ToString("0")
            + "% " + (m.fault_kind ?? "") + "    Nominal efficiency: " + (m.eff * 100f).ToString("0") + "%", null, false);
        y += 27;
        var data = m.telemetry;
        if (data == null)
        {
            Text(new Rect(r.x + 14, y, 340, 22), "Telemetry unavailable", amber, true);
            return;
        }
        Text(new Rect(r.x + 14, y, 340, 22), "Travel speed: " + data.speed_mps.ToString("0.0")
            + " m/s    Distance: " + data.distance_m.ToString("0.0") + " m", null, false);
        y += 27;
        Text(new Rect(r.x + 14, y, 340, 22), "Simulated drive load: " + data.drive_load_pct.ToString("0")
            + "%    Work load: " + data.work_load_pct.ToString("0") + "%", null, false);
        y += 27;
        Text(new Rect(r.x + 14, y, 340, 22), "Work status: " + (string.IsNullOrEmpty(data.task_status) ? "none" : data.task_status)
            + "  " + (data.task_progress * 100f).ToString("0") + "%", null, false);
        y += 27;
        Text(new Rect(r.x + 14, y, 340, 22), "Clearance radius: " + data.clearance_radius_m.ToString("0.0") + " m",
            null, false);
        y += 27;
        Text(new Rect(r.x + 14, y, 340, 22), "Blocked by: " + (string.IsNullOrEmpty(m.blocked_by) ? "none" : m.blocked_by),
            string.IsNullOrEmpty(m.blocked_by) ? muted : amber, false);
        y += 30;
        string nearest = "";
        float distance = float.PositiveInfinity;
        foreach (var other in state.machines)
        {
            if (other.id == m.id) continue;
            float d = Vector2.Distance(new Vector2(m.x, m.z), new Vector2(other.x, other.z));
            if (d < distance) { distance = d; nearest = other.id; }
        }
        if (state.workers != null)
            foreach (var other in state.workers)
            {
                float d = Vector2.Distance(new Vector2(m.x, m.z), new Vector2(other.x, other.z));
                if (d < distance) { distance = d; nearest = other.id; }
            }
        var worker = state.workers == null ? null : Array.Find(state.workers, item => item.machine == m.id);
        Text(new Rect(r.x + 14, y, 340, 40), (worker == null ? "No worker assigned" : worker.id + " " + worker.state
            + " " + (worker.repair * 100f).ToString("0") + "% " + worker.blocked_by)
            + "\n" + (string.IsNullOrEmpty(nearest) ? "No other ground units" : "Nearest " + nearest + ": "
                + distance.ToString("0.0") + " m center-to-center")
            + " (sim); " + data.sample_time.ToString("0.0") + " s.", muted, false, TextAnchor.UpperLeft, 10);
        if (Time.realtimeSinceStartup - lastFleetReceived > 2f)
            Text(new Rect(r.x + 14, r.yMax - 48, 340, 22), "Link stale: values may be out of date.", amber, true, TextAnchor.UpperLeft, 11);
    }

    string TaskName(string id)
    {
        foreach (var t in state.tasks) if (t.id == id) return t.name;
        return id;
    }

    void DrawPlan(Color panel, Color muted, Color amber)
    {
        var r = PlanPanel;
        Fill(r, panel);
        int maxSites = state.max_sites > 0 ? state.max_sites : 4;
        Text(new Rect(r.x + 14, r.y + 8, 320, 22), "BUILDING PLAN  (" + state.sites.Length + "/" + maxSites + ")", null, true);
        int selectedIndex = Array.FindIndex(state.sites, s => s.id == selectedSite);
        sitePage = Mathf.Max(0, selectedIndex / 4);
        GUI.enabled = selectedIndex > 0;
        if (GUI.Button(new Rect(r.x + 14, r.y + 34, 30, 25), "<", button))
        {
            selectedSite = state.sites[--selectedIndex].id;
            sitePage = selectedIndex / 4;
        }
        GUI.enabled = true;
        float sx = r.x + 48;
        for (int i = sitePage * 4; i < Mathf.Min(state.sites.Length, sitePage * 4 + 4); i++)
        {
            var site = state.sites[i];
            if (GUI.Button(new Rect(sx, r.y + 34, 58, 25), site.id, site.id == selectedSite ? faultButton : button))
                selectedSite = site.id;
            sx += 62;
        }
        GUI.enabled = selectedIndex >= 0 && selectedIndex + 1 < state.sites.Length;
        if (GUI.Button(new Rect(r.x + 300, r.y + 34, 30, 25), ">", button))
        {
            selectedSite = state.sites[++selectedIndex].id;
            sitePage = selectedIndex / 4;
        }
        GUI.enabled = true;
        if (state.sites.Length == 0) Text(new Rect(sx, r.y + 38, 300, 20), "No buildings planned", muted, false, TextAnchor.UpperLeft, 11);
        Text(new Rect(r.x + 14, r.y + 66, 104, 18), "WIDTH (m)", muted, true, TextAnchor.UpperLeft, 11);
        Text(new Rect(r.x + 127, r.y + 66, 104, 18), "LENGTH (m)", muted, true, TextAnchor.UpperLeft, 11);
        Text(new Rect(r.x + 240, r.y + 66, 110, 18), "WALL HEIGHT", muted, true, TextAnchor.UpperLeft, 11);
        GUI.enabled = !busy && state.schema >= 2;
        GUI.SetNextControlName("site-width");
        widthText = GUI.TextField(new Rect(r.x + 14, r.y + 86, 100, 26), widthText);
        GUI.SetNextControlName("site-length");
        lengthText = GUI.TextField(new Rect(r.x + 127, r.y + 86, 100, 26), lengthText);
        GUI.SetNextControlName("site-height");
        heightText = GUI.TextField(new Rect(r.x + 240, r.y + 86, 100, 26), heightText);
        string focusedControl = GUI.GetNameOfFocusedControl();
        PlanTextFocused = focusedControl == "site-width" || focusedControl == "site-length" || focusedControl == "site-height";
        GUI.enabled = GUI.enabled && state.sites.Length < maxSites;
        if (GUI.Button(new Rect(r.x + 14, r.y + 122, 160, 28), pickingSite ? "CANCEL PICK" : "PLACE BUILDING", button))
        {
            float width, length, height;
            if (pickingSite) pickingSite = false;
            else if (!TryDimensions(out width, out length, out height))
                message = "Width/length: 8-36 m; wall height: 2-10 m.";
            else { pickingSite = true; message = "Click the field to place the building."; }
        }
        GUI.enabled = !busy && state.schema >= 2 && !state.running && state.elapsed <= 0f && state.sites.Length > 0;
        if (GUI.Button(new Rect(r.x + 180, r.y + 122, 80, 28), "REMOVE", faultButton))
            SendPlan(new SitePlanRequest { action = "remove", site = selectedSite });
        if (GUI.Button(new Rect(r.x + 266, r.y + 122, 80, 28), "CLEAR", faultButton))
            SendPlan(new SitePlanRequest { action = "clear" });
        GUI.enabled = true;
        var selected = Array.Find(state.sites, s => s.id == selectedSite);
        string info = selected == null ? "Choose dimensions, then place on the field."
            : selected.id + ": " + selected.width.ToString("0.#") + " x " + selected.length.ToString("0.#")
              + " m, walls " + selected.height.ToString("0.#") + " m";
        Text(new Rect(r.x + 14, r.y + 158, 340, 20), info, null, false, TextAnchor.UpperLeft, 11);
        Text(new Rect(r.x + 14, r.y + 179, 340, 18), "Q/E rotate " + planRotation.ToString("0") + " deg while placing; Esc cancels.", muted, false, TextAnchor.UpperLeft, 11);
        if (state.schema < 2)
            Text(new Rect(r.x + 14, r.y + 199, 346, 18), "Restart simulator to enable updated planner and workers.", amber, false, TextAnchor.UpperLeft, 10);
        else if (pickingSite && !string.IsNullOrEmpty(previewKey))
            Text(new Rect(r.x + 14, r.y + 199, 346, 18), previewMessage,
                previewStatus == PreviewStatus.Valid ? new Color(0.45f, 0.95f, 0.55f) : amber,
                false, TextAnchor.UpperLeft, 10);
        else if (!string.IsNullOrEmpty(message))
            Text(new Rect(r.x + 14, r.y + 199, 346, 18), message, amber, false, TextAnchor.UpperLeft, 10);
        else
            Text(new Rect(r.x + 14, r.y + 199, 346, 18), "WASD / arrows pan; right-drag orbits; scroll zooms.", muted, false, TextAnchor.UpperLeft, 10);
    }

    void DrawSchedule(Color panel, Color muted, Color green, Color amber)
    {
        var r = SchedulePanel;
        Fill(r, panel);
        Text(new Rect(r.x + 14, r.y + 8, 350, 24), "JOB SCHEDULE: " + (selectedSite == "" ? "NO SITE" : selectedSite), null, true);
        Text(new Rect(r.x + 14, r.y + 34, 352, 22), state.done + " / " + state.total + " tasks   " + state.elapsed.ToString("0")
            + " s   reassigned " + state.reassignments, state.complete ? green : muted, false, TextAnchor.UpperLeft, 13);
        var sv = state.survey;
        if (sv != null && sv.id > 0)
        {
            bool pass = sv.verdict == "PASS";
            Text(new Rect(r.x + 14, r.y + 54, 352, 22), "Latest: " + sv.name + "  " + sv.verdict + "  "
                + (sv.field_required > 0 ? sv.field_passed + "/" + sv.field_required + " field tests"
                    : (sv.within * 100f).ToString("0") + "% in tolerance"), pass ? green : new Color(1f, 0.38f, 0.33f),
                false, TextAnchor.UpperLeft, 12);
        }
        GUI.enabled = !busy && !state.running && !state.complete && state.sites.Length > 0;
        if (GUI.Button(new Rect(r.x + 14, r.y + 80, 108, 30), state.elapsed > 0 ? "RESUME" : "START JOB", button))
            SendJob("start", "Job running.");
        GUI.enabled = !busy;
        if (GUI.Button(new Rect(r.x + 128, r.y + 80, 76, 30), "RESET", button)) SendJob("reset", "Job reset.");
        bool waiting = false;
        foreach (var t in state.tasks) if (t.site == selectedSite && t.part == "signoff" && t.status == "ready") waiting = true;
        GUI.enabled = !busy && waiting;
        if (GUI.Button(new Rect(r.x + 210, r.y + 80, 156, 30), "APPROVE SIGN-OFF", button)) SendJob("approve", "Simulated earthwork handoff approved.");
        GUI.enabled = !busy && state.manual == null;
        if (GUI.Button(new Rect(r.x + 14, r.y + 116, 160, 28),
            state.speed == 4 ? "FAST FORWARD: 4x" : "FAST FORWARD: 1x", button))
        {
            int speed = state.speed == 4 ? 1 : 4;
            StartCoroutine(Post("/fleet/job", JsonUtility.ToJson(new SpeedRequest { speed = speed }),
                "Simulation speed: " + speed + "x."));
        }
        GUI.enabled = !busy && state.schema >= 2;
        if (GUI.Button(new Rect(r.x + 180, r.y + 116, 186, 28),
            state.random_faults ? "RANDOM FAULTS: ON" : "RANDOM FAULTS: OFF", faultButton))
            StartCoroutine(Post("/fleet/job", JsonUtility.ToJson(new RandomFaultRequest { enabled = !state.random_faults }),
                state.random_faults ? "Random faults disabled." : "Random faults enabled."));
        GUI.enabled = true;

        float horizon = Mathf.Max(60f, state.elapsed + 15f);
        float labelWidth = 128f, gx = r.x + 14 + labelWidth, gw = r.width - 28 - labelWidth;
        float y = r.y + 158;
        foreach (var t in state.tasks)
        {
            if (t.site != selectedSite) continue;
            if (GUI.Button(new Rect(r.x + 14, y - 2, labelWidth - 3, 20), t.name, selectButton))
            {
                selectedTask = t.id;
                evidenceScroll = Vector2.zero;
            }
            Fill(new Rect(gx, y, gw, 16), new Color(1, 1, 1, 0.07f));
            if (t.start >= 0f)
            {
                float end = t.end >= 0f ? t.end : state.elapsed;
                var bar = new Rect(gx + gw * t.start / horizon, y, Mathf.Max(2f, gw * (end - t.start) / horizon), 16);
                var color = t.status == "done" ? new Color(0.25f, 0.6f, 0.35f) : t.status == "running"
                    ? new Color(0.3f, 0.75f, 0.45f) : t.status == "inspect" || t.status == "inspecting" || t.status == "field_test"
                    ? new Color(0.2f, 0.75f, 0.85f) : new Color(0.3f, 0.5f, 0.8f);
                if (t.attempts > 0 && t.status != "done") color = new Color(0.9f, 0.55f, 0.2f);
                Fill(bar, color);
                Fill(new Rect(bar.x, bar.yMax - 3, bar.width * t.progress, 3), Color.white);
                if (t.kind == "approve" && t.status == "ready")
                    Text(new Rect(bar.x + 3, y - 1, 200, 16), "awaiting approval", null, false, TextAnchor.UpperLeft, 10);
                else if (t.status == "field_test")
                    Text(new Rect(bar.x + 3, y - 1, 200, 16), "FIELD TESTS REQUIRED", null, false, TextAnchor.UpperLeft, 10);
                else if (t.kind == "wall" && t.status != "done")
                    Text(new Rect(bar.x + 3, y - 1, 200, 16), t.phase + (string.IsNullOrEmpty(t.machine) ? "" : " " + t.machine),
                        null, false, TextAnchor.UpperLeft, 10);
                else if (!string.IsNullOrEmpty(t.machine) && t.status != "done")
                    Text(new Rect(bar.x + 3, y - 1, 90, 16), t.machine + (t.attempts > 0 ? " rework" : ""), null, false, TextAnchor.UpperLeft, 10);
            }
            else Text(new Rect(gx + 4, y - 1, 200, 16), t.status == "ready" ? (string.IsNullOrEmpty(t.note) ? "ready, waiting for machine" : t.note) : "waiting on " + string.Join(", ", t.deps),
                muted, false, TextAnchor.UpperLeft, 10);
            y += 24;
        }

        y += 5;
        var selected = Array.Find(state.tasks, task => task.id == selectedTask && task.site == selectedSite);
        Text(new Rect(r.x + 14, y, 350, 20), selected == null ? "SELECT A STEP TO REVIEW" : "STEP REVIEW: " + selected.name,
            muted, true, TextAnchor.UpperLeft, 11);
        y += 20;
        if (selected == null)
        {
            var terrain = state.terrain == null ? null : Array.Find(state.terrain, item => item.site == selectedSite);
            if (terrain == null)
                Text(new Rect(r.x + 14, y, 350, 18), "Click a step above to view its last inspection.", muted, false, TextAnchor.UpperLeft, 11);
            else
            {
                Text(new Rect(r.x + 14, y, 350, 18), "TERRAIN MODEL: " + terrain.cols + " x " + terrain.rows
                    + " cells  |  target -0.90 m", null, false, TextAnchor.UpperLeft, 11);
                Text(new Rect(r.x + 14, y + 18, 350, 18), "Cut/fill: " + terrain.cut_m3.ToString("0.0") + "/"
                    + terrain.fill_m3.ToString("0.0") + " m3  |  stockpile " + terrain.stockpile_m3.ToString("0.0") + " m3",
                    muted, false, TextAnchor.UpperLeft, 11);
                int minimum = int.MaxValue, maximum = 0;
                foreach (int passes in terrain.passes) { minimum = Mathf.Min(minimum, passes); maximum = Mathf.Max(maximum, passes); }
                Text(new Rect(r.x + 14, y + 36, 350, 18), "Roller passes: " + minimum + "-" + maximum
                    + "  |  moisture " + terrain.moisture_pct.ToString("0") + "% (sim)", muted, false, TextAnchor.UpperLeft, 11);
            }
        }
        else if (selected.review == null)
            Text(new Rect(r.x + 14, y, 350, 18), "Status: " + selected.status +
                (string.IsNullOrEmpty(selected.note) ? "  |  No inspection yet" : "  |  " + selected.note),
                muted, false, TextAnchor.UpperLeft, 11);
        else
        {
            var review = selected.review;
            bool field = review.field_required > 0;
            Text(new Rect(r.x + 14, y, 350, 18), "SIM " + review.verdict + "  attempt " + review.attempt +
                (field ? "  field tests " + review.field_passed + "/" + review.field_required + " passed"
                       : "  " + review.in_tolerance + "/" + review.samples + " in tolerance"),
                review.verdict == "PASS" ? green : amber, true, TextAnchor.UpperLeft, 11);
            Text(new Rect(r.x + 14, y + 18, 350, 18), selected.kind == "wall"
                ? "SIMULATED " + (review.phase ?? "") + " workflow check"
                : field
                ? "Roller coverage " + (review.coverage * 100f).ToString("0") + "%  |  terrain revision " + review.terrain_revision
                : "Tolerance " + review.tolerance.ToString("0.#") +
                " " + review.unit + "  |  mean/max error " + review.mean_abs.ToString("0.#") + "/" +
                review.max_abs.ToString("0.#") + " " + review.unit, null, false, TextAnchor.UpperLeft, 10);
            Text(new Rect(r.x + 14, y + 36, 350, 18), selected.kind == "wall"
                ? "Concrete " + selected.concrete_m3.ToString("0.0") + " m3 (modeled)"
                : field && state.acceptance_profile != null
                ? "SIM lab reference MDD: " + state.acceptance_profile.lab_max_dry_density_kg_m3.ToString("0") + " kg/m3"
                : string.IsNullOrEmpty(review.source)
                ? "Machine " + review.machine + "  |  surveyed at " + review.sample_time.ToString("0.0") + " s"
                : review.source + "  |  work " + (review.coverage * 100f).ToString("0") + "% / observations "
                    + (review.measurement_coverage * 100f).ToString("0") + "%", muted, false, TextAnchor.UpperLeft, 10);
        }
        y += 60;
        if (state.acceptance_profile != null)
        {
            var profile = state.acceptance_profile;
            Text(new Rect(r.x + 14, y, 350, 18), "DEMO: density >= " + profile.relative_density_min_pct.ToString("0.#")
                + "% MDD; moisture " + profile.optimum_moisture_pct.ToString("0.#") + " +/- "
                + profile.moisture_tolerance_pct.ToString("0.#") + "%", amber, false, TextAnchor.UpperLeft, 10);
            y += 18;
            var handoff = state.handoffs == null ? null : Array.Find(state.handoffs, item => item.site == selectedSite);
            if (handoff != null)
                Text(new Rect(r.x + 14, y, 218, 18), "HANDOFF: " + handoff.status, muted, true, TextAnchor.UpperLeft, 10);
            var compact = Array.Find(state.tasks, task => task.site == selectedSite && task.kind == "compact");
            GUI.enabled = !busy && compact != null && compact.attempts > 0
                && (compact.status == "ready" || compact.status == "assigned");
            if (GUI.Button(new Rect(r.x + 238, y, 128, 18), "CONDITION SOIL", faultButton))
                SendJob("condition", "Demo moisture reset; recompaction required.");
            GUI.enabled = true;
            y += 20;
            var review = selected == null ? null : selected.review;
            bool concreteReviews = selected != null && selected.kind == "wall" && selected.phase_reviews != null;
            int count = concreteReviews ? selected.phase_reviews.Length : review == null ? 0 : review.field_tests != null && review.field_tests.Length > 0
                ? review.field_tests.Length : review.checkpoints == null ? 0 : review.checkpoints.Length;
            evidenceScroll = GUI.BeginScrollView(new Rect(r.x + 14, y, 352, 48), evidenceScroll,
                new Rect(0, 0, 330, Mathf.Max(44, count * 18)));
            if (count == 0)
                Text(new Rect(0, 0, 330, 40), selected != null && selected.status == "field_test"
                    ? selected.note : "Select a step for simulated measurement records.", muted, false, TextAnchor.UpperLeft, 10);
            for (int i = 0; i < count; i++)
            {
                string text;
                if (concreteReviews)
                {
                    var check = selected.phase_reviews[i];
                    text = "SIM " + check.phase + " " + check.verdict + " at " + check.sample_time.ToString("0.0") + " s";
                }
                else if (review.field_tests != null && review.field_tests.Length > 0)
                {
                    var test = review.field_tests[i];
                    text = test.verdict == "UNKNOWN" ? test.technician + " UNKNOWN: measurement unavailable"
                        : test.technician + " " + test.verdict + "  " + test.relative_density_pct.ToString("0.0")
                        + "% MDD / " + test.moisture_pct.ToString("0.0") + "% water  @ "
                        + test.x.ToString("0.0") + "," + test.z.ToString("0.0");
                }
                else
                {
                    var check = review.checkpoints[i];
                    text = check.verdict == "UNKNOWN" ? "RTK UNKNOWN: measurement unavailable"
                        : "RTK " + check.verdict + "  " + check.error_mm.ToString("0.0") + " mm  @ "
                        + check.x.ToString("0.0") + "," + check.z.ToString("0.0");
                }
                Text(new Rect(0, i * 18, 330, 18), text, muted, false, TextAnchor.UpperLeft, 10);
            }
            GUI.EndScrollView();
            y += 50;
        }
        Text(new Rect(r.x + 14, y, 350, 20), "EVENT LOG", muted, true, TextAnchor.UpperLeft, 12);
        y += 22;
        for (int i = state.events.Length - 1; i >= 0 && i >= state.events.Length - 2; i--)
        {
            Text(new Rect(r.x + 14, y, 352, 18), state.events[i], i == state.events.Length - 1 ? (Color?)null : muted,
                false, TextAnchor.UpperLeft, 11);
            y += 18;
        }
        if (!string.IsNullOrEmpty(message))
            Text(new Rect(r.x + 14, r.yMax - 26, 352, 20), message, amber, false, TextAnchor.UpperLeft, 12);
    }

    void DrawLabels()
    {
        if (Cam == null) return;
        foreach (var m in state.machines)
        {
            Visual v;
            if (!visuals.TryGetValue(m.id, out v)) continue;
            var screen = Cam.WorldToScreenPoint(v.Root.position + Vector3.up * 3.8f);
            if (screen.z < 0) continue;
            float x = screen.x / scale, y = (Screen.height - screen.y) / scale;
            var color = StatusColor(m.status);
            Fill(new Rect(x - 34, y - 11, 68, 20), new Color(0, 0, 0, 0.55f));
            Fill(new Rect(x - 34, y - 11, 4, 20), color);
            if (!OwnControl && GUI.Button(new Rect(x - 28, y - 10, 62, 18), m.id, selectButton)) selectedMachine = m.id;
        }
        if (state.workers != null)
            foreach (var worker in state.workers)
            {
                Visual visual;
                if (!workerVisuals.TryGetValue(worker.id, out visual)) continue;
                var screen = Cam.WorldToScreenPoint(visual.Root.position + Vector3.up * 2.3f);
                if (screen.z < 0f) continue;
                float x = screen.x / scale, y = (Screen.height - screen.y) / scale;
                if (!OwnControl && GUI.Button(new Rect(x - 55, y - 10, 110, 20), worker.id + " " + worker.state.ToUpper(),
                    selectButton)) selectedMachine = worker.id;
            }
        foreach (var site in state.sites)
        {
            var screen = Cam.WorldToScreenPoint(new Vector3(site.x, 0.3f, site.z));
            if (screen.z < 0f) continue;
            float x = screen.x / scale, y = (Screen.height - screen.y) / scale;
            var color = site.id == selectedSite ? new Color(1f, 0.85f, 0.35f) : Color.white;
            if (!OwnControl) Text(new Rect(x - 60, y - 12, 120, 22), site.id + "  " + site.width.ToString("0.#") + " x "
                + site.length.ToString("0.#") + " m", color, true, TextAnchor.MiddleCenter, 11);
        }
        foreach (var drone in state.drones)
        {
            DroneVisual visual;
            if (!droneVisuals.TryGetValue(drone.id, out visual)) continue;
            var d = Cam.WorldToScreenPoint(visual.Root.position + Vector3.up * 0.9f);
            if (d.z <= 0f) continue;
            float dx = d.x / scale, dy = (Screen.height - d.y) / scale;
            Fill(new Rect(dx - 34, dy - 11, 68, 20), new Color(0, 0, 0, 0.55f));
            if (!OwnControl && GUI.Button(new Rect(dx - 34, dy - 10, 68, 18), drone.id, selectButton)) selectedMachine = drone.id;
        }
    }
}
