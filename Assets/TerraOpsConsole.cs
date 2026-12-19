using System;
using System.Collections;
using System.Text;
using UnityEngine;
using UnityEngine.Networking;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

public class TerraOpsConsole : MonoBehaviour
{
    const string Endpoint = "http://127.0.0.1:8765";
    const float Smooth = 14f;

    [Serializable]
    class Telemetry
    {
        public float x, z, yaw, arm, boom, stick, bucket, forward, turn;
        public bool estop, command_live, autonomy_live;
        public string task_status, phase;
        public float dig_x, dig_z, dump_x, dump_z, zone_radius, site_limit;
        public float dig_volume, dump_volume, pile_volume, load;
        public int cycles;
        public float dig_distance, dump_distance, min_reach, max_reach;
        public float fault_left_track, fault_right_track, fault_hydraulics, fault_drivetrain;
        public float torque_left, torque_right, hydraulic_load, commanded_speed, actual_speed;
        public string alert;
    }

    [Serializable]
    class FaultRequest
    {
        public string system;
        public float severity;
    }

    [Serializable]
    class Control
    {
        public float forward, turn, boom;
        public bool deadman, estop, reset;
    }

    [Serializable]
    class TaskRequest
    {
        public string action;
        public float x, z;
    }

    [Serializable]
    class ApiError
    {
        public string error;
    }

    Telemetry telemetry;
    float lastTelemetry = -100f;
    float lastControl = -100f;
    float latencyMs;

    // Simulated network conditions applied to every request between the console and the service
    float netLatency = 20f, netJitter = 5f, netLoss = 0f;
    const int SampleCount = 90;
    readonly float[] samples = new float[SampleCount];
    int sampleIndex, sampleTotal;
    int pollInFlight, controlInFlight;
    float lastPollApplied = -1f;
    float StaleAfter => 0.8f + (netLatency + netJitter) * 0.002f;
    string connectionError = "Waiting for simulator";
    bool focused = true;
    bool requireRelease = true;
    bool estopPending, resetPending, taskPending, selecting;
    float linkLossUntil;
    string taskMessage = "Select a zone, drive into reach, then press START.";

    // Smoothed visual state
    float sx, sz, syaw, sarm, sboom, sstick, sbucket;
    bool poseInit;
    string lastPhase = "idle";

    // Scene
    ExcavatorRig rig;
    Camera cam;
    Light sun;
    Transform digMound, dumpMound, environmentProps;
    GroundPatch ground;
    SiteOps siteOps;
    LineRenderer digRing, dumpRing, hoverRing, reachNear, reachFar;
    ParticleSystem dust;
    Vector3 camTarget;
    Vector3 siteFocus = Vector3.zero;
    Vector3 sitePanVelocity;
    float camYaw = 35f, camPitch = 24f, camDist = 19f;
    bool cabView;
    bool autoFrame = true;
    float smoothDistance = 19f;
    float lastOrbitInput = -100f;
    bool hudHidden;
    bool openControl = true, openHealth, openTask = true, openNet;
    float lookYaw, lookPitch;
    static readonly Vector3 EyeInCab = new Vector3(-0.72f, 1.15f, -0.05f);
    Vector3 hoverPoint;
    bool hoverValid;

    float gaugeLeft, gaugeRight, gaugeHydraulic;

    // HUD
    GUIStyle label, bold, button;
    Texture2D white;
    float hudScale = 1f;
    float vw = 1440, vh = 900;

    bool SimulatingLinkLoss => Time.realtimeSinceStartup < linkLossUntil;
    bool Connected => !SimulatingLinkLoss && telemetry != null && Time.realtimeSinceStartup - lastTelemetry < StaleAfter
                      && Time.realtimeSinceStartup - lastControl < StaleAfter;
    bool ShiftHeld => focused && Input.GetKey(KeyCode.LeftShift);
    string Status => telemetry == null || string.IsNullOrEmpty(telemetry.task_status) ? "unassigned" : telemetry.task_status;
    bool AutoActive => Status == "running" || Status == "paused";

    void Start()
    {
        Application.runInBackground = true;
        BuildScene();
        StartCoroutine(PollLoop());
        StartCoroutine(ControlLoop());
    }

    void OnApplicationFocus(bool hasFocus)
    {
        focused = hasFocus;
        if (!hasFocus) requireRelease = true;
    }

    void Update()
    {
        if (rig == null || rig.Root == null) BuildScene();
        if (!Connected || !focused) requireRelease = true;
        else if (!ShiftHeld) requireRelease = false;

        if (focused && !siteOps.Active && Input.GetKeyDown(KeyCode.Space)) RequestEstop();
        if (focused && !siteOps.Active && Input.GetKeyDown(KeyCode.R)) RequestReset();
        if (Input.GetKeyDown(KeyCode.Escape)) selecting = false;
        if (focused && !siteOps.Active && Input.GetKeyDown(KeyCode.V)) ToggleCabView();
        if (focused && Input.GetKeyDown(KeyCode.H)) hudHidden = !hudHidden;
        if (focused && Input.GetKeyDown(KeyCode.T)) siteOps.Toggle();
        if (focused && !siteOps.Active && Input.GetKeyDown(KeyCode.F)) autoFrame = !autoFrame;

        UpdateHudMetrics();
        UpdatePicking();
        UpdateDaylight();
        if (!siteOps.Active) UpdateVisuals();
    }

