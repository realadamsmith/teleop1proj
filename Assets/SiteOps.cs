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
public class MachineTelemetry
{
    public float sample_time, speed_mps, distance_m, drive_load_pct, work_load_pct, clearance_radius_m, task_progress;
    public string task_status;
}

[Serializable]
public class FleetMachine
{
    public string id, type, label, status, task, blocked_by, fault_kind;
    public float x, z, yaw, fault, eff;
    public MachineTelemetry telemetry;
}

[Serializable]
public class FleetWorker
{
    public string id, state, machine, blocked_by;
    public float x, z, yaw, repair;
}

[Serializable]
public class FleetReview
{
    public string verdict, unit, machine;
    public int attempt, samples, in_tolerance;
    public float sample_time, tolerance, within, mean_abs, max_abs;
    public bool defect;
}

[Serializable]
public class FleetTask
{
    public string id, site, part, name, kind, status, machine, note;
    public int attempts;
    public string[] deps;
    public float x, z, duration, progress, start, end, shown;
    public FleetReview review;
}

[Serializable]
public class FleetDrone
{
    public string state, task;
    public float x, z, alt, scan, x0, z0, x1, z1;
}

[Serializable]
public class FleetSurvey
{
    public int id, attempt, cols, rows;
    public string task, site, name, unit, verdict;
    public float tolerance, within;
    public bool defect;
    public int[] cells;
}

[Serializable]
public class FleetState
{
    public bool running, complete, random_faults;
    public string session;
    public float elapsed;
    public int done, total, reassignments, revision, speed, schema;
    public FleetSite[] sites;
    public string[] events;
    public FleetMachine[] machines;
    public FleetWorker[] workers;
    public FleetTask[] tasks;
    public FleetDrone drone;
    public FleetSurvey survey;
}

[Serializable] class JobRequest { public string action, site; }
[Serializable] class SpeedRequest { public string action = "speed"; public int speed; }
[Serializable] class RandomFaultRequest { public string action = "random_faults"; public bool enabled; }
[Serializable] class MachineFaultRequest { public string machine, kind; public float severity; }
[Serializable] class SitePlanRequest { public string action, site; public float x, z, width, length, height, rotation; }
[Serializable] class SiteError { public string error; }
[Serializable] class SiteValidation { public bool valid; }

// Multi-machine construction view: fleet, building pad stages, Gantt schedule and operator fault tools.
public sealed class SiteOps : MonoBehaviour
{
    const string Endpoint = "http://127.0.0.1:8765";
    const float PitDepth = 0.9f;

    public bool Active { get; private set; }
    public Action<bool> OnToggled;
    public GroundPatch Ground;
    public Camera Cam;

    FleetState state;
    float lastPoll;
    string message = "";
    bool busy;

    sealed class Visual
    {
        public Transform Root, Boom, Stick, Bucket, Blade, Hazard;
        public Renderer HazardRenderer;
        public LineRenderer Cable;
        public string Type;
        public Vector3 From, To;
        public float FromYaw, ToYaw;
    }

    sealed class WallPanel
    {
        public Rigidbody Body, Hook;
        public SpringJoint Sling;
        public Vector3 HookTarget;
    }

    const int PanelsPerWall = 4;
    readonly Dictionary<string, Visual> visuals = new Dictionary<string, Visual>();
    readonly Dictionary<string, Visual> workerVisuals = new Dictionary<string, Visual>();
    readonly Dictionary<string, Transform> stages = new Dictionary<string, Transform>();
    readonly Dictionary<string, WallPanel[]> wallPanels = new Dictionary<string, WallPanel[]>();
    readonly Dictionary<string, Transform> siteRoots = new Dictionary<string, Transform>();
    Transform visualRoot;
    Material wallMaterial, gradedMaterial, compactedMaterial, stakeMaterial;
    float lastElapsed = -1f;
    bool built;
    Transform droneRoot;
    readonly List<Transform> rotors = new List<Transform>();
    LineRenderer footprint, scanLine;
    Texture2D heatTexture;
    Transform heatQuad;
    int lastSurveyId;
    float heatUntil;
    Vector3 dronePosition;
    float motionStart, motionDuration = 0.2f, lastSnapshotTime;
    float lastFleetReceived = -100f;
    bool motionReady, pickingSite;
    float planRotation;
    string selectedSite = "", selectedTask = "", selectedMachine = "", widthText = "12", lengthText = "8", heightText = "2.4";
    LineRenderer planPreview;
    enum PreviewStatus { Checking, Valid, Invalid, Unavailable }
    PreviewStatus previewStatus = PreviewStatus.Checking;
    string previewKey = "", previewMessage = "";
    bool previewRequestPending;
    float lastPreviewRequest, previewCheckedAt;

    GUIStyle label, bold, button, faultButton, selectButton;
    Texture2D white;
    float scale = 1f, vw, vh;

    Rect FleetPanel => new Rect(16, 84, 372, 466);
    Rect PlanPanel => new Rect(16, FleetPanel.yMax + 8, 372, 220);
    Rect SchedulePanel => new Rect(vw - 396, 84, 380, 664);

    public bool OverHud(Vector2 p)
    {
        return Active && (FleetPanel.Contains(p) || PlanPanel.Contains(p) || SchedulePanel.Contains(p));
    }