    void LateUpdate()
    {
        if (cam == null) return;
        if (siteOps.Active && siteOps.UpdateUnitCamera()) { sitePanVelocity = Vector3.zero; return; }
        if (cabView && rig != null && !siteOps.Active)
        {
            if (Input.GetMouseButton(1))
            {
                lookYaw = Mathf.Clamp(lookYaw + Input.GetAxis("Mouse X") * 4f, -110f, 110f);
                lookPitch = Mathf.Clamp(lookPitch - Input.GetAxis("Mouse Y") * 3f, -35f, 30f);
            }
            cam.transform.position = rig.Swing.TransformPoint(EyeInCab);
            cam.transform.rotation = rig.Swing.rotation * Quaternion.Euler(lookPitch, lookYaw, 0);
            return;
        }
        if (Input.GetMouseButton(1))
        {
            camYaw += Input.GetAxis("Mouse X") * 4f;
            camPitch = Mathf.Clamp(camPitch - Input.GetAxis("Mouse Y") * 3f, 8f, 80f);
            lastOrbitInput = Time.time;
        }
        float scroll = Input.mouseScrollDelta.y;
        if (scroll != 0 && !OverHud(MouseVirtual()))
            camDist = Mathf.Clamp(camDist - scroll * 1.2f, 6f, siteOps.Active ? 180f : 45f);

        var focus = rig != null ? rig.Root.position + Vector3.up * 1f : Vector3.zero;
        float distance = camDist;
        if (siteOps.Active)
        {
            var pan = Vector3.zero;
            if (focused && !siteOps.PlanTextFocused)
            {
                pan = new Vector3(Axis(KeyCode.RightArrow, KeyCode.LeftArrow), 0,
                    Axis(KeyCode.UpArrow, KeyCode.DownArrow));
                if (siteOps.CanPanWithWasd)
                    pan += new Vector3(Axis(KeyCode.D, KeyCode.A), 0, Axis(KeyCode.W, KeyCode.S));
                pan = Vector3.ClampMagnitude(pan, 1f);
            }
            float maxSpeed = Mathf.Clamp(camDist * 0.6f, 5f, 60f);
            var targetVelocity = Quaternion.Euler(0, camYaw, 0) * pan * maxSpeed;
            if (!focused || siteOps.PlanTextFocused) sitePanVelocity = Vector3.zero;
            else sitePanVelocity = Vector3.MoveTowards(sitePanVelocity, targetVelocity,
                (pan.sqrMagnitude > 0f ? 65f : 85f) * Mathf.Min(Time.unscaledDeltaTime, 0.05f));
            siteFocus += sitePanVelocity * Mathf.Min(Time.unscaledDeltaTime, 0.05f);
            siteFocus.x = Mathf.Clamp(siteFocus.x, -90f, 90f);
            siteFocus.z = Mathf.Clamp(siteFocus.z, -90f, 90f);
            focus = siteFocus;
        }
        else if (autoFrame && rig != null && telemetry != null && Status != "unassigned")
        {
            // Frame the machine and both zones together, never closer than the user's zoom.
            var machine = rig.Root.position;
            var dig = new Vector3(telemetry.dig_x, 0, telemetry.dig_z);
            var dump = new Vector3(telemetry.dump_x, 0, telemetry.dump_z);
            focus = (machine + dig + dump) / 3f + Vector3.up * 0.8f;
            float spread = Mathf.Max(Vector3.Distance(machine, dig), Vector3.Distance(machine, dump),
                Vector3.Distance(dig, dump));
            distance = Mathf.Max(camDist, 9f + spread * 1.5f);
            if (Status == "running" && Time.time - lastOrbitInput > 5f)
            {
                var axis = (dig + dump) * 0.5f - machine;
                if (axis.sqrMagnitude > 0.5f)
                {
                    float target = Mathf.Atan2(axis.x, axis.z) * Mathf.Rad2Deg - 65f;
                    camYaw = Mathf.LerpAngle(camYaw, target, 1f - Mathf.Exp(-1.2f * Time.deltaTime));
                }
            }
        }
        camTarget = Vector3.Lerp(camTarget, focus, 1f - Mathf.Exp(-3f * Time.deltaTime));
        smoothDistance = Mathf.Lerp(smoothDistance, distance, 1f - Mathf.Exp(-3f * Time.deltaTime));
        var rotation = Quaternion.Euler(camPitch, camYaw, 0);
        cam.transform.position = camTarget - rotation * Vector3.forward * smoothDistance;
        cam.transform.rotation = rotation;
    }

    void SetSiteOps(bool on)
    {
        selecting = false;
        if (on)
        {
            sitePanVelocity = Vector3.zero;
            if (cabView) ToggleCabView();
            camPitch = 42f;
            camDist = 65f;
            camYaw = 20f;
            camTarget = siteFocus = Vector3.zero;
        }
        else
        {
            camPitch = 24f;
            camDist = 19f;
        }
        foreach (var t in new Transform[] { rig.Root, digMound, dumpMound })
            if (t != null) t.gameObject.SetActive(!on);
        if (environmentProps != null) environmentProps.gameObject.SetActive(!on);
        if (on)
        {
            digRing.gameObject.SetActive(false);
            dumpRing.gameObject.SetActive(false);
            reachNear.gameObject.SetActive(false);
            reachFar.gameObject.SetActive(false);
        }
    }

    void ToggleCabView()
    {
        cabView = !cabView;
        lookYaw = lookPitch = 0f;
        cam.fieldOfView = cabView ? 75f : 45f;
        cam.nearClipPlane = cabView ? 0.05f : 0.2f;
    }

    void RequestEstop()
    {
        estopPending = true;
        resetPending = false;
        requireRelease = true;
    }

    void RequestReset()
    {
        if (Connected && !ShiftHeld && !estopPending) resetPending = true;
    }

    void SimulateLinkLoss()
    {
        if (!Connected) return;
        linkLossUntil = Time.realtimeSinceStartup + 3f;
        lastTelemetry = lastControl = -100f;
        requireRelease = true;
        resetPending = false;
        taskMessage = "Simulated link interruption. Autonomy pauses until the link returns.";
    }

    // ---------- Networking ----------

    float OneWayDelay()
    {
        float ms = netLatency * 0.5f + (UnityEngine.Random.value * 2f - 1f) * netJitter * 0.5f;
        return Mathf.Max(0f, ms) / 1000f;
    }

    // Loss is applied once per direction so the round-trip loss matches the slider.
    bool Dropped()
    {
        return UnityEngine.Random.value * 100f < netLoss * 0.5f;
    }

    void Record(float rttMs)
    {
        samples[sampleIndex] = rttMs;
        sampleIndex = (sampleIndex + 1) % SampleCount;
        sampleTotal = Mathf.Min(sampleTotal + 1, SampleCount);
        if (rttMs >= 0) latencyMs = Mathf.Lerp(latencyMs, rttMs, 0.2f);
    }

    IEnumerator PollLoop()
    {
        while (true)
        {
            if (!SimulatingLinkLoss && pollInFlight < 40) StartCoroutine(PollOnce());
            yield return new WaitForSecondsRealtime(0.05f);
        }
    }

    IEnumerator PollOnce()
    {
        pollInFlight++;
        float start = Time.realtimeSinceStartup;
        if (Dropped())
        {
            Record(-1f);
            pollInFlight--;
            yield break;
        }
        yield return new WaitForSecondsRealtime(OneWayDelay());
        using (var request = UnityWebRequest.Get(Endpoint + "/state"))
        {
            request.timeout = 1;
            yield return request.SendWebRequest();
            if (Dropped())
            {
                Record(-1f);
                pollInFlight--;
                yield break;
            }
            yield return new WaitForSecondsRealtime(OneWayDelay());
            if (!SimulatingLinkLoss && request.result == UnityWebRequest.Result.Success)
            {
                Telemetry received = null;
                try { received = JsonUtility.FromJson<Telemetry>(request.downloadHandler.text); }
                catch (ArgumentException) { }
                if (received != null)
                {
                    float now = Time.realtimeSinceStartup;
                    Record((now - start) * 1000f);
                    // Jitter can reorder replies; never apply an older snapshot over a newer one.
                    if (start > lastPollApplied)
                    {
                        lastPollApplied = start;
                        telemetry = received;
                        lastTelemetry = now;
                        if (now - lastControl < StaleAfter) connectionError = "";
                    }
                }
                else connectionError = "Invalid telemetry";
            }
            else if (!SimulatingLinkLoss) connectionError = request.error;
        }
        pollInFlight--;
    }

    IEnumerator ControlLoop()
    {
        while (true)
        {
            if (!SimulatingLinkLoss && controlInFlight < 40) StartCoroutine(ControlOnce());
            yield return new WaitForSecondsRealtime(0.1f);
        }
    }

    IEnumerator ControlOnce()
    {
        controlInFlight++;
        float start = Time.realtimeSinceStartup;
        bool held = ShiftHeld;
        if (held) resetPending = false;
        bool enable = Connected && held && !siteOps.Active && !requireRelease && !estopPending
                      && !resetPending && !telemetry.estop;
        var control = new Control
        {
            deadman = enable,
            estop = estopPending,
            reset = resetPending && !held,
            forward = enable ? Axis(KeyCode.W, KeyCode.S) : 0,
            turn = enable ? Axis(KeyCode.D, KeyCode.A) : 0,
            boom = enable ? Axis(KeyCode.Q, KeyCode.E) : 0
        };
        byte[] body = Encoding.UTF8.GetBytes(JsonUtility.ToJson(control));
        if (Dropped())
        {
            controlInFlight--;
            yield break;
        }
        yield return new WaitForSecondsRealtime(OneWayDelay());
        using (var request = new UnityWebRequest(Endpoint + "/control", "POST"))
        {
            request.uploadHandler = new UploadHandlerRaw(body);
            request.downloadHandler = new DownloadHandlerBuffer();
            request.SetRequestHeader("Content-Type", "application/json");
            request.timeout = 1;
            yield return request.SendWebRequest();
            if (Dropped())
            {
                controlInFlight--;
                yield break;
            }
            yield return new WaitForSecondsRealtime(OneWayDelay());
            if (!SimulatingLinkLoss && request.result == UnityWebRequest.Result.Success)
            {
                lastControl = Time.realtimeSinceStartup;
                if (lastControl - lastTelemetry < StaleAfter) connectionError = "";
                if (control.estop) estopPending = false;
                if (control.reset) resetPending = false;
            }
            else if (!SimulatingLinkLoss) connectionError = request.error;
        }
        controlInFlight--;
    }

    IEnumerator SendTask(string action, float x, float z, string success)
    {
        return Post("/task", JsonUtility.ToJson(new TaskRequest { action = action, x = x, z = z }), success);
    }

    IEnumerator SendFault(string system, float severity)
    {
        return Post("/fault", JsonUtility.ToJson(new FaultRequest { system = system, severity = severity }),
            severity > 0 ? "Fault injected (simulated)." : "Fault cleared.");
    }

    IEnumerator Post(string path, string json, string success)
    {
        taskPending = true;
        var body = Encoding.UTF8.GetBytes(json);
        if (Dropped())
        {
            taskMessage = "Command lost in transit. Try again.";
            taskPending = false;
            yield break;
        }
        yield return new WaitForSecondsRealtime(OneWayDelay());
        using (var request = new UnityWebRequest(Endpoint + path, "POST"))
        {
            request.uploadHandler = new UploadHandlerRaw(body);
            request.downloadHandler = new DownloadHandlerBuffer();
            request.SetRequestHeader("Content-Type", "application/json");
            request.timeout = 1;
            yield return request.SendWebRequest();
            if (Dropped())
            {
                taskMessage = "Reply lost in transit. Check the task status before retrying.";
                taskPending = false;
                yield break;
            }
            yield return new WaitForSecondsRealtime(OneWayDelay());
            if (SimulatingLinkLoss) taskMessage = "Link interrupted. Check task status after reconnecting.";
            else if (request.result == UnityWebRequest.Result.Success) taskMessage = success;
            else
            {
                string response = request.downloadHandler.text;
                ApiError error = null;
                if (!string.IsNullOrEmpty(response))
                {
                    try { error = JsonUtility.FromJson<ApiError>(response); }
                    catch (ArgumentException) { }
                }
                taskMessage = error != null && !string.IsNullOrEmpty(error.error) ? error.error : request.error;
            }
        }
        taskPending = false;
    }

    static float Axis(KeyCode positive, KeyCode negative)
    {
        return (Input.GetKey(positive) ? 1f : 0f) - (Input.GetKey(negative) ? 1f : 0f);
    }

    // ---------- Scene ----------

    void BuildScene()
    {
        var soil = SiteBuilder.SoilMaterial();
        var pileSoil = new Material(soil);
        pileSoil.mainTextureScale = new Vector2(3f, 3f);

        var existing = GameObject.Find("Overview Camera");
        if (existing != null) Destroy(existing);
        var cameraObject = new GameObject("Overview Camera") { tag = "MainCamera" };
        cam = cameraObject.AddComponent<Camera>();
        cam.fieldOfView = 45f;
        cam.nearClipPlane = 0.2f;
        cam.farClipPlane = 400f;
        cam.allowHDR = true;
        cam.allowMSAA = true;
        cam.clearFlags = CameraClearFlags.Skybox;
        SetupPostProcessing(cameraObject);

        var sunObject = new GameObject("Sun");
        sun = sunObject.AddComponent<Light>();
        sun.type = LightType.Directional;
        sun.color = new Color(1f, 0.95f, 0.86f);
        sun.intensity = 1.25f;
        sun.shadows = LightShadows.Soft;
        sun.shadowStrength = 0.85f;
        sun.shadowBias = 0.04f;
        sun.shadowNormalBias = 0.25f;
        sunObject.transform.rotation = Quaternion.Euler(42f, -35f, 0f);
        SiteBuilder.ApplyAtmosphere(sun);

        environmentProps = SiteBuilder.BuildEnvironment(soil);
        ground = new GroundPatch(soil);
        siteOps = gameObject.AddComponent<SiteOps>();
        siteOps.Ground = ground;
        siteOps.Cam = cam;
        siteOps.OnToggled = SetSiteOps;

        rig = SiteBuilder.BuildExcavator();
        digMound = SiteBuilder.Mound("Dig pile", pileSoil);
        dumpMound = SiteBuilder.Mound("Dump pile", pileSoil);

        var green = new Color(0.78f, 0.95f, 0.3f, 0.95f);
        var blue = new Color(0.35f, 0.7f, 1f, 0.95f);
        digRing = SiteBuilder.Ring("Dig zone", null, 1.6f, green, 0.12f);
        dumpRing = SiteBuilder.Ring("Dump zone", null, 1.6f, blue, 0.12f);
        hoverRing = SiteBuilder.Ring("Hover zone", null, 1.6f, new Color(1, 1, 1, 0.8f), 0.08f);
        reachNear = SiteBuilder.Ring("Reach min", rig.Root, 4f, new Color(1, 1, 1, 0.25f), 0.05f);
        reachFar = SiteBuilder.Ring("Reach max", rig.Root, 6f, new Color(1, 1, 1, 0.25f), 0.05f);
        var overlayHeight = new Vector3(0, 0.06f, 0);
        reachNear.transform.localPosition = overlayHeight;
        reachFar.transform.localPosition = overlayHeight;
        digRing.gameObject.SetActive(false);
        dumpRing.gameObject.SetActive(false);
        hoverRing.gameObject.SetActive(false);
        digMound.gameObject.SetActive(false);
        dumpMound.gameObject.SetActive(false);

        BuildDust();
        poseInit = false;
    }