    public void Toggle()
    {
        Active = !Active;
        if (Active) Build();
        else
        {
            pickingSite = false;
            if (Ground != null)
                for (int i = 0; i < 8; i++) Ground.SetPad(i, new Rect(), 0f);
        }
        if (visualRoot != null) visualRoot.gameObject.SetActive(Active);
        if (OnToggled != null) OnToggled(Active);
    }

    // ---------- Networking ----------

    void Update()
    {
        if (!Active) return;
        if (Time.realtimeSinceStartup - lastPoll > 0.2f)
        {
            lastPoll = Time.realtimeSinceStartup;
            StartCoroutine(Poll());
        }
        UpdateSitePicking();
        if (state != null) ApplyState(state);
        if (Ground != null) Ground.Apply();
    }

    void FixedUpdate()
    {
        if (!Active) return;
        foreach (var panels in wallPanels.Values)
            foreach (var panel in panels)
                if (panel != null && panel.Hook != null)
                    panel.Hook.MovePosition(panel.HookTarget);
    }

    IEnumerator Poll()
    {
        using (var request = UnityWebRequest.Get(Endpoint + "/fleet"))
        {
            request.timeout = 1;
            yield return request.SendWebRequest();
            if (request.result != UnityWebRequest.Result.Success) yield break;
            try { ApplyIncoming(JsonUtility.FromJson<FleetState>(request.downloadHandler.text)); }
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
            case "wall_placer": return working ? 8f : 2.6f;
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
        bool sameSession = state != null && state.session == next.session;
        if (sameSession && next.revision <= state.revision) return;
        lastFleetReceived = Time.realtimeSinceStartup;
        if (state != null && !sameSession)
        {
            EnsureSites(new FleetSite[0]);
            lastElapsed = -1f;
        }
        bool reset = !sameSession || (state != null && next.elapsed + 0.25f < state.elapsed);
        bool safe = motionReady && !reset && state != null;
        foreach (var m in next.machines)
        {
            Visual visual;
            if (!visuals.TryGetValue(m.id, out visual)) continue;
            visual.From = visual.Root.position;
            visual.FromYaw = visual.Root.eulerAngles.y;
            visual.To = new Vector3(m.x, 0f, m.z);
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
                    bool walls = Array.Exists(next.tasks, task => task.site == site.id && task.kind == "wall"
                        && (task.shown > 0f || task.status == "assigned" || task.status == "running"));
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
                        bool walls = Array.Exists(next.tasks, task => task.site == site.id && task.kind == "wall"
                            && (task.shown > 0f || task.status == "assigned" || task.status == "running"));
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
        if (next.sites.Length > 0 && !Array.Exists(next.sites, s => s.id == selectedSite))
            selectedSite = next.sites[next.sites.Length - 1].id;
        if (next.sites.Length == 0) selectedSite = "";
        else if (state != null && next.sites.Length > state.sites.Length)
            selectedSite = next.sites[next.sites.Length - 1].id;
        state = next;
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
        var orange = SiteBuilder.Mat(new Color(0.95f, 0.45f, 0.08f), 0.1f, 0.55f);
        var steel = SiteBuilder.Mat(new Color(0.18f, 0.19f, 0.2f), 0.6f, 0.4f);
        var rubber = SiteBuilder.Mat(new Color(0.06f, 0.06f, 0.065f), 0f, 0.12f);
        var glass = SiteBuilder.Mat(new Color(0.1f, 0.2f, 0.23f), 0.9f, 0.95f);
        var yellow = SiteBuilder.Mat(new Color(0.96f, 0.8f, 0.1f), 0.1f, 0.6f);
        var teal = SiteBuilder.Mat(new Color(0.1f, 0.5f, 0.6f), 0.1f, 0.6f);
        wallMaterial = SiteBuilder.Mat(new Color(0.72f, 0.72f, 0.7f), 0f, 0.2f);
        var hazard = SiteBuilder.Mat(new Color(1f, 0.2f, 0.1f), 0f, 0.8f);

        // Excavators reuse the hero rig.
        foreach (var id in new[] { "EX-1", "EX-2" })
        {
            var rig = SiteBuilder.BuildExcavator();
            rig.Root.SetParent(visualRoot, false);
            var v = new Visual { Root = rig.Root, Boom = rig.Boom, Stick = rig.Stick, Bucket = rig.Bucket, Type = "excavator" };
            visuals[id] = v;
        }
        visuals["DZ-1"] = BuildDozer(yellow, steel, rubber, glass);
        visuals["RL-1"] = BuildRoller(orange, steel, glass);
        visuals["WP-1"] = BuildWallPlacer(teal, steel, rubber);
        visuals["WP-2"] = BuildWallPlacer(teal, steel, rubber);
        visuals["WP-1"].Cable = MakeLine("WP-1 hoist", new Color(0.12f, 0.12f, 0.13f), 0.05f);
        visuals["WP-2"].Cable = MakeLine("WP-2 hoist", new Color(0.12f, 0.12f, 0.13f), 0.05f);
        foreach (var v in visuals.Values)
        {
            var lamp = Part(PrimitiveType.Sphere, v.Root, new Vector3(0, v.Type == "excavator" ? 3.1f : 2.9f, 0),
                Vector3.one * 0.5f, hazard);
            lamp.gameObject.SetActive(false);
            v.Hazard = lamp;
            v.HazardRenderer = lamp.GetComponent<Renderer>();
        }

        BuildDrone(steel, hazard);
        BuildSurveyOverlays();
        for (int i = 1; i <= 5; i++)
        {
            var root = new GameObject("Repair worker HW-" + i).transform;
            root.SetParent(visualRoot, false);
            Part(PrimitiveType.Cube, root, new Vector3(0f, 1.15f, 0f), new Vector3(0.55f, 0.75f, 0.3f), orange);
            Part(PrimitiveType.Sphere, root, new Vector3(0f, 1.72f, 0f), Vector3.one * 0.3f, steel);
            Part(PrimitiveType.Cylinder, root, new Vector3(0f, 1.9f, 0f), new Vector3(0.4f, 0.06f, 0.4f), yellow);
            for (int side = -1; side <= 1; side += 2)
            {
                Part(PrimitiveType.Cube, root, new Vector3(side * 0.15f, 0.4f, 0f), new Vector3(0.18f, 0.8f, 0.22f), steel);
                Part(PrimitiveType.Cube, root, new Vector3(side * 0.37f, 1.1f, 0f), new Vector3(0.16f, 0.7f, 0.18f), orange);
            }
            root.gameObject.SetActive(false);
            workerVisuals["HW-" + i] = new Visual { Root = root };
        }

        // Pad stages: subgrade, compaction, walls, and corner stakes.
        gradedMaterial = SiteBuilder.Mat(new Color(0.62f, 0.5f, 0.36f), 0f, 0.1f);
        compactedMaterial = SiteBuilder.Mat(new Color(0.4f, 0.37f, 0.34f), 0f, 0.3f);
        stakeMaterial = orange;
        var fieldBoundary = MakeLine("Planning field boundary", new Color(0.9f, 0.75f, 0.3f, 0.6f), 0.08f);
        SetRectangle(fieldBoundary, 0f, 0f, 180f, 180f);
        planPreview = MakeLine("Building preview", new Color(0.4f, 0.9f, 1f, 0.9f), 0.12f);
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
                    panel.Body.gameObject.SetActive(false);
                    Destroy(panel.Body.gameObject);
                    if (panel.Hook != null) Destroy(panel.Hook.gameObject);
                }
                wallPanels.Remove(key);
            }
            foreach (string part in new[] { "grade-west", "grade-east", "compact" }) stages.Remove(id + "/" + part);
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
                    Part(PrimitiveType.Cube, root,
                        Rotate(site, new Vector3(site.x + sx * (site.width / 2 + 0.5f), 0.6f,
                                    site.z + sz * (site.length / 2 + 0.5f))),
                        new Vector3(0.1f, 1.2f, 0.1f), stakeMaterial);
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

    void BuildDrone(Material body, Material light)
    {
        droneRoot = new GameObject("Survey drone").transform;
        droneRoot.SetParent(visualRoot, false);
        var shell = SiteBuilder.Mat(new Color(0.9f, 0.92f, 0.95f), 0.3f, 0.7f);
        var cyan = SiteBuilder.Mat(new Color(0.1f, 0.9f, 1f), 0f, 0.9f);
        Part(PrimitiveType.Cube, droneRoot, Vector3.zero, new Vector3(0.7f, 0.18f, 0.7f), shell);
        Part(PrimitiveType.Sphere, droneRoot, new Vector3(0, -0.15f, 0.2f), Vector3.one * 0.22f, cyan);
        for (int i = 0; i < 4; i++)
        {
            var dir = new Vector3(i % 2 == 0 ? 1 : -1, 0, i < 2 ? 1 : -1);
            Part(PrimitiveType.Cube, droneRoot, dir * 0.45f, new Vector3(0.9f, 0.05f, 0.08f), body, new Vector3(0, i % 2 == 0 ? -45 : 45, 0) * (i < 2 ? 1 : 1));
            rotors.Add(Part(PrimitiveType.Cylinder, droneRoot, dir * 0.8f + Vector3.up * 0.08f, new Vector3(0.7f, 0.01f, 0.7f), body));
        }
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
        footprint = MakeLine("Survey footprint", new Color(0.2f, 0.95f, 1f, 0.9f), 0.08f);
        scanLine = MakeLine("Survey scan line", new Color(1f, 1f, 1f, 0.9f), 0.12f);
        var quad = GameObject.CreatePrimitive(PrimitiveType.Quad);
        UnityEngine.Object.Destroy(quad.GetComponent<Collider>());
        quad.name = "Survey heat map";
        quad.transform.SetParent(visualRoot, false);
        quad.transform.localPosition = new Vector3(0, 0.06f, 0);
        quad.transform.localRotation = Quaternion.Euler(90, 0, 0);
        quad.transform.localScale = new Vector3(12f, 8f, 1f);
        var material = new Material(Shader.Find("Sprites/Default"));
        quad.GetComponent<Renderer>().sharedMaterial = material;
        heatQuad = quad.transform;
        heatQuad.gameObject.SetActive(false);
    }

    void UpdateHeatMap(FleetSurvey survey)
    {
        if (survey.id != lastSurveyId)
        {
            lastSurveyId = survey.id;
            heatUntil = Time.time + 14f;
            if (survey.cells != null && survey.cells.Length == survey.cols * survey.rows && survey.cols > 0)
            {
                if (heatTexture == null || heatTexture.width != survey.cols || heatTexture.height != survey.rows)
                {
                    heatTexture = new Texture2D(survey.cols, survey.rows, TextureFormat.RGBA32, false)
                        { filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp };
                    heatQuad.GetComponent<Renderer>().sharedMaterial.mainTexture = heatTexture;
                }
                var pixels = new Color[survey.cells.Length];
                for (int i = 0; i < pixels.Length; i++)
                {
                    int value = survey.cells[i];
                    if (value == -9999) { pixels[i] = Color.clear; continue; }
                    float ratio = Mathf.Abs(value) / Mathf.Max(1f, survey.tolerance);
                    pixels[i] = ratio <= 0.5f ? new Color(0.2f, 0.9f, 0.4f, 0.55f)
                        : ratio <= 1f ? new Color(1f, 0.8f, 0.2f, 0.6f) : new Color(1f, 0.25f, 0.2f, 0.7f);
                }
                heatTexture.SetPixels(pixels);
                heatTexture.Apply();
                var site = Array.Find(state.sites, s => s.id == survey.site);
                if (site != null)
                {
                    heatQuad.position = new Vector3(site.x, 0.06f, site.z);
                    heatQuad.rotation = Quaternion.Euler(0f, site.rotation, 0f) * Quaternion.Euler(90f, 0f, 0f);
                    heatQuad.localScale = new Vector3(site.width, site.length, 1f);
                }
            }
            else heatUntil = 0f;
        }
        heatQuad.gameObject.SetActive(Time.time < heatUntil);
    }

    void UpdateDrone(FleetDrone drone)
    {
        float k = 1f - Mathf.Exp(-10f * Time.deltaTime);
        var target = new Vector3(drone.x, drone.alt + 0.3f + 0.05f * Mathf.Sin(Time.time * 3f), drone.z);
        dronePosition = dronePosition == Vector3.zero ? target : Vector3.Lerp(dronePosition, target, k);
        droneRoot.position = dronePosition;
        foreach (var rotor in rotors) rotor.Rotate(0, 1800f * Time.deltaTime, 0);
        bool surveying = !string.IsNullOrEmpty(drone.task) && (drone.state == "scanning" || drone.state == "flying");
        if (!surveying)
        {
            footprint.positionCount = 0;
            scanLine.positionCount = 0;
            return;
        }
        var c0 = new Vector3(drone.x0, 0.1f, drone.z0);
        var c1 = new Vector3(drone.x1, 0.1f, drone.z0);
        var c2 = new Vector3(drone.x1, 0.1f, drone.z1);
        var c3 = new Vector3(drone.x0, 0.1f, drone.z1);
        var task = Array.Find(state.tasks, item => item.id == drone.task);
        var site = task == null ? null : Array.Find(state.sites, item => item.id == task.site);
        if (site != null) { c0 = Rotate(site, c0); c1 = Rotate(site, c1); c2 = Rotate(site, c2); c3 = Rotate(site, c3); }
        var d = dronePosition;
        footprint.positionCount = 11;
        footprint.SetPositions(new[] { c0, c1, c2, c3, c0, d, c1, d, c2, d, c3 });
        if (drone.state == "scanning")
        {
            float x = Mathf.Lerp(drone.x0, drone.x1, drone.scan);
            scanLine.positionCount = 2;
            var start = new Vector3(x, 0.12f, drone.z0);
            var end = new Vector3(x, 0.12f, drone.z1);
            scanLine.SetPositions(site == null ? new[] { start, end } : new[] { Rotate(site, start), Rotate(site, end) });
        }
        else scanLine.positionCount = 0;
    }

    Visual BuildDozer(Material paint, Material steel, Material rubber, Material glass)
    {
        var root = new GameObject("Dozer").transform;
        root.SetParent(visualRoot, false);
        for (int side = -1; side <= 1; side += 2)
            Part(PrimitiveType.Cube, root, new Vector3(side * 1.05f, 0.4f, 0), new Vector3(0.55f, 0.75f, 3.0f), rubber);
        Part(PrimitiveType.Cube, root, new Vector3(0, 0.95f, -0.1f), new Vector3(1.8f, 0.8f, 2.4f), paint);
        Part(PrimitiveType.Cube, root, new Vector3(0, 1.8f, -0.5f), new Vector3(1.3f, 1.0f, 1.1f), glass);
        Part(PrimitiveType.Cube, root, new Vector3(0, 2.35f, -0.5f), new Vector3(1.5f, 0.1f, 1.3f), paint);
        var blade = Part(PrimitiveType.Cube, root, new Vector3(0, 0.7f, 2.1f), new Vector3(3.0f, 0.95f, 0.2f), steel);
        for (int side = -1; side <= 1; side += 2)
            Part(PrimitiveType.Cube, root, new Vector3(side * 1.2f, 0.7f, 1.4f), new Vector3(0.12f, 0.12f, 1.4f), steel);
        return new Visual { Root = root, Blade = blade, Type = "dozer" };
    }

    Visual BuildRoller(Material paint, Material steel, Material glass)
    {
        var root = new GameObject("Roller").transform;
        root.SetParent(visualRoot, false);
        Part(PrimitiveType.Cube, root, new Vector3(0, 1.2f, 0), new Vector3(1.6f, 0.9f, 2.2f), paint);
        Part(PrimitiveType.Cube, root, new Vector3(0, 2.0f, -0.4f), new Vector3(1.2f, 0.9f, 1.0f), glass);
        Part(PrimitiveType.Cube, root, new Vector3(0, 2.5f, -0.4f), new Vector3(1.4f, 0.1f, 1.2f), paint);
        for (int end = -1; end <= 1; end += 2)
            Part(PrimitiveType.Cylinder, root, new Vector3(0, 0.75f, end * 1.45f), new Vector3(1.5f, 1.0f, 1.5f), steel,
                new Vector3(0, 0, 90));
        return new Visual { Root = root, Type = "roller" };
    }

    Visual BuildWallPlacer(Material paint, Material steel, Material rubber)
    {
        var root = new GameObject("Wall placer").transform;
        root.SetParent(visualRoot, false);
        for (int side = -1; side <= 1; side += 2)
            Part(PrimitiveType.Cube, root, new Vector3(side * 1.0f, 0.4f, 0), new Vector3(0.5f, 0.75f, 2.6f), rubber);
        Part(PrimitiveType.Cube, root, new Vector3(0, 1.0f, 0), new Vector3(1.9f, 0.7f, 2.2f), paint);
        Part(PrimitiveType.Cube, root, new Vector3(0, 2.0f, -0.6f), new Vector3(0.5f, 1.5f, 0.5f), steel);
        var boom = new GameObject("Boom").transform;
        boom.SetParent(root, false);
        boom.localPosition = new Vector3(0, 2.6f, -0.6f);
        Part(PrimitiveType.Cube, boom, new Vector3(0, 0, 1.8f), new Vector3(0.3f, 0.3f, 3.8f), steel);
        return new Visual { Root = root, Boom = boom, Type = "wall_placer" };
    }

    void ApplyState(FleetState s)
    {
        if (!built) return;
        if (lastElapsed >= 0f && s.elapsed + 0.25f < lastElapsed) ClearWallPanels();
        lastElapsed = s.elapsed;
        EnsureSites(s.sites);
        float motion = Mathf.Clamp01((Time.realtimeSinceStartup - motionStart) / motionDuration);
        float t = Time.time;
        foreach (var m in s.machines)
        {
            Visual v;
            if (!visuals.TryGetValue(m.id, out v)) continue;
            bool working = m.status == "working";
            v.Root.position = Vector3.Lerp(v.From, v.To, motion);
            v.Root.rotation = Quaternion.Euler(0, Mathf.LerpAngle(v.FromYaw, v.ToYaw, motion), 0);

            if (v.Type == "excavator")
            {
                float swing = working ? Mathf.Sin(t * 2f) : 0f;
                v.Boom.localRotation = Quaternion.Euler(-(working ? 22f + 8f * swing : 75f), 0, 0);
                v.Stick.localRotation = Quaternion.Euler(working ? 60f + 22f * Mathf.Sin(t * 2f + 1f) : 150f, 0, 0);
                v.Bucket.localRotation = Quaternion.Euler(working ? 40f + 25f * Mathf.Sin(t * 2f + 2f) : 60f, 0, 0);
            }
            else if (v.Type == "dozer")
                v.Blade.localPosition = new Vector3(0, working ? 0.45f + 0.04f * Mathf.Sin(t * 3f) : 0.9f, 2.1f);
            else if (v.Type == "wall_placer")
            {
                v.Boom.localRotation = Quaternion.Euler(working ? -8f : -75f, 0, 0);
                v.Cable.positionCount = 0;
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
                visual.Root.rotation = Quaternion.Euler(0f, Mathf.LerpAngle(visual.FromYaw, visual.ToYaw, motion), 0f);
            }

        UpdateDrone(s.drone);
        UpdateHeatMap(s.survey);
        for (int i = 0; i < s.sites.Length; i++)
        {
            var site = s.sites[i];
            float west = 0f, east = 0f;
            float hx = site.width / 2f, hz = site.length / 2f;
            foreach (var task in s.tasks)
            {
                if (task.site != site.id) continue;
                switch (task.part)
                {
                    case "exc-west": west = task.shown; break;
                    case "exc-east": east = task.shown; break;
                    case "grade-west": Sweep(site, task.id, site.x - hx, site.x, site.z, site.length, -PitDepth + 0.03f, task.shown); break;
                    case "grade-east": Sweep(site, task.id, site.x, site.x + hx, site.z, site.length, -PitDepth + 0.03f, task.shown); break;
                    case "compact": Sweep(site, task.id, site.x - hx, site.x + hx, site.z, site.length, -PitDepth + 0.06f, task.shown); break;
                    case "wall-north": Wall(site, task, site.x, site.z + hz + 0.2f, site.width, 0.4f, site.height); break;
                    case "wall-south": Wall(site, task, site.x, site.z - hz - 0.2f, site.width, 0.4f, site.height); break;
                    case "wall-east": Wall(site, task, site.x + hx + 0.2f, site.z, 0.4f, site.length, site.height); break;
                    case "wall-west": Wall(site, task, site.x - hx - 0.2f, site.z, 0.4f, site.length, site.height); break;
                }
            }
            if (Ground != null)
            {
                var center = new Vector2(site.x, site.z);
                Ground.SetPad(i * 2, Rect.MinMaxRect(site.x - hx, site.z - hz, site.x + 0.6f, site.z + hz), PitDepth * west, center, site.rotation);
                Ground.SetPad(i * 2 + 1, Rect.MinMaxRect(site.x - 0.6f, site.z - hz, site.x + hx, site.z + hz), PitDepth * east, center, site.rotation);
            }
        }
        if (Ground != null)
            for (int i = s.sites.Length * 2; i < 8; i++) Ground.SetPad(i, new Rect(), 0f);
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
                panel.Body.gameObject.SetActive(false);
                Destroy(panel.Body.gameObject);
                if (panel.Hook != null) Destroy(panel.Hook.gameObject);
                panels[i] = null;
            }
        }
    }