    void UpdateDaylight()
    {
        if (sun == null) return;
        float angle = (siteOps.SiteClockMinutes / 60f - 6f) * 15f;
        float daylight = Mathf.Clamp01((Mathf.Sin(angle * Mathf.Deg2Rad) + 0.1f) / 0.8f);
        sun.transform.rotation = Quaternion.Euler(angle, -35f, 0f);
        sun.intensity = Mathf.Lerp(0.02f, 1.25f, daylight);
        sun.color = Color.Lerp(new Color(1f, 0.55f, 0.3f), new Color(1f, 0.95f, 0.86f), daylight);
        RenderSettings.ambientIntensity = Mathf.Lerp(0.25f, 1f, daylight);
        RenderSettings.ambientSkyColor = Color.Lerp(new Color(0.025f, 0.035f, 0.065f),
            new Color(0.55f, 0.65f, 0.78f), daylight);
        RenderSettings.ambientEquatorColor = Color.Lerp(new Color(0.018f, 0.022f, 0.035f),
            new Color(0.38f, 0.4f, 0.42f), daylight);
        RenderSettings.ambientGroundColor = Color.Lerp(new Color(0.008f, 0.008f, 0.012f),
            new Color(0.2f, 0.16f, 0.12f), daylight);
        RenderSettings.fogColor = Color.Lerp(new Color(0.12f, 0.15f, 0.2f), new Color(0.72f, 0.79f, 0.86f), daylight);
        if (RenderSettings.skybox != null && RenderSettings.skybox.HasProperty("_Exposure"))
            RenderSettings.skybox.SetFloat("_Exposure", Mathf.Lerp(0.18f, 1.05f, daylight));
    }

    void SetupPostProcessing(GameObject cameraObject)
    {
        var data = cameraObject.AddComponent<UniversalAdditionalCameraData>();
        data.renderPostProcessing = true;
        data.antialiasing = AntialiasingMode.SubpixelMorphologicalAntiAliasing;
        data.antialiasingQuality = AntialiasingQuality.High;

        var profile = ScriptableObject.CreateInstance<VolumeProfile>();
        var bloom = profile.Add<Bloom>();
        bloom.intensity.Override(0.15f);
        bloom.threshold.Override(1.2f);
        bloom.scatter.Override(0.45f);
        var tonemapping = profile.Add<Tonemapping>();
        tonemapping.mode.Override(TonemappingMode.ACES);
        var adjustments = profile.Add<ColorAdjustments>();
        adjustments.postExposure.Override(0.1f);
        adjustments.contrast.Override(5f);
        adjustments.saturation.Override(-4f);
        var balance = profile.Add<WhiteBalance>();
        balance.temperature.Override(3f);
        var vignette = profile.Add<Vignette>();
        vignette.intensity.Override(0.06f);
        vignette.smoothness.Override(0.5f);

        var volume = new GameObject("Post-processing").AddComponent<Volume>();
        volume.isGlobal = true;
        volume.priority = 10;
        volume.sharedProfile = profile;
    }

    void BuildDust()
    {
        var go = new GameObject("Dust");
        dust = go.AddComponent<ParticleSystem>();
        var main = dust.main;
        main.loop = true;
        main.playOnAwake = false;
        main.startLifetime = 1.6f;
        main.startSpeed = 1.1f;
        main.startSize = new ParticleSystem.MinMaxCurve(0.5f, 1.1f);
        main.startColor = new Color(0.72f, 0.63f, 0.5f, 0.55f);
        main.simulationSpace = ParticleSystemSimulationSpace.World;
        var emission = dust.emission;
        emission.rateOverTime = 0;
        var shape = dust.shape;
        shape.shapeType = ParticleSystemShapeType.Cone;
        shape.angle = 40f;
        shape.radius = 0.4f;
        shape.rotation = new Vector3(-90f, 0, 0);
        var size = dust.sizeOverLifetime;
        size.enabled = true;
        size.size = new ParticleSystem.MinMaxCurve(1f, AnimationCurve.Linear(0, 0.5f, 1, 1.6f));
        var fade = dust.colorOverLifetime;
        fade.enabled = true;
        var gradient = new Gradient();
        gradient.SetKeys(
            new[] { new GradientColorKey(Color.white, 0), new GradientColorKey(Color.white, 1) },
            new[] { new GradientAlphaKey(0, 0), new GradientAlphaKey(1, 0.15f), new GradientAlphaKey(0, 1) });
        fade.color = gradient;
        var renderer = go.GetComponent<ParticleSystemRenderer>();
        renderer.sharedMaterial = new Material(Shader.Find("Sprites/Default")) { mainTexture = SiteBuilder.SoftCircle() };
        dust.Play();
    }

    void UpdateVisuals()
    {
        if (telemetry == null || rig == null) return;
        var t = telemetry;
        float k = poseInit ? 1f - Mathf.Exp(-Smooth * Time.deltaTime) : 1f;
        sx = Mathf.Lerp(sx, t.x, k);
        sz = Mathf.Lerp(sz, t.z, k);
        syaw = Mathf.LerpAngle(syaw, t.yaw, k);
        sarm = Mathf.LerpAngle(sarm, t.arm, k);
        sboom = Mathf.Lerp(sboom, t.boom, k);
        sstick = Mathf.Lerp(sstick, t.stick, k);
        sbucket = Mathf.Lerp(sbucket, t.bucket, k);
        if (!poseInit) camTarget = new Vector3(t.x, 1, t.z);
        poseInit = true;

        rig.Root.position = new Vector3(sx, SiteBuilder.Height(sx, sz), sz);
        rig.Root.rotation = Quaternion.Euler(0, syaw, 0);
        rig.Swing.localRotation = Quaternion.Euler(0, sarm, 0);
        rig.Boom.localRotation = Quaternion.Euler(-sboom, 0, 0);
        rig.Stick.localRotation = Quaternion.Euler(sstick, 0, 0);
        rig.Bucket.localRotation = Quaternion.Euler(sbucket, 0, 0);

        bool zone = Status != "unassigned";
        float r = t.zone_radius > 0 ? t.zone_radius : 1.6f;
        digRing.gameObject.SetActive(zone);
        dumpRing.gameObject.SetActive(zone);
        if (zone)
        {
            PlaceFlat(digRing.transform, t.dig_x, t.dig_z, r, 0.07f);
            PlaceFlat(dumpRing.transform, t.dump_x, t.dump_z, r, 0.07f);
            float pile = Mathf.Max(0.01f, t.pile_volume);
            float remaining = Mathf.Clamp01(t.dig_volume / pile);
            float moved = Mathf.Clamp01(t.dump_volume / pile);
            float depth = 0.4f * (1f - remaining);
            ground.SetCrater(new Vector2(t.dig_x, t.dig_z), r * 1.1f, depth);
            ShowMound(digMound, t.dig_x, t.dig_z, remaining, r);
            digMound.position = new Vector3(t.dig_x, -depth * 0.9f, t.dig_z);
            ShowMound(dumpMound, t.dump_x, t.dump_z, moved, r);
        }
        else
        {
            digMound.gameObject.SetActive(false);
            dumpMound.gameObject.SetActive(false);
            ground.ClearCrater();
        }
        ground.StampTracks(rig.Root.position, syaw);
        ground.Apply();

        bool ready = Status == "ready";
        reachNear.gameObject.SetActive(ready);
        reachFar.gameObject.SetActive(ready);
        if (ready)
        {
            var c = t.dig_distance >= t.min_reach && t.dig_distance <= t.max_reach
                    && t.dump_distance >= t.min_reach && t.dump_distance <= t.max_reach
                ? new Color(0.45f, 1f, 0.5f, 0.45f) : new Color(1f, 0.55f, 0.3f, 0.35f);
            SiteBuilder.SetRingColor(reachNear, c);
            SiteBuilder.SetRingColor(reachFar, c);
        }

        // Dust while digging, plus a puff when the bucket releases
        var emission = dust.emission;
        bool digging = t.phase == "dig" && t.autonomy_live;
        emission.rateOverTime = digging ? 28f : 0f;
        dust.transform.position = new Vector3(rig.Bucket.position.x, 0.15f, rig.Bucket.position.z);
        if (t.phase == "release" && lastPhase != "release") dust.Emit(18);
        lastPhase = t.phase ?? "idle";

        // Beacon blinks while autonomy is active
        if (rig.Beacon != null)
        {
            bool on = AutoActive && t.autonomy_live ? (int)(Time.time * 3f) % 2 == 0 : t.estop;
            rig.Beacon.EnableKeyword("_EMISSION");
            rig.Beacon.SetColor("_EmissionColor", on ? new Color(1f, 0.55f, 0.05f) * 3f : Color.black);
        }

        if (hoverRing != null)
        {
            hoverRing.gameObject.SetActive(selecting && hoverValid);
            if (selecting && hoverValid) PlaceFlat(hoverRing.transform, hoverPoint.x, hoverPoint.z, 1.6f, 0.08f);
        }
    }

    static void PlaceFlat(Transform t, float x, float z, float radius, float y)
    {
        t.position = new Vector3(x, y, z);
        t.localScale = Vector3.one * (radius / 1.6f);
    }

    static void ShowMound(Transform mound, float x, float z, float fraction, float radius)
    {
        float f = Mathf.Pow(Mathf.Clamp01(fraction), 1f / 3f);
        mound.gameObject.SetActive(fraction > 0.02f);
        mound.position = new Vector3(x, 0, z);
        mound.localScale = new Vector3(radius * f, 1.1f * f, radius * f);
    }

    // ---------- Zone picking ----------

    Vector2 MouseVirtual()
    {
        return new Vector2(Input.mousePosition.x / hudScale, (Screen.height - Input.mousePosition.y) / hudScale);
    }

    void UpdateHudMetrics()
    {
        hudScale = Mathf.Max(0.5f, Mathf.Min(Screen.width / 1440f, Screen.height / 900f));
        vw = Screen.width / hudScale;
        vh = Screen.height / hudScale;
    }

    Rect LeftPanel => new Rect(16, 84, 330, openControl ? 330 : 36);
    Rect HealthPanel => new Rect(16, LeftPanel.yMax + 8, 330, openHealth ? 340 : 36);
    Rect RightPanel => new Rect(vw - 346, 84, 330, openTask ? 480 : 36);
    Rect NetworkPanel => new Rect(vw - 346, RightPanel.yMax + 8, 330, openNet ? 252 : 36);
    Rect TopBar => new Rect(0, 0, vw, 64);
    Rect BottomBar => new Rect(0, vh - 64, vw, 64);

    bool PanelsVisible => !hudHidden && !siteOps.Active;

    bool OverHud(Vector2 p)
    {
        if (siteOps.OverHud(p)) return true;
        if (TopBar.Contains(p) || BottomBar.Contains(p)) return true;
        return PanelsVisible && (LeftPanel.Contains(p) || HealthPanel.Contains(p) || RightPanel.Contains(p) || NetworkPanel.Contains(p));
    }

    void UpdatePicking()
    {
        hoverValid = false;
        if (!selecting || cam == null || telemetry == null) return;
        if (OverHud(MouseVirtual())) return;
        var ray = cam.ScreenPointToRay(Input.mousePosition);
        if (Mathf.Abs(ray.direction.y) < 1e-4f) return;
        float d = -ray.origin.y / ray.direction.y;
        if (d < 0) return;
        var p = ray.origin + ray.direction * d;
        float limit = telemetry.site_limit > 0 ? telemetry.site_limit : 16f;
        if (Mathf.Abs(p.x) > limit || Mathf.Abs(p.z) > limit) return;
        hoverPoint = p;
        hoverValid = true;
        if (Input.GetMouseButtonDown(0) && !taskPending)
        {
            selecting = false;
            StartCoroutine(SendTask("plan", p.x, p.z, "Zone set. Drive within the reach band, then press START."));
        }
    }