    WallPanel CreateWallPanel(Vector3 position, Vector3 size, float rotation, bool suspended)
    {
        var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
        go.name = "Concrete wall panel";
        go.transform.SetParent(visualRoot, false);
        go.transform.position = position;
        go.transform.rotation = Quaternion.Euler(0f, rotation, 0f);
        go.transform.localScale = size;
        go.GetComponent<Renderer>().sharedMaterial = wallMaterial;
        var body = go.AddComponent<Rigidbody>();
        body.mass = 1000f;
        body.linearDamping = 0.8f;
        body.angularDamping = 4f;
        body.collisionDetectionMode = CollisionDetectionMode.ContinuousDynamic;
        body.solverIterations = 12;
        var panel = new WallPanel { Body = body };
        if (suspended)
        {
            var hook = new GameObject("Panel hoist");
            hook.transform.SetParent(visualRoot, false);
            hook.transform.position = position + Vector3.up * (size.y * 0.5f + 0.55f);
            panel.Hook = hook.AddComponent<Rigidbody>();
            panel.Hook.isKinematic = true;
            panel.HookTarget = hook.transform.position;
            panel.Sling = go.AddComponent<SpringJoint>();
            panel.Sling.autoConfigureConnectedAnchor = false;
            panel.Sling.connectedBody = panel.Hook;
            panel.Sling.anchor = new Vector3(0f, 0.5f, 0f);
            panel.Sling.connectedAnchor = Vector3.zero;
            panel.Sling.minDistance = 0.55f;
            panel.Sling.maxDistance = 0.55f;
            panel.Sling.spring = 200000f;
            panel.Sling.damper = 20000f;
        }
        return panel;
    }