    // ---------- HUD ----------

    static string PhaseLabel(string phase)
    {
        switch (phase)
        {
            case "to_dig": return "REACHING";
            case "dig": return "DIGGING";
            case "to_dump": return "SWINGING";
            case "release": return "RELEASING";
            case "stow": return "STOWING";
            default: return "IDLE";
        }
    }

    void EnsureStyles()
    {
        if (white != null) return;
        white = Texture2D.whiteTexture;
        label = new GUIStyle(GUI.skin.label) { fontSize = 14, wordWrap = true };
        label.normal.textColor = new Color(0.9f, 0.93f, 0.93f);
        bold = new GUIStyle(label) { fontStyle = FontStyle.Bold };
        button = new GUIStyle(GUI.skin.button) { fontSize = 14, fontStyle = FontStyle.Bold };
    }

    void Fill(Rect r, Color c)
    {
        var old = GUI.color;
        GUI.color = c;
        GUI.DrawTexture(r, white);
        GUI.color = old;
    }

    void Text(Rect r, string s, Color? color = null, bool strong = false, TextAnchor anchor = TextAnchor.UpperLeft)
    {
        var style = strong ? bold : label;
        style.alignment = anchor;
        var old = style.normal.textColor;
        if (color.HasValue) style.normal.textColor = color.Value;
        GUI.Label(r, s, style);
        style.normal.textColor = old;
    }

    void OnGUI()
    {
        EnsureStyles();
        UpdateHudMetrics();
        GUI.matrix = Matrix4x4.Scale(new Vector3(hudScale, hudScale, 1));
        var panel = new Color(0.06f, 0.08f, 0.09f, 0.72f);
        var green = new Color(0.45f, 0.95f, 0.55f);
        var amber = new Color(1f, 0.72f, 0.2f);
        var red = new Color(1f, 0.38f, 0.33f);
        var muted = new Color(0.62f, 0.68f, 0.7f);

        bool connected = Connected;
        var t = telemetry;

        // Top bar
        Fill(TopBar, panel);
        Text(new Rect(20, 12, 420, 30), "TERRAOPS  //  EXCAVATOR CONSOLE", null, true);
        Text(new Rect(20, 36, 420, 24), "SIMULATION ONLY – no real machinery is connected", amber);
        int minutes = Mathf.FloorToInt(siteOps.SiteClockMinutes);
        string clock = string.Format("{0:00}:{1:00}  {2}", minutes / 60, minutes % 60,
            !siteOps.HasSiteClock ? "UNSYNCED" : siteOps.SiteOnShift ? "WORK HOURS" : "OFF SHIFT");
        Text(new Rect(vw / 2f - 130, 48, 260, 16), clock, muted, false, TextAnchor.UpperCenter);
        if (siteOps.CanSkipMorning && GUI.Button(new Rect(vw / 2f + 200, 16, 145, 34), "SKIP TO 07:00", button))
            siteOps.SkipMorning();
        string linkText = SimulatingLinkLoss ? "LINK LOST (SIMULATED)" : connected ? "LINK OK" : "NO LINK";
        Text(new Rect(vw - 360, 12, 340, 30), linkText + (connected ? "  " + latencyMs.ToString("0") + " ms" : ""),
            connected ? green : red, true, TextAnchor.UpperRight);
        Text(new Rect(vw - 460, 36, 440, 24), siteOps.Active ? siteOps.ControlStatus
            : connected ? "SIM E-STOP: " + (t.estop ? "ENGAGED" : "clear")
            : connectionError, !siteOps.Active && connected && t.estop ? red : muted, false, TextAnchor.UpperRight);

        GUI.enabled = !siteOps.Active || siteOps.HasUnitView;
        if (GUI.Button(new Rect(vw / 2f - 190, 16, 180, 34),
            siteOps.Active ? "UNIT VIEW (F1)" : cabView ? "ORBIT VIEW (V)" : "CAB VIEW (V)", button))
        {
            if (siteOps.Active) siteOps.ToggleUnitView();
            else ToggleCabView();
        }
        GUI.enabled = true;
        if (GUI.Button(new Rect(vw / 2f + 10, 16, 180, 34), siteOps.Active ? "TELEOP (T)" : "SITE OPS (T)", button))
            siteOps.Toggle();

        // Left panel: safety/controls
        var lp = LeftPanel;
        bool live = connected && t != null && t.command_live;
        if (PanelsVisible && PanelHeader(lp, "OPERATOR CONTROL", ref openControl, live ? "ACTIVE" : "HOLD SHIFT", panel, live ? green : amber))
        {
        string ctl = AutoActive ? "LOCKED – autonomous dig"
            : live ? "ACTIVE" : ShiftHeld && requireRelease ? "RELEASE SHIFT, HOLD AGAIN" : "HOLD LEFT SHIFT";
        Text(new Rect(lp.x + 14, lp.y + 36, 300, 24), "Deadman: " + ctl, live ? green : amber);
        if (t != null)
        {
            Text(new Rect(lp.x + 14, lp.y + 62, 300, 24), "Drive input: fwd " + t.forward.ToString("0.0") +
                "  turn " + t.turn.ToString("0.0"), muted);
        }
        Text(new Rect(lp.x + 14, lp.y + 96, 300, 130),
            "Hold Left Shift (deadman)\nW / S  drive    A / D  turn\nQ / E  boom (manual)\nSpace  SIM E-STOP    R  reset\n" +
            "V  cab / orbit    F  auto-frame (" + (autoFrame ? "on" : "off") + ")\nH  hide panels    Right-drag  orbit/look    Scroll  zoom", muted);
        GUI.enabled = connected && !estopPending;
        if (GUI.Button(new Rect(lp.x + 14, lp.y + 236, 140, 34), "SIM E-STOP", button)) RequestEstop();
        GUI.enabled = connected && t != null && t.estop && !ShiftHeld;
        if (GUI.Button(new Rect(lp.x + 166, lp.y + 236, 150, 34), "RESET", button)) RequestReset();
        GUI.enabled = connected;
        if (GUI.Button(new Rect(lp.x + 14, lp.y + 280, 302, 34), "Simulate 3 s link loss", button)) SimulateLinkLoss();
        GUI.enabled = true;
        }

        if (PanelsVisible) DrawHealthPanel(panel, green, amber, red, muted);

        // Right panel: task
        var rp = RightPanel;
        float x = rp.x + 14, y = rp.y + 8;
        string status = Status;
        if (PanelsVisible && PanelHeader(rp, "EXCAVATION TASK", ref openTask, status.ToUpper(), panel, muted))
        {
        string statusText = status == "unassigned" ? "NO ZONE SELECTED" : status == "ready" ? "READY"
            : status == "running" ? "DIGGING" : status == "paused" ? "PAUSED" : "COMPLETE";
        var statusColor = status == "running" || status == "completed" ? green : status == "paused" ? red
            : status == "ready" ? amber : muted;
        Text(new Rect(x, y + 30, 300, 28), statusText, statusColor, true);
        if (t != null && status != "unassigned")
        {
            float pile = Mathf.Max(0.01f, t.pile_volume);
            float progress = Mathf.Clamp01(t.dump_volume / pile);
            Fill(new Rect(x, y + 62, 300, 14), new Color(1, 1, 1, 0.12f));
            Fill(new Rect(x, y + 62, 300 * progress, 14), green);
            Text(new Rect(x, y + 80, 300, 22), "Moved " + t.dump_volume.ToString("0.0") + " / " + pile.ToString("0.0")
                + " m³   cycles " + t.cycles + "   load " + t.load.ToString("0.0"), muted);
            Text(new Rect(x, y + 104, 300, 22), "Phase: " + PhaseLabel(t.phase), null, true);
            bool inDig = t.dig_distance >= t.min_reach && t.dig_distance <= t.max_reach;
            bool inDump = t.dump_distance >= t.min_reach && t.dump_distance <= t.max_reach;
            Text(new Rect(x, y + 132, 300, 22), "Dig zone distance  " + t.dig_distance.ToString("0.0") + " m",
                inDig ? green : amber);
            Text(new Rect(x, y + 154, 300, 22), "Dump zone distance " + t.dump_distance.ToString("0.0") + " m",
                inDump ? green : amber);
            Text(new Rect(x, y + 176, 300, 22), "Reach band " + t.min_reach.ToString("0") + "–" + t.max_reach.ToString("0") + " m", muted);
            if (!autoReady(t) && status == "ready")
                Text(new Rect(x, y + 198, 300, 40), "Drive so both zones are inside the reach band.", amber);
        }
        else Text(new Rect(x, y + 66, 300, 60), "Pick a dig site. The dump zone is placed beside it.", muted);

        GUI.enabled = connected && !taskPending && !AutoActive;
        if (GUI.Button(new Rect(x, y + 250, 300, 36), selecting ? "CLICK GROUND… (Esc cancels)" : "SELECT ZONE", button))
            selecting = !selecting;
        GUI.enabled = connected && !taskPending && (status == "ready" || status == "paused");
        if (GUI.Button(new Rect(x, y + 294, 300, 36), status == "paused" ? "RESUME" : "START DIG", button))
            StartCoroutine(SendTask("start", 0, 0, "Autonomous dig started. Keep the link up."));
        GUI.enabled = connected && !taskPending && (AutoActive || status == "ready");
        if (GUI.Button(new Rect(x, y + 338, 300, 36), "CANCEL TASK", button))
            StartCoroutine(SendTask("cancel", 0, 0, "Task cancelled. Machine stowing."));
        GUI.enabled = true;
        Text(new Rect(x, y + 384, 300, 84), taskMessage, string.IsNullOrEmpty(taskMessage) ? muted : (Color?)null);

        }

        if (PanelsVisible) DrawNetworkPanel(panel, green, amber, red, muted);

        // Bottom telemetry bar
        Fill(BottomBar, panel);
        if (t != null)
        {
            Text(new Rect(20, vh - 52, vw - 40, 24),
                "POS " + t.x.ToString("0.0") + ", " + t.z.ToString("0.0") + "   HDG " + t.yaw.ToString("0") + "°   SWING " +
                t.arm.ToString("0") + "°   BOOM " + t.boom.ToString("0") + "°   STICK " + t.stick.ToString("0") +
                "°   BUCKET " + t.bucket.ToString("0") + "°   PHASE " + PhaseLabel(t.phase), muted);
            Text(new Rect(20, vh - 28, vw - 40, 24), AutoActive && !t.autonomy_live
                ? "Autonomy paused: waiting for operator link" : selecting ? "Selecting zone: click the ground" : "", amber);
        }

        if (SimulatingLinkLoss || !connected)
        {
            Fill(new Rect(0, 0, vw, vh), new Color(0.5f, 0, 0, 0.18f));
            Text(new Rect(0, vh * 0.45f, vw, 40), SimulatingLinkLoss ? "LINK INTERRUPTED – machine failsafe active" : "NO LINK",
                red, true, TextAnchor.MiddleCenter);
        }
    }