    void ReleasePanel(WallPanel panel)
    {
        if (panel.Hook == null) return;
        Destroy(panel.Sling);
        Destroy(panel.Hook.gameObject);
        panel.Sling = null;
        panel.Hook = null;
    }

    void Wall(FleetSite site, FleetTask task, float x, float z, float sx, float sz, float height)
    {
        var panels = wallPanels[task.id];
        float progress = Mathf.Clamp01(task.shown) * PanelsPerWall;
        bool placing = task.status == "running" && task.attempts == 0;
        int current = placing ? Mathf.Min(PanelsPerWall - 1, Mathf.FloorToInt(progress)) : -1;
        bool alongX = sx > sz;
        var size = alongX ? new Vector3(sx / PanelsPerWall - 0.03f, height, sz)
                          : new Vector3(sx, height, sz / PanelsPerWall - 0.03f);
        for (int i = 0; i < PanelsPerWall; i++)
        {
            bool complete = progress >= i + 1f;
            if (!complete && i != current) continue;
            float offset = (i + 0.5f) / PanelsPerWall - 0.5f;
            var basePosition = Rotate(site, new Vector3(x + (alongX ? sx * offset : 0f), height * 0.5f,
                                           z + (alongX ? 0f : sz * offset)));
            if (panels[i] == null)
            {
                float phase = Mathf.Clamp01(progress - i);
                var position = basePosition + Vector3.up * (current == i ? Mathf.Lerp(2.1f, 0.12f, phase) : 0.02f);
                panels[i] = CreateWallPanel(position, size, site.rotation, current == i && !complete);
            }
            var panel = panels[i];
            if (complete) ReleasePanel(panel);
            else if (i == current && panel.Hook != null)
            {
                float phase = Mathf.Clamp01(progress - i);
                panel.HookTarget = basePosition + Vector3.up * (height * 0.5f + 0.55f + Mathf.Lerp(2.1f, 0.12f, phase));
                Visual machine;
                if (visuals.TryGetValue(task.machine, out machine) && machine.Cable != null)
                {
                    machine.Cable.positionCount = 3;
                    machine.Cable.SetPositions(new[] { machine.Boom.TransformPoint(0f, 0f, 3.8f),
                        panel.Hook.position, panel.Body.transform.TransformPoint(0f, 0.5f, 0f) });
                }
            }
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

        DrawFleet(panel, muted, green, amber);
        DrawPlan(panel, muted, amber);
        DrawSchedule(panel, muted, green, amber);
        DrawLabels();
    }

    void DrawFleet(Color panel, Color muted, Color green, Color amber)
    {
        var r = FleetPanel;
        Fill(r, panel);
        bool stale = Time.realtimeSinceStartup - lastFleetReceived > 2f;
        Text(new Rect(r.x + 14, r.y + 8, 210, 24), "FLEET  (" + state.machines.Length + " machines)", null, true);
        Text(new Rect(r.x + 228, r.y + 8, 130, 24), stale ? "LINK STALE" : "SIMULATED", stale ? amber : muted,
            true, TextAnchor.UpperRight, 11);
        if (!string.IsNullOrEmpty(selectedMachine))
        {
            DrawMachineDetails(r, muted, amber);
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
        var drone = state.drone;
        var droneColor = StatusColor(drone.state);
        Fill(new Rect(r.x + 14, y + 2, 6, 40), droneColor);
        Text(new Rect(r.x + 26, y, 220, 20), "DR-1  SURVEY DRONE", null, true, TextAnchor.UpperLeft, 12);
        Text(new Rect(r.x + 26, y + 20, 330, 20), drone.state.ToUpper() + (string.IsNullOrEmpty(drone.task) ? "" : "  " + TaskName(drone.task))
            + (drone.alt > 1f ? "  alt " + drone.alt.ToString("0") + " m" : ""), droneColor, false, TextAnchor.UpperLeft, 11);
        y += 54;
        GUI.enabled = !busy;
        if (GUI.Button(new Rect(r.x + 14, y, 170, 28), "INJECT DEFECT", button))
            SendJob("defect", "Next survey will find a defect.");
        GUI.enabled = state.survey != null && state.survey.id > 0;
        if (GUI.Button(new Rect(r.x + 192, y, 170, 28), "SHOW LAST SURVEY", button)) heatUntil = Time.time + 14f;
        GUI.enabled = true;
        int available = state.workers == null ? 0 : Array.FindAll(state.workers, w => w.state == "idle").Length;
        Text(new Rect(r.x + 14, r.yMax - 28, 350, 22), "Workers available: " + available + "/5  |  Click machine for details", muted, false, TextAnchor.UpperLeft, 11);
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
        var worker = state.workers == null ? null : Array.Find(state.workers, item => item.machine == m.id);
        Text(new Rect(r.x + 14, y, 340, 40), (worker == null ? "No worker assigned" : worker.id + " " + worker.state
            + " " + (worker.repair * 100f).ToString("0") + "% " + worker.blocked_by)
            + "\nSimulated values; sample at " + data.sample_time.ToString("0.0") + " s.", muted, false, TextAnchor.UpperLeft, 11);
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
        Text(new Rect(r.x + 14, r.y + 8, 320, 22), "BUILDING PLAN  (" + state.sites.Length + "/4)", null, true);
        float sx = r.x + 14;
        foreach (var site in state.sites)
        {
            if (GUI.Button(new Rect(sx, r.y + 34, 58, 25), site.id, site.id == selectedSite ? faultButton : button))
                selectedSite = site.id;
            sx += 62;
        }
        if (state.sites.Length == 0) Text(new Rect(sx, r.y + 38, 300, 20), "No buildings planned", muted, false, TextAnchor.UpperLeft, 11);
        Text(new Rect(r.x + 14, r.y + 66, 104, 18), "WIDTH (m)", muted, true, TextAnchor.UpperLeft, 11);
        Text(new Rect(r.x + 127, r.y + 66, 104, 18), "LENGTH (m)", muted, true, TextAnchor.UpperLeft, 11);
        Text(new Rect(r.x + 240, r.y + 66, 110, 18), "WALL HEIGHT", muted, true, TextAnchor.UpperLeft, 11);
        GUI.enabled = !busy && state.schema >= 2;
        widthText = GUI.TextField(new Rect(r.x + 14, r.y + 86, 100, 26), widthText);
        lengthText = GUI.TextField(new Rect(r.x + 127, r.y + 86, 100, 26), lengthText);
        heightText = GUI.TextField(new Rect(r.x + 240, r.y + 86, 100, 26), heightText);
        GUI.enabled = GUI.enabled && state.sites.Length < 4;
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
        Text(new Rect(r.x + 14, r.y + 158, 340, 20), info, null, false, TextAnchor.UpperLeft, 12);
        Text(new Rect(r.x + 14, r.y + 179, 340, 18), "Q/E rotate " + planRotation.ToString("0") + " deg while placing; Esc cancels.", muted, false, TextAnchor.UpperLeft, 11);
        if (state.schema < 2)
            Text(new Rect(r.x + 14, r.y + 199, 346, 18), "Restart simulator to enable updated planner and workers.", amber, false, TextAnchor.UpperLeft, 10);
        else if (pickingSite && !string.IsNullOrEmpty(previewKey))
            Text(new Rect(r.x + 14, r.y + 199, 346, 18), previewMessage,
                previewStatus == PreviewStatus.Valid ? new Color(0.45f, 0.95f, 0.55f) : amber,
                false, TextAnchor.UpperLeft, 10);
        else if (!string.IsNullOrEmpty(message))
            Text(new Rect(r.x + 14, r.y + 199, 346, 18), message, amber, false, TextAnchor.UpperLeft, 10);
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
            Text(new Rect(r.x + 14, r.y + 54, 352, 22), "Last survey: " + sv.name + " #" + sv.attempt + "  "
                + (sv.within * 100f).ToString("0") + "% in tolerance  " + sv.verdict, pass ? green : new Color(1f, 0.38f, 0.33f),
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
        if (GUI.Button(new Rect(r.x + 210, r.y + 80, 156, 30), "APPROVE SIGN-OFF", button)) SendJob("approve", "Foundation approved.");
        GUI.enabled = !busy;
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
                selectedTask = t.id;
            Fill(new Rect(gx, y, gw, 16), new Color(1, 1, 1, 0.07f));
            if (t.start >= 0f)
            {
                float end = t.end >= 0f ? t.end : state.elapsed;
                var bar = new Rect(gx + gw * t.start / horizon, y, Mathf.Max(2f, gw * (end - t.start) / horizon), 16);
                var color = t.status == "done" ? new Color(0.25f, 0.6f, 0.35f) : t.status == "running"
                    ? new Color(0.3f, 0.75f, 0.45f) : t.status == "inspect" || t.status == "inspecting"
                    ? new Color(0.2f, 0.75f, 0.85f) : new Color(0.3f, 0.5f, 0.8f);
                if (t.attempts > 0 && t.status != "done") color = new Color(0.9f, 0.55f, 0.2f);
                Fill(bar, color);
                Fill(new Rect(bar.x, bar.yMax - 3, bar.width * t.progress, 3), Color.white);
                if (t.kind == "approve" && t.status == "ready")
                    Text(new Rect(bar.x + 3, y - 1, 200, 16), "awaiting approval", null, false, TextAnchor.UpperLeft, 10);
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
            Text(new Rect(r.x + 14, y, 350, 18), "Click a step above to view its last inspection.", muted, false, TextAnchor.UpperLeft, 11);
        else if (selected.review == null)
            Text(new Rect(r.x + 14, y, 350, 18), "Status: " + selected.status +
                (string.IsNullOrEmpty(selected.note) ? "  |  No inspection yet" : "  |  " + selected.note),
                muted, false, TextAnchor.UpperLeft, 11);
        else
        {
            var review = selected.review;
            Text(new Rect(r.x + 14, y, 350, 18), "SIM " + review.verdict + "  attempt " + review.attempt +
                "  " + review.in_tolerance + "/" + review.samples + " samples in tolerance",
                review.verdict == "PASS" ? green : amber, true, TextAnchor.UpperLeft, 11);
            Text(new Rect(r.x + 14, y + 18, 350, 18), "Tolerance " + review.tolerance.ToString("0.#") +
                " " + review.unit + "  |  mean/max error " + review.mean_abs.ToString("0.#") + "/" +
                review.max_abs.ToString("0.#") + " " + review.unit, null, false, TextAnchor.UpperLeft, 10);
            Text(new Rect(r.x + 14, y + 36, 350, 18), "Machine " + review.machine + "  |  surveyed at " +
                review.sample_time.ToString("0.0") + " s  |  " + selected.status, muted, false, TextAnchor.UpperLeft, 10);
        }
        y += 60;
        Text(new Rect(r.x + 14, y, 350, 20), "EVENT LOG", muted, true, TextAnchor.UpperLeft, 12);
        y += 22;
        for (int i = state.events.Length - 1; i >= 0 && i >= state.events.Length - 4; i--)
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
            Text(new Rect(x - 28, y - 10, 62, 18), m.id, color, true, TextAnchor.MiddleCenter, 12);
        }
        if (state.workers != null)
            foreach (var worker in state.workers)
            {
                Visual visual;
                if (!workerVisuals.TryGetValue(worker.id, out visual)) continue;
                var screen = Cam.WorldToScreenPoint(visual.Root.position + Vector3.up * 2.3f);
                if (screen.z < 0f) continue;
                float x = screen.x / scale, y = (Screen.height - screen.y) / scale;
                Text(new Rect(x - 55, y - 10, 110, 20), worker.id + " " + worker.state.ToUpper(),
                    new Color(1f, 0.8f, 0.35f), true, TextAnchor.MiddleCenter, 10);
            }
        foreach (var site in state.sites)
        {
            var screen = Cam.WorldToScreenPoint(new Vector3(site.x, 0.3f, site.z));
            if (screen.z < 0f) continue;
            float x = screen.x / scale, y = (Screen.height - screen.y) / scale;
            var color = site.id == selectedSite ? new Color(1f, 0.85f, 0.35f) : Color.white;
            Text(new Rect(x - 60, y - 12, 120, 22), site.id + "  " + site.width.ToString("0.#") + " x "
                + site.length.ToString("0.#") + " m", color, true, TextAnchor.MiddleCenter, 11);
        }
        var d = Cam.WorldToScreenPoint(dronePosition + Vector3.up * 0.9f);
        if (d.z > 0)
        {
            float dx = d.x / scale, dy = (Screen.height - d.y) / scale;
            Fill(new Rect(dx - 34, dy - 11, 68, 20), new Color(0, 0, 0, 0.55f));
            Text(new Rect(dx - 34, dy - 10, 68, 18), "DR-1", new Color(0.3f, 0.95f, 1f), true, TextAnchor.MiddleCenter, 12);
        }
    }
}