    // Draws a panel background and a clickable header; returns true when the body should be drawn.
    bool PanelHeader(Rect r, string title, ref bool open, string summary, Color panel, Color summaryColor)
    {
        Fill(r, panel);
        Text(new Rect(r.x + 14, r.y + 8, 200, 24), title, null, true);
        if (!open && summary != null)
            Text(new Rect(r.x + 150, r.y + 10, 130, 22), summary, summaryColor, false, TextAnchor.UpperRight);
        var old = button.fontSize;
        button.fontSize = 14;
        if (GUI.Button(new Rect(r.xMax - 38, r.y + 6, 26, 24), open ? "-" : "+", button)) open = !open;
        button.fontSize = old;
        return open;
    }

    void Gauge(Rect r, string name, float value, Color good, Color warn, Color bad)
    {
        Text(new Rect(r.x, r.y - 3, 170, 22), name, null);
        Text(new Rect(r.x + 200, r.y - 3, 100, 22), value.ToString("0") + " %", null, false, TextAnchor.UpperRight);
        var bar = new Rect(r.x, r.y + 20, r.width, 10);
        Fill(bar, new Color(1, 1, 1, 0.12f));
        Fill(new Rect(bar.x, bar.y, bar.width * Mathf.Clamp01(value / 100f), bar.height),
            value >= 85f ? bad : value >= 60f ? warn : good);
    }

    void DrawHealthPanel(Color panel, Color green, Color amber, Color red, Color muted)
    {
        var hp = HealthPanel;
        var t = telemetry;
        bool bad = t != null && !string.IsNullOrEmpty(t.alert);
        if (!PanelHeader(hp, "MACHINE DIAGNOSTICS", ref openHealth, bad ? "FAULT" : "NOMINAL", panel, bad ? amber : green)) return;
        if (t == null) return;
        float k = 1f - Mathf.Exp(-8f * Time.deltaTime);
        gaugeLeft = Mathf.Lerp(gaugeLeft, t.torque_left, k);
        gaugeRight = Mathf.Lerp(gaugeRight, t.torque_right, k);
        gaugeHydraulic = Mathf.Lerp(gaugeHydraulic, t.hydraulic_load, k);
        float x = hp.x + 14, y = hp.y + 38;
        Gauge(new Rect(x, y, 300, 30), "Left track torque", gaugeLeft, green, amber, red);
        Gauge(new Rect(x, y + 40, 300, 30), "Right track torque", gaugeRight, green, amber, red);
        Gauge(new Rect(x, y + 80, 300, 30), "Hydraulic load", gaugeHydraulic, green, amber, red);

        string speed = Mathf.Abs(t.commanded_speed) > 0.05f
            ? "Speed " + t.actual_speed.ToString("0.00") + " of " + t.commanded_speed.ToString("0.00") + " m/s commanded ("
              + (100f * t.actual_speed / t.commanded_speed).ToString("0") + "%)"
            : "Speed: stationary";
        Text(new Rect(x, y + 118, 300, 22), speed, muted);
        bool hasAlert = !string.IsNullOrEmpty(t.alert);
        Text(new Rect(x, y + 142, 300, 60), hasAlert ? "! " + t.alert : "All systems nominal",
            hasAlert ? amber : green, hasAlert);

        Text(new Rect(x, y + 204, 300, 20), "INJECT FAULT (simulated)", muted);
        GUI.enabled = Connected && !taskPending;
        FaultButton(new Rect(x, y + 226, 146, 30), "Left track", "left_track", t.fault_left_track);
        FaultButton(new Rect(x + 154, y + 226, 146, 30), "Right track", "right_track", t.fault_right_track);
        FaultButton(new Rect(x, y + 262, 146, 30), "Hydraulics", "hydraulics", t.fault_hydraulics);
        FaultButton(new Rect(x + 154, y + 262, 146, 30), "Drivetrain", "drivetrain", t.fault_drivetrain);
        GUI.enabled = true;
    }

    void Preset(Rect r, string name, float latency, float jitter, float loss)
    {
        if (GUI.Button(r, name, button))
        {
            netLatency = latency;
            netJitter = jitter;
            netLoss = loss;
        }
    }

    float Slider(float y, float x, string name, float value, float max, string unit, Color muted)
    {
        Text(new Rect(x, y - 2, 90, 22), name, muted);
        value = GUI.HorizontalSlider(new Rect(x + 90, y + 6, 150, 18), value, 0f, max);
        Text(new Rect(x + 246, y - 2, 60, 22), value.ToString("0") + unit, null, false, TextAnchor.UpperRight);
        return value;
    }

    void DrawNetworkPanel(Color panel, Color green, Color amber, Color red, Color muted)
    {
        var np = NetworkPanel;
        float x = np.x + 14, y = np.y + 8;
        if (!PanelHeader(np, "NETWORK LINK (sim)", ref openNet, latencyMs.ToString("0") + " ms", panel, muted)) return;
        var small = button.fontSize;
        var smallPadding = button.padding;
        button.fontSize = 11;
        button.padding = new RectOffset(2, 2, 2, 2);
        Preset(new Rect(x, y + 28, 72, 26), "FIBER", 20, 3, 0);
        Preset(new Rect(x + 76, y + 28, 72, 26), "LTE", 80, 30, 1);
        Preset(new Rect(x + 152, y + 28, 72, 26), "SATELLITE", 600, 80, 3);
        Preset(new Rect(x + 228, y + 28, 72, 26), "CONGESTED", 250, 150, 10);
        button.fontSize = small;
        button.padding = smallPadding;
        netLatency = Slider(y + 62, x, "Latency", netLatency, 800f, " ms", muted);
        netJitter = Slider(y + 86, x, "Jitter", netJitter, 300f, " ms", muted);
        netLoss = Slider(y + 110, x, "Packet loss", netLoss, 30f, " %", muted);

        int received = 0, lost = 0;
        float sum = 0, max = 200f;
        for (int i = 0; i < sampleTotal; i++)
        {
            if (samples[i] < 0) { lost++; continue; }
            received++;
            sum += samples[i];
            max = Mathf.Max(max, samples[i]);
        }
        float average = received > 0 ? sum / received : 0f;
        float variance = 0;
        for (int i = 0; i < sampleTotal; i++)
            if (samples[i] >= 0) variance += (samples[i] - average) * (samples[i] - average);
        float measuredJitter = received > 1 ? Mathf.Sqrt(variance / received) : 0f;
        float lossPercent = sampleTotal > 0 ? 100f * lost / sampleTotal : 0f;
        string quality = average < 100f && lossPercent < 2f ? "GOOD" : average < 300f && lossPercent < 8f ? "FAIR" : "POOR";
        var qualityColor = quality == "GOOD" ? green : quality == "FAIR" ? amber : red;
        Text(new Rect(x, y + 138, 300, 22), "RTT " + average.ToString("0") + " ms   jitter " + measuredJitter.ToString("0")
            + "   loss " + lossPercent.ToString("0") + "%", muted);
        Text(new Rect(x + 200, y + 138, 100, 22), quality, qualityColor, true, TextAnchor.UpperRight);

        var graph = new Rect(x, y + 164, 300, 64);
        Fill(graph, new Color(1, 1, 1, 0.07f));
        float barWidth = graph.width / SampleCount;
        for (int i = 0; i < sampleTotal; i++)
        {
            int index = (sampleIndex - sampleTotal + i + SampleCount * 2) % SampleCount;
            float value = samples[index];
            float height = value < 0 ? graph.height : Mathf.Max(2f, graph.height * value / max);
            var color = value < 0 ? red : value < 100f ? green : value < 300f ? amber : red;
            Fill(new Rect(graph.x + i * barWidth, graph.yMax - height, Mathf.Max(1f, barWidth - 1f), height), color);
        }
    }

    void FaultButton(Rect r, string text, string system, float severity)
    {
        bool on = severity > 0.01f;
        if (GUI.Button(r, on ? text + " (ON)" : text, button))
            StartCoroutine(SendFault(system, on ? 0f : 0.7f));
    }

    static bool autoReady(Telemetry t)
    {
        return t.dig_distance >= t.min_reach && t.dig_distance <= t.max_reach
               && t.dump_distance >= t.min_reach && t.dump_distance <= t.max_reach;
    }
}
