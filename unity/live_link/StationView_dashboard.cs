using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using UnityEngine;
using UnityEngine.Networking;
#if !UNITY_WEBGL
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
#endif

/// <summary>
/// Interactive 3D Bottle-Filling Station Digital Twin & Direct Dashboard Bridge.
/// Attach to an empty GameObject in a new 3D scene with its default camera and light.
/// Hosts http://127.0.0.1:8001/state and /control for unity_live_link/dashboard.html.
/// </summary>
public class StationView_dashboard : MonoBehaviour
{
    public enum SimMode { Standalone, LivePython }
    public enum Policy { TwinAssisted, Baseline }

    [Header("Connection")]
    [SerializeField] private string stationUrl = "http://127.0.0.1:8000/state";
    [SerializeField] private SimMode startMode = SimMode.Standalone;
    [SerializeField] private int dashboardBridgePort = 8001;
    [SerializeField] private string dashboardHtmlPath = @"r:\DT\Project\DT_1.0\unity_live_link\dashboard.html";

    [Header("Simulation Constants (matches simulate_shift.py)")]
    [SerializeField] private float cycleSeconds = 5f;
    [SerializeField] private float valveOpenS = 2f;
    [SerializeField] private float nominalFlowMlS = 250f;
    [SerializeField] private float toleranceMl = 5f;
    [SerializeField] private float sensorSdMl = 1f;
    [SerializeField] private float driftMlPerBottle = 0.2f;
    [SerializeField] private float alertGapMl = 3f;
    [SerializeField] private int alertStreakTarget = 3;
    [SerializeField] private int inspectionInterval = 30;
    [SerializeField] private int repairDurationS = 120;
    [SerializeField] private int faultOnsetS = 7200;

    [Serializable]
    private class Reading
    {
        public int elapsed_s, bottle_id, low_streak, repair_remaining_s;
        public bool new_bottle;
        public float expected_fill_ml, measured_fill_ml;
        public string status, @event;
    }

    [Serializable]
    private class ControlCmd
    {
        public string action;
        public int speed;
        public string policy;
    }

    private struct TraceSample
    {
        public int t;
        public float v;
        public string evt;
    }

    private struct EventEntry
    {
        public int time;
        public string kind;
        public string text;
    }

    private class InteractableTag : MonoBehaviour
    {
        public string partId;
        public string title;
        public string hint;
        public int bottleSlot = -1;
    }

    private class BottleRig
    {
        public Transform root;
        public Transform liquid;
        public Transform cap;
        public Material liquidMat;
        public InteractableTag tag;
        public int bottleNumber;
        public float volumeMl = 500f;
        public bool filled;
        public bool isScrap;
    }

    private float ExpectedFillMl => nominalFlowMlS * valveOpenS;

    // Materials & Dynamic Lights
    private Shader litShader;
    private Material fallbackBaseMat;
    private bool isUrp;
    private Material matSteel, matDarkFrame, matBelt, matGlass, matCap, matBrass;
    private Material matLampGreen, matLampAmber, matLampRed, matLaser, matStream, matHmiScreen;
    private Light fillSpotLight, beaconLight;

    // Animated Mechanisms
    private readonly List<Transform> beltSlats = new List<Transform>();
    private readonly List<BottleRig> bottles = new List<BottleRig>();
    private Transform nozzleHead, nozzleStream, diverterArm, tankSightLiquid;
    private float beltPhase;
    private float fillProgress = 1f;
    private float diverterAngle;
    private float manualDiverterTestTimer;
    private float tankLevel = 0.92f;

    // Camera Orbit
    private Camera mainCam;
    private float camYaw = 26f;
    private float camPitch = 19f;
    private float camDistance = 8.4f;
    private readonly Vector3 camTarget = new Vector3(0f, 1.35f, 0f);
    private bool isDraggingCamera;
    private float dragAccumulated;

    // Simulation State
    private SimMode mode;
    private Policy policy = Policy.TwinAssisted;
    private bool autoStopOnAlert = true;
    private bool showTuning;
    private Reading current;
    private readonly List<float> history = new List<float>(30);
    private readonly List<TraceSample> recentTrace = new List<TraceSample>(64);
    private readonly List<EventEntry> eventLog = new List<EventEntry>(50);
    private bool faultOnsetLogged;
    private string connectionText = "Standalone Simulator";
    private string lastStop = "";
    private bool online;
    private bool paused;
    private int speedMultiplier = 5;
    private float simAccumulator;

    // Standalone Counters
    private System.Random rng = new System.Random(42);
    private int simElapsedS, simBottleId, simAffected, simStreak, simRepairUntil;
    private bool simFaultActive, simRepaired;
    private int totalAcceptable, totalScrap, totalFalsePauses;

    // Interactive Hover / Inspection / Toast
    private InteractableTag hoveredPart;
    private int inspectedBottleId = -1;
    private float inspectedVolumeMl;
    private float inspectedExpectedMl = 500f;
    private string toastMessage = "";
    private float toastTimer;
    private float hudHeight = 460f;
    private Rect hudRect = new Rect(12, 12, 385, 460);

    // Procedural Audio
    private AudioSource audioSource;
    private AudioClip chimeClip, warnClip, alarmClip, clickClip;
    private bool muted;

    // Direct Dashboard HTTP Bridge (#if !UNITY_WEBGL)
    private readonly ConcurrentQueue<Action> mainThreadActions = new ConcurrentQueue<Action>();
    private readonly object stateLock = new object();
    private string latestStateJson = "{}";
    private string resolvedDashboardPath = "";
    private string dashboardStatus = "WebGL (bridge disabled)";
    private string lanUrl = "";
    private bool hudCollapsed;
    private GUIStyle uiPanelStyle, uiBoxStyle, uiBtnStyle, uiPrimaryBtnStyle, uiTitleStyle, uiMutedStyle;
    private Texture2D texPanel, texBox, texBtn, texBtnHover, texPrimary, texPrimaryHover;
#if !UNITY_WEBGL
    private TcpListener dashboardListener;
    private Thread dashboardThread;
    private volatile bool listenerRunning;
#endif

    // Palette
    private static readonly Color OkColor = new Color(0.06f, 0.78f, 0.80f);
    private static readonly Color AmberColor = new Color(1.00f, 0.62f, 0.06f);
    private static readonly Color ScrapColor = new Color(0.95f, 0.22f, 0.20f);
    private static readonly Color GreenColor = new Color(0.14f, 0.88f, 0.42f);

    private void Awake()
    {
        Application.runInBackground = true;
        mode = startMode;
        InitMaterials();
        BuildEnvironmentAndMachine();
        BuildBottlePipeline();
        BuildAudio();
    }

    private void Start()
    {
        ResolveDashboardFile();
        ResetStandaloneShift(jumpNearFault: false);
        StartDashboardBridge();
        StartCoroutine(PollPythonLoop());
    }

    private void ResolveDashboardFile()
    {
        string[] candidates =
        {
            dashboardHtmlPath,
            Path.Combine(Application.streamingAssetsPath, "dashboard.html"),
            Path.Combine(Directory.GetCurrentDirectory(), "dashboard.html"),
            Path.Combine(Directory.GetCurrentDirectory(), "unity_live_link", "dashboard.html")
        };
        foreach (string p in candidates)
        {
            if (!string.IsNullOrEmpty(p) && File.Exists(p))
            {
                resolvedDashboardPath = p;
                break;
            }
        }
    }

    private void OnDestroy() => StopDashboardBridge();
    private void OnApplicationQuit() => StopDashboardBridge();

    // ---------------- Dashboard HTTP Bridge (LAN + Localhost) ----------------
    private static string GetLocalIPv4()
    {
#if !UNITY_WEBGL
        try
        {
            string fallback = null;
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                string desc = (ni.Description ?? "") + " " + (ni.Name ?? "");
                if (desc.IndexOf("Virtual", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    desc.IndexOf("VMware", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    desc.IndexOf("Hyper-V", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    desc.IndexOf("vEthernet", StringComparison.OrdinalIgnoreCase) >= 0)
                    continue;

                IPInterfaceProperties props = ni.GetIPProperties();
                bool hasGateway = props.GatewayAddresses != null && props.GatewayAddresses.Count > 0;
                foreach (UnicastIPAddressInformation ip in props.UnicastAddresses)
                {
                    if (ip.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip.Address))
                    {
                        string s = ip.Address.ToString();
                        if (s.StartsWith("169.254.")) continue;
                        if (hasGateway && ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211) return s;
                        if (hasGateway && fallback == null) fallback = s;
                        if (fallback == null) fallback = s;
                    }
                }
            }
            if (!string.IsNullOrEmpty(fallback)) return fallback;
        }
        catch { }
#endif
        return "127.0.0.1";
    }

    private void StartDashboardBridge()
    {
#if !UNITY_WEBGL
        try
        {
            dashboardListener = new TcpListener(IPAddress.Any, dashboardBridgePort);
            dashboardListener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            dashboardListener.Start();
            listenerRunning = true;
            dashboardThread = new Thread(DashboardServerLoop) { IsBackground = true };
            dashboardThread.Start();
            string ip = GetLocalIPv4();
            lanUrl = $"http://{ip}:{dashboardBridgePort}/";
            dashboardStatus = $"LAN Share: {lanUrl}";
        }
        catch (Exception ex)
        {
            dashboardStatus = $"Dashboard Link unavailable: {ex.Message}";
        }
#endif
    }

    private void StopDashboardBridge()
    {
#if !UNITY_WEBGL
        listenerRunning = false;
        try { dashboardListener?.Stop(); } catch { }
        dashboardListener = null;
#endif
    }

#if !UNITY_WEBGL
    private void DashboardServerLoop()
    {
        while (listenerRunning && dashboardListener != null)
        {
            TcpClient client;
            try { client = dashboardListener.AcceptTcpClient(); }
            catch { break; }
            ThreadPool.QueueUserWorkItem(_ => HandleDashboardClient(client));
        }
    }

    private void HandleDashboardClient(TcpClient client)
    {
        try
        {
            using (client)
            {
                client.ReceiveTimeout = 3000;
                client.SendTimeout = 5000;
                NetworkStream stream = client.GetStream();
                byte[] buf = new byte[4096];
                int read = stream.Read(buf, 0, buf.Length);
                if (read <= 0) return;

                string rawReq = Encoding.UTF8.GetString(buf, 0, read);
                int lineEnd = rawReq.IndexOf("\r\n", StringComparison.Ordinal);
                string firstLine = lineEnd > 0 ? rawReq.Substring(0, lineEnd) : rawReq;
                string[] parts = firstLine.Split(' ');
                if (parts.Length < 2) return;

                string method = parts[0].ToUpperInvariant();
                string rawTarget = parts[1];
                int qIdx = rawTarget.IndexOf('?');
                string path = qIdx >= 0 ? rawTarget.Substring(0, qIdx) : rawTarget;

                if (method == "OPTIONS")
                {
                    WriteHttpResponse(stream, "204 No Content", "text/plain", Array.Empty<byte>());
                    return;
                }

                if ((path == "/" || path == "/dashboard.html") && method == "GET")
                {
                    if (!string.IsNullOrEmpty(resolvedDashboardPath) && File.Exists(resolvedDashboardPath))
                    {
                        byte[] htmlBytes = File.ReadAllBytes(resolvedDashboardPath);
                        WriteHttpResponse(stream, "200 OK", "text/html; charset=utf-8", htmlBytes);
                        return;
                    }
                }

                if (path == "/state" && method == "GET")
                {
                    string payload;
                    lock (stateLock) payload = latestStateJson;
                    WriteHttpResponse(stream, "200 OK", "application/json; charset=utf-8", Encoding.UTF8.GetBytes(payload));
                    return;
                }

                WriteHttpResponse(stream, "404 Not Found", "text/plain", Encoding.UTF8.GetBytes("Not found"));
            }
        }
        catch { }
    }

    private static void WriteHttpResponse(NetworkStream stream, string status, string contentType, byte[] body)
    {
        var hdr = new StringBuilder();
        hdr.Append("HTTP/1.1 ").Append(status).Append("\r\n");
        hdr.Append("Content-Type: ").Append(contentType).Append("\r\n");
        hdr.Append("Content-Length: ").Append(body.Length).Append("\r\n");
        hdr.Append("Cache-Control: no-store\r\n");
        hdr.Append("Access-Control-Allow-Origin: *\r\n");
        hdr.Append("Access-Control-Allow-Methods: GET, OPTIONS\r\n");
        hdr.Append("Access-Control-Allow-Private-Network: true\r\n");
        hdr.Append("Connection: close\r\n\r\n");
        byte[] hdrBytes = Encoding.ASCII.GetBytes(hdr.ToString());
        stream.Write(hdrBytes, 0, hdrBytes.Length);
        if (body.Length > 0) stream.Write(body, 0, body.Length);
        stream.Flush();
    }
#endif

    private void PublishStateSnapshot()
    {
        if (current == null) return;
        CultureInfo inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder(1024);
        sb.Append('{');
        sb.Append("\"elapsed_s\":").Append(current.elapsed_s).Append(',');
        sb.Append("\"bottle_id\":").Append(current.bottle_id).Append(',');
        sb.Append("\"new_bottle\":").Append(current.new_bottle ? "true" : "false").Append(',');
        sb.Append("\"expected_fill_ml\":").Append(current.expected_fill_ml.ToString("F2", inv)).Append(',');
        sb.Append("\"measured_fill_ml\":").Append(current.measured_fill_ml.ToString("F4", inv)).Append(',');
        sb.Append("\"low_streak\":").Append(current.low_streak).Append(',');
        sb.Append("\"status\":\"").Append(EscapeJson(current.status)).Append("\",");
        sb.Append("\"repair_remaining_s\":").Append(current.repair_remaining_s).Append(',');
        sb.Append("\"event\":\"").Append(EscapeJson(current.@event)).Append("\",");
        sb.Append("\"policy\":\"").Append(policy == Policy.TwinAssisted ? "Twin-assisted" : "Baseline").Append("\",");
        sb.Append("\"speed\":").Append(speedMultiplier).Append(',');
        sb.Append("\"paused\":").Append(paused ? "true" : "false").Append(',');
        sb.Append("\"fault_active\":").Append((simFaultActive && !simRepaired) ? "true" : "false").Append(',');
        sb.Append("\"acceptable\":").Append(totalAcceptable).Append(',');
        sb.Append("\"scrap\":").Append(totalScrap).Append(',');
        sb.Append("\"false_pauses\":").Append(totalFalsePauses).Append(',');
        sb.Append("\"tank_level\":").Append((tankLevel * 100f).ToString("F1", inv)).Append(',');
        sb.Append("\"drift_rate\":").Append(driftMlPerBottle.ToString("F2", inv)).Append(',');
        sb.Append("\"recent\":[");
        for (int i = 0; i < recentTrace.Count; i++)
        {
            if (i > 0) sb.Append(',');
            TraceSample s = recentTrace[i];
            sb.Append('[').Append(s.t).Append(',')
              .Append(s.v.ToString("F4", inv)).Append(",\"")
              .Append(EscapeJson(s.evt)).Append("\"]");
        }
        sb.Append("],\"event_log\":[");
        for (int i = 0; i < eventLog.Count; i++)
        {
            if (i > 0) sb.Append(',');
            EventEntry ev = eventLog[i];
            sb.Append("{\"time\":").Append(ev.time)
              .Append(",\"kind\":\"").Append(EscapeJson(ev.kind))
              .Append("\",\"text\":\"").Append(EscapeJson(ev.text)).Append("\"}");
        }
        sb.Append("]}");

        lock (stateLock)
            latestStateJson = sb.ToString();
    }

    private static string EscapeJson(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        return s.Replace("\\", "\\\\").Replace("\"", "\\\"");
    }

    // ---------------- Scene & Material Setup ----------------
    private void InitMaterials()
    {
        GameObject probe = GameObject.CreatePrimitive(PrimitiveType.Cube);
        fallbackBaseMat = probe.GetComponent<Renderer>().sharedMaterial;
        Destroy(probe);

        litShader = Shader.Find("Universal Render Pipeline/Lit");
        isUrp = litShader != null || (fallbackBaseMat != null && fallbackBaseMat.shader.name.Contains("Universal"));
        if (litShader == null) litShader = Shader.Find("Standard");
        if (litShader == null && fallbackBaseMat != null) litShader = fallbackBaseMat.shader;

        matSteel = MakeMat(new Color(0.72f, 0.76f, 0.80f), 0.86f, 0.76f);
        matDarkFrame = MakeMat(new Color(0.18f, 0.22f, 0.26f), 0.45f, 0.45f);
        matBelt = MakeMat(new Color(0.11f, 0.14f, 0.17f), 0.08f, 0.22f);
        matBrass = MakeMat(new Color(0.78f, 0.62f, 0.24f), 0.85f, 0.70f);
        matCap = MakeMat(new Color(0.12f, 0.45f, 0.52f), 0.20f, 0.65f);
        matGlass = MakeMat(new Color(0.84f, 0.95f, 0.98f, 0.24f), 0.10f, 0.95f, transparent: true);

        matLampGreen = MakeMat(GreenColor * 0.25f, 0.1f, 0.8f);
        matLampAmber = MakeMat(AmberColor * 0.25f, 0.1f, 0.8f);
        matLampRed = MakeMat(ScrapColor * 0.25f, 0.1f, 0.8f);
        matLaser = MakeMat(OkColor, 0f, 0.9f, emission: OkColor * 1.6f);
        matStream = MakeMat(OkColor, 0.05f, 0.92f, emission: OkColor * 0.7f);
        matHmiScreen = MakeMat(new Color(0.05f, 0.16f, 0.20f), 0.1f, 0.9f, emission: OkColor * 0.45f);
    }

    private Material MakeMat(Color color, float metallic, float smoothness, Color? emission = null, bool transparent = false)
    {
        Material mat = litShader != null ? new Material(litShader) : new Material(fallbackBaseMat);
        SetMatColor(mat, color);
        mat.SetFloat("_Metallic", metallic);
        mat.SetFloat(isUrp ? "_Smoothness" : "_Glossiness", smoothness);

        if (transparent)
        {
            if (isUrp)
            {
                mat.SetFloat("_Surface", 1f);
                mat.SetFloat("_Blend", 0f);
                mat.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
            }
            else
            {
                mat.SetFloat("_Mode", 3f);
                mat.EnableKeyword("_ALPHABLEND_ON");
            }
            mat.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.SrcAlpha);
            mat.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
            mat.SetInt("_ZWrite", 0);
            mat.renderQueue = 3000;
        }

        if (emission.HasValue)
        {
            mat.EnableKeyword("_EMISSION");
            mat.SetColor("_EmissionColor", emission.Value);
        }
        return mat;
    }

    private static void SetMatColor(Material mat, Color c)
    {
        if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", c);
        if (mat.HasProperty("_Color")) mat.SetColor("_Color", c);
    }

    private static void SetEmission(Material mat, Color c)
    {
        mat.EnableKeyword("_EMISSION");
        mat.SetColor("_EmissionColor", c);
    }

    private GameObject Part(string label, PrimitiveType type, Vector3 pos, Vector3 scale, Material mat, Transform parent = null, bool collider = false)
    {
        GameObject go = GameObject.CreatePrimitive(type);
        go.name = label;
        go.transform.SetParent(parent != null ? parent : transform, false);
        go.transform.localPosition = pos;
        go.transform.localScale = scale;
        if (mat != null) go.GetComponent<Renderer>().sharedMaterial = mat;
        if (!collider)
        {
            Collider col = go.GetComponent<Collider>();
            if (col != null) Destroy(col);
        }
        return go;
    }

    private static InteractableTag Tag(GameObject go, string id, string title, string hint, int bottleSlot = -1)
    {
        InteractableTag tag = go.AddComponent<InteractableTag>();
        tag.partId = id;
        tag.title = title;
        tag.hint = hint;
        tag.bottleSlot = bottleSlot;
        return tag;
    }

    private void BuildEnvironmentAndMachine()
    {
        Part("Floor", PrimitiveType.Cube, new Vector3(0f, -0.05f, 0f), new Vector3(22f, 0.1f, 14f),
            MakeMat(new Color(0.10f, 0.12f, 0.15f), 0.1f, 0.35f));
        Part("SafetyPad", PrimitiveType.Cube, new Vector3(0f, 0.005f, 0f), new Vector3(9.6f, 0.02f, 3.2f),
            MakeMat(new Color(0.16f, 0.19f, 0.22f), 0.15f, 0.45f));

        Part("ConveyorBed", PrimitiveType.Cube, new Vector3(0f, 0.68f, 0f), new Vector3(8.8f, 0.16f, 1.15f), matDarkFrame);
        Part("RailFront", PrimitiveType.Cube, new Vector3(0f, 0.88f, -0.62f), new Vector3(8.8f, 0.14f, 0.06f), matSteel);
        Part("RailBack", PrimitiveType.Cube, new Vector3(0f, 0.88f, 0.62f), new Vector3(8.8f, 0.14f, 0.06f), matSteel);

        foreach (float lx in new[] { -3.8f, -1.3f, 1.3f, 3.8f })
        {
            foreach (float lz in new[] { -0.48f, 0.48f })
            {
                Part("Leg", PrimitiveType.Cylinder, new Vector3(lx, 0.34f, lz), new Vector3(0.10f, 0.34f, 0.10f), matDarkFrame);
                Part("Foot", PrimitiveType.Cylinder, new Vector3(lx, 0.03f, lz), new Vector3(0.20f, 0.03f, 0.20f), matSteel);
            }
        }

        foreach (float ex in new[] { -4.4f, 4.4f })
        {
            GameObject drum = Part("Drum", PrimitiveType.Cylinder, new Vector3(ex, 0.68f, 0f), new Vector3(0.22f, 0.58f, 0.22f), matSteel);
            drum.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
        }
        for (int i = 0; i < 22; i++)
        {
            GameObject slat = Part($"Slat_{i}", PrimitiveType.Cube, new Vector3(-4.2f + i * 0.40f, 0.77f, 0f),
                new Vector3(0.32f, 0.03f, 1.05f), matBelt);
            beltSlats.Add(slat.transform);
        }

        Part("GantryLeft", PrimitiveType.Cube, new Vector3(-0.95f, 1.85f, 0.72f), new Vector3(0.16f, 2.3f, 0.16f), matDarkFrame);
        Part("GantryRight", PrimitiveType.Cube, new Vector3(0.95f, 1.85f, 0.72f), new Vector3(0.16f, 2.3f, 0.16f), matDarkFrame);
        Part("GantryBridge", PrimitiveType.Cube, new Vector3(0f, 2.95f, 0.36f), new Vector3(2.2f, 0.18f, 0.88f), matDarkFrame);

        GameObject tank = Part("SurgeTank", PrimitiveType.Cylinder, new Vector3(-0.45f, 3.65f, 0.36f), new Vector3(1.1f, 0.65f, 1.1f), matSteel, collider: true);
        Tag(tank, "tank", "Supply Surge Tank", "Click to refill tank level to 100%");
        Part("TankCap", PrimitiveType.Sphere, new Vector3(-0.45f, 4.25f, 0.36f), new Vector3(1.1f, 0.45f, 1.1f), matSteel);
        Part("SightGlass", PrimitiveType.Cylinder, new Vector3(-0.45f, 3.65f, -0.22f), new Vector3(0.08f, 0.48f, 0.08f), matGlass);
        tankSightLiquid = Part("SightLiquid", PrimitiveType.Cylinder, new Vector3(-0.45f, 3.62f, -0.22f), new Vector3(0.055f, 0.40f, 0.055f), matStream).transform;

        Part("FeedPipe", PrimitiveType.Cylinder, new Vector3(0f, 2.82f, 0f), new Vector3(0.14f, 0.35f, 0.14f), matSteel);
        GameObject valve = Part("SolenoidValve", PrimitiveType.Cube, new Vector3(0f, 2.68f, 0f), new Vector3(0.36f, 0.28f, 0.36f), matBrass, collider: true);
        Tag(valve, "valve", "Solenoid Valve", "Click to inject or clear flow-loss fault");

        GameObject nozzleGo = Part("NozzleHead", PrimitiveType.Cylinder, new Vector3(0f, 2.32f, 0f), new Vector3(0.24f, 0.26f, 0.24f), matSteel, collider: true);
        Tag(nozzleGo, "nozzle", "Filling Nozzle", "Click to recalibrate valve (120 s repair)");
        nozzleHead = nozzleGo.transform;
        Part("NozzleTip", PrimitiveType.Cylinder, new Vector3(0f, -0.26f, 0f), new Vector3(0.09f, 0.12f, 0.09f), matBrass, nozzleHead);

        nozzleStream = Part("LiquidStream", PrimitiveType.Cylinder, new Vector3(0f, 1.68f, 0f), new Vector3(0.065f, 0.45f, 0.065f), matStream).transform;
        nozzleStream.gameObject.SetActive(false);

        Part("SensorPost", PrimitiveType.Cube, new Vector3(0.75f, 1.25f, 0.72f), new Vector3(0.10f, 0.9f, 0.10f), matDarkFrame);
        Part("SensorEmitter", PrimitiveType.Cube, new Vector3(0.75f, 1.48f, 0.56f), new Vector3(0.14f, 0.12f, 0.18f), matBrass);
        Part("LaserBeam", PrimitiveType.Cylinder, new Vector3(0.75f, 1.48f, 0f), new Vector3(0.02f, 0.56f, 0.02f), matLaser)
            .transform.localRotation = Quaternion.Euler(90f, 0f, 0f);

        GameObject diverterPivot = new GameObject("DiverterPivot");
        diverterPivot.transform.SetParent(transform, false);
        diverterPivot.transform.localPosition = new Vector3(2.1f, 0.98f, 0.65f);
        diverterArm = diverterPivot.transform;
        GameObject paddle = Part("DiverterPaddle", PrimitiveType.Cube, new Vector3(0f, 0f, -0.25f), new Vector3(0.16f, 0.22f, 0.60f), matBrass, diverterArm, collider: true);
        Tag(paddle, "diverter", "Reject Diverter Arm", "Click to test reject diverter gate");

        GameObject hmi = Part("HmiCabinet", PrimitiveType.Cube, new Vector3(2.85f, 0.95f, 0.95f), new Vector3(0.85f, 1.9f, 0.55f), matDarkFrame, collider: true);
        Tag(hmi, "hmi", "HMI Control Panel", "Click to toggle Policy (Twin <-> Baseline)");
        GameObject screen = Part("HmiScreen", PrimitiveType.Cube, new Vector3(2.85f, 1.42f, 0.66f), new Vector3(0.62f, 0.44f, 0.04f), matHmiScreen, collider: true);
        screen.transform.localRotation = Quaternion.Euler(-15f, 0f, 0f);
        Tag(screen, "hmi", "HMI Screen", "Click to toggle Policy (Twin <-> Baseline)");

        Part("TowerPole", PrimitiveType.Cylinder, new Vector3(2.85f, 2.20f, 0.95f), new Vector3(0.07f, 0.32f, 0.07f), matSteel);
        Tag(Part("LampGreen", PrimitiveType.Cylinder, new Vector3(2.85f, 2.52f, 0.95f), new Vector3(0.24f, 0.09f, 0.24f), matLampGreen, collider: true),
            "hmi", "Stack Light", "Click to toggle Policy (Twin <-> Baseline)");
        Tag(Part("LampAmber", PrimitiveType.Cylinder, new Vector3(2.85f, 2.71f, 0.95f), new Vector3(0.24f, 0.09f, 0.24f), matLampAmber, collider: true),
            "hmi", "Stack Light", "Click to toggle Policy (Twin <-> Baseline)");
        Tag(Part("LampRed", PrimitiveType.Cylinder, new Vector3(2.85f, 2.90f, 0.95f), new Vector3(0.24f, 0.09f, 0.24f), matLampRed, collider: true),
            "hmi", "Stack Light", "Click to toggle Policy (Twin <-> Baseline)");

        GameObject spotGo = new GameObject("FillSpotLight");
        spotGo.transform.SetParent(transform, false);
        spotGo.transform.localPosition = new Vector3(0f, 3.3f, -1.2f);
        spotGo.transform.LookAt(transform.TransformPoint(new Vector3(0f, 1.1f, 0f)));
        fillSpotLight = spotGo.AddComponent<Light>();
        fillSpotLight.type = LightType.Spot;
        fillSpotLight.range = 10f;
        fillSpotLight.spotAngle = 55f;
        fillSpotLight.intensity = 2.8f;
        fillSpotLight.color = new Color(0.92f, 0.97f, 1f);

        GameObject beaconGo = new GameObject("BeaconPointLight");
        beaconGo.transform.SetParent(transform, false);
        beaconGo.transform.localPosition = new Vector3(2.85f, 2.8f, 0.95f);
        beaconLight = beaconGo.AddComponent<Light>();
        beaconLight.type = LightType.Point;
        beaconLight.range = 4.5f;
        beaconLight.intensity = 1.6f;
        beaconLight.color = GreenColor;

        mainCam = Camera.main;
        UpdateCamera();
    }

    private void BuildBottlePipeline()
    {
        for (int i = 0; i < 5; i++)
        {
            GameObject root = new GameObject($"Bottle_{i}");
            root.transform.SetParent(transform, false);

            Material liqMat = MakeMat(OkColor, 0.05f, 0.90f, emission: OkColor * 0.25f);
            Part("Base", PrimitiveType.Cylinder, new Vector3(0f, 0.03f, 0f), new Vector3(0.46f, 0.03f, 0.46f), matGlass, root.transform);
            GameObject body = Part("GlassBody", PrimitiveType.Cylinder, new Vector3(0f, 0.38f, 0f), new Vector3(0.46f, 0.34f, 0.46f), matGlass, root.transform, collider: true);
            InteractableTag bTag = Tag(body, "bottle", "Bottle", "Click to inspect fill volume & twin residual", i);
            Part("Shoulder", PrimitiveType.Sphere, new Vector3(0f, 0.71f, 0f), new Vector3(0.45f, 0.22f, 0.45f), matGlass, root.transform);
            Part("Neck", PrimitiveType.Cylinder, new Vector3(0f, 0.85f, 0f), new Vector3(0.18f, 0.08f, 0.18f), matGlass, root.transform);
            Transform liq = Part("Liquid", PrimitiveType.Cylinder, new Vector3(0f, 0.35f, 0f), new Vector3(0.39f, 0.31f, 0.39f), liqMat, root.transform).transform;
            Transform cap = Part("Cap", PrimitiveType.Cylinder, new Vector3(0f, 0.94f, 0f), new Vector3(0.21f, 0.045f, 0.21f), matCap, root.transform).transform;

            bool alreadyFilled = i > 2;
            cap.gameObject.SetActive(alreadyFilled);
            liq.gameObject.SetActive(alreadyFilled);

            bottles.Add(new BottleRig
            {
                root = root.transform,
                liquid = liq,
                cap = cap,
                liquidMat = liqMat,
                tag = bTag,
                filled = alreadyFilled
            });
        }
    }

    private void BuildAudio()
    {
        audioSource = gameObject.AddComponent<AudioSource>();
        audioSource.playOnAwake = false;
        audioSource.volume = 0.20f;
        chimeClip = CreateTone(680f, 0.07f);
        warnClip = CreateTone(430f, 0.14f);
        alarmClip = CreateTone(250f, 0.28f);
        clickClip = CreateTone(880f, 0.04f);
    }

    private static AudioClip CreateTone(float hz, float duration)
    {
        int sr = 22050;
        int n = Mathf.Max(1, Mathf.RoundToInt(sr * duration));
        float[] data = new float[n];
        for (int i = 0; i < n; i++)
            data[i] = Mathf.Sin(2f * Mathf.PI * hz * i / sr) * (1f - (float)i / n);
        AudioClip clip = AudioClip.Create($"Tone_{hz}", n, 1, sr, false);
        clip.SetData(data, 0);
        return clip;
    }

    private void PlaySound(AudioClip clip)
    {
        if (!muted && audioSource != null && clip != null)
            audioSource.PlayOneShot(clip);
    }

    private void ShowToast(string msg)
    {
        toastMessage = msg;
        toastTimer = 2.8f;
    }

    private void AddEventLog(int elapsedS, string kind, string text)
    {
        eventLog.Insert(0, new EventEntry { time = elapsedS, kind = kind, text = text });
        if (eventLog.Count > 50) eventLog.RemoveAt(eventLog.Count - 1);
    }

    private void ResetStandaloneShift(bool jumpNearFault)
    {
        rng = new System.Random(42);
        simElapsedS = jumpNearFault ? Mathf.Max(0, faultOnsetS - 15) : 0;
        simBottleId = simElapsedS / Mathf.RoundToInt(cycleSeconds);
        simAffected = simStreak = simRepairUntil = 0;
        simFaultActive = simRepaired = faultOnsetLogged = false;
        totalAcceptable = simBottleId;
        totalScrap = totalFalsePauses = 0;
        tankLevel = 0.92f;
        lastStop = "";
        inspectedBottleId = -1;
        history.Clear();
        recentTrace.Clear();
        eventLog.Clear();
        AddEventLog(simElapsedS, "info", jumpNearFault ? "Jumped near fault onset (01:59:45)" : "Shift started");
        StepStandaloneTick();
    }

    private float NextGaussian()
    {
        double u1 = 1.0 - rng.NextDouble();
        double u2 = 1.0 - rng.NextDouble();
        return (float)(Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Sin(2.0 * Math.PI * u2));
    }

    private void StepStandaloneTick()
    {
        int stepS = Mathf.RoundToInt(cycleSeconds);
        simElapsedS += stepS;
        if (simElapsedS > 8 * 3600) { paused = true; ShowToast("8-hour shift complete!"); PublishStateSnapshot(); return; }

        if (simElapsedS >= faultOnsetS && !simRepaired)
        {
            simFaultActive = true;
            if (!faultOnsetLogged)
            {
                faultOnsetLogged = true;
                AddEventLog(simElapsedS, "onset", $"Scheduled flow-loss fault onset (-{driftMlPerBottle:F2} mL/bottle)");
            }
        }

        bool newBottle = simElapsedS > simRepairUntil;
        string evt = "";
        float expected = ExpectedFillMl;
        float measured = current != null ? current.measured_fill_ml : expected;

        if (newBottle)
        {
            if (simFaultActive && !simRepaired) simAffected++;
            float actual = Mathf.Max(0f, expected - (simFaultActive && !simRepaired ? simAffected * driftMlPerBottle : 0f));
            measured = actual + NextGaussian() * sensorSdMl;
            simBottleId++;
            tankLevel = Mathf.Max(0.18f, tankLevel - 0.008f);

            if (Mathf.Abs(actual - expected) > toleranceMl) totalScrap++;
            else totalAcceptable++;

            simStreak = (expected - measured > alertGapMl) ? simStreak + 1 : 0;
            bool twinAlert = policy == Policy.TwinAssisted && simStreak >= alertStreakTarget;
            bool inspFail = simBottleId % inspectionInterval == 0 && Mathf.Abs(measured - expected) > toleranceMl;

            if (twinAlert || inspFail)
            {
                evt = twinAlert ? "TWIN ALERT" : "Inspection failure";
                if (autoStopOnAlert || inspFail)
                {
                    TriggerRepair(evt, simFaultActive && !simRepaired);
                }
                else
                {
                    lastStop = $"{evt} (Manual Mode — click Nozzle or press R!)";
                    AddEventLog(simElapsedS, twinAlert ? "twin" : "insp", $"{evt} on bottle #{simBottleId} ({measured:F2} mL) — awaiting manual repair");
                    PlaySound(alarmClip);
                    ShowToast("TWIN ALERT! Click Nozzle or press R to repair!");
                }
            }
        }
        else
        {
            simStreak = 0;
            if (simElapsedS == simRepairUntil)
            {
                evt = "Repair complete";
                AddEventLog(simElapsedS, "ok", "Valve recalibration complete — nominal 250 mL/s flow restored");
                ShowToast("Valve recalibrated — nominal flow restored");
            }
        }

        ApplyReading(new Reading
        {
            elapsed_s = simElapsedS,
            bottle_id = simBottleId,
            new_bottle = newBottle,
            expected_fill_ml = expected,
            measured_fill_ml = measured,
            low_streak = simStreak,
            status = simElapsedS < simRepairUntil ? "repair" : "running",
            repair_remaining_s = Mathf.Max(0, simRepairUntil - simElapsedS),
            @event = evt
        }, "Standalone Simulator");
    }

    private void TriggerRepair(string reason, bool wasFaulty)
    {
        simRepairUntil = simElapsedS + repairDurationS;
        simStreak = 0;
        if (wasFaulty) { simRepaired = true; simFaultActive = false; simAffected = 0; }
        else totalFalsePauses++;
        lastStop = $"{reason}  |  bottle {simBottleId}  |  {Clock(simElapsedS)}";
        string kind = reason.Contains("TWIN") ? "twin" : reason.Contains("Inspection") ? "insp" : "onset";
        string detail = wasFaulty ? "Fault active — 120 s recalibration started" : "False intervention (no fault active) — 120 s pause";
        AddEventLog(simElapsedS, kind, $"{reason} at bottle #{simBottleId} · {detail}");
        PlaySound(alarmClip);
        ShowToast($"{reason} — Recalibrating valve (120 s)");
    }

    private IEnumerator PollPythonLoop()
    {
        while (true)
        {
            if (mode == SimMode.LivePython)
            {
                using (UnityWebRequest req = UnityWebRequest.Get(stationUrl))
                {
                    req.timeout = 2;
                    UnityWebRequestAsyncOperation op = null;
                    try { op = req.SendWebRequest(); }
                    catch (InvalidOperationException err) { Disconnect(err.Message); }
                    if (op != null)
                    {
                        yield return op;
                        if (mode == SimMode.LivePython)
                        {
                            if (req.result == UnityWebRequest.Result.Success) ReceivePythonJson(req.downloadHandler.text);
                            else Disconnect(req.error);
                        }
                    }
                }
            }
            yield return new WaitForSecondsRealtime(1f);
        }
    }

    private void Disconnect(string reason)
    {
        online = false;
        connectionText = "Waiting for Python: " + reason;
        SetTowerState(Color.gray, isRepair: false, isWarn: false);
    }

    private void ReceivePythonJson(string json)
    {
        Reading next;
        try { next = JsonUtility.FromJson<Reading>(json); }
        catch (ArgumentException err) { Disconnect(err.Message); return; }

        if (next == null || next.bottle_id < 1 || (next.status != "running" && next.status != "repair"))
        {
            Disconnect("Unexpected station data");
            return;
        }
        if (current != null && next.elapsed_s < current.elapsed_s)
        {
            current = null;
            lastStop = "";
            history.Clear();
            recentTrace.Clear();
        }
        ApplyReading(next, "Connected (live_station.py)");
    }

    private void ApplyReading(Reading next, string sourceLabel)
    {
        online = true;
        connectionText = sourceLabel;
        float expected = next.expected_fill_ml > 0f ? next.expected_fill_ml : ExpectedFillMl;

        bool isNew = next.new_bottle && (current == null || next.bottle_id != current.bottle_id);
        if (isNew)
        {
            if (history.Count == 30) history.RemoveAt(0);
            history.Add(next.measured_fill_ml);

            if (recentTrace.Count == 60) recentTrace.RemoveAt(0);
            recentTrace.Add(new TraceSample { t = next.elapsed_s, v = next.measured_fill_ml, evt = next.@event ?? "" });

            BottleRig recycled = bottles[bottles.Count - 1];
            bottles.RemoveAt(bottles.Count - 1);
            recycled.filled = false;
            recycled.isScrap = false;
            recycled.bottleNumber = 0;
            recycled.volumeMl = expected;
            recycled.cap.gameObject.SetActive(false);
            recycled.liquid.gameObject.SetActive(false);
            bottles.Insert(0, recycled);

            for (int i = 0; i < bottles.Count; i++)
                bottles[i].tag.bottleSlot = i;

            BottleRig center = bottles[2];
            center.filled = true;
            center.bottleNumber = next.bottle_id;
            center.volumeMl = next.measured_fill_ml;
            center.isScrap = Mathf.Abs(next.measured_fill_ml - expected) > toleranceMl;
            center.liquid.gameObject.SetActive(true);
            center.cap.gameObject.SetActive(false);

            fillProgress = 0f;
            if (next.low_streak > 0) PlaySound(warnClip);
            else PlaySound(chimeClip);
        }

        if (next.@event == "TWIN ALERT" || next.@event == "Inspection failure")
        {
            lastStop = $"{next.@event}  |  bottle {next.bottle_id}  |  {Clock(next.elapsed_s)}";
            if (mode == SimMode.LivePython) PlaySound(alarmClip);
        }

        current = next;
        UpdateVisualStates();
        PublishStateSnapshot();
    }

    private void UpdateVisualStates()
    {
        if (current == null) return;
        float expected = current.expected_fill_ml > 0f ? current.expected_fill_ml : ExpectedFillMl;
        bool repair = current.status == "repair";
        bool warn = current.low_streak > 0;
        Color stateColor = repair ? ScrapColor : warn ? AmberColor : GreenColor;
        SetTowerState(stateColor, repair, warn);

        Color laserCol = repair ? ScrapColor : warn ? AmberColor : OkColor;
        SetMatColor(matLaser, laserCol);
        SetEmission(matLaser, laserCol * 1.6f);
        SetMatColor(matHmiScreen, stateColor * 0.28f);
        SetEmission(matHmiScreen, stateColor * 0.55f);

        foreach (BottleRig b in bottles)
        {
            if (!b.filled) continue;
            bool lowWarn = expected - b.volumeMl > alertGapMl;
            Color c = b.isScrap ? ScrapColor : lowWarn ? AmberColor : OkColor;
            SetMatColor(b.liquidMat, c);
            SetEmission(b.liquidMat, c * 0.30f);
        }
    }

    private void SetTowerState(Color active, bool isRepair, bool isWarn)
    {
        bool isGreen = !isRepair && !isWarn && online;
        SetMatColor(matLampGreen, isGreen ? GreenColor : GreenColor * 0.18f);
        SetEmission(matLampGreen, isGreen ? GreenColor * 1.6f : Color.black);

        SetMatColor(matLampAmber, isWarn && !isRepair ? AmberColor : AmberColor * 0.18f);
        SetEmission(matLampAmber, isWarn && !isRepair ? AmberColor * 1.6f : Color.black);

        SetMatColor(matLampRed, isRepair ? ScrapColor : ScrapColor * 0.18f);
        SetEmission(matLampRed, isRepair ? ScrapColor * 1.8f : Color.black);

        if (beaconLight != null)
            beaconLight.color = active;
    }

    private void Update()
    {
        while (mainThreadActions.TryDequeue(out Action act))
            act?.Invoke();

        if (toastTimer > 0f) toastTimer = Mathf.Max(0f, toastTimer - Time.unscaledDeltaTime);
        if (manualDiverterTestTimer > 0f) manualDiverterTestTimer = Mathf.Max(0f, manualDiverterTestTimer - Time.unscaledDeltaTime);

        UpdateCamera();

        if (mode == SimMode.Standalone && !paused)
        {
            simAccumulator += Time.unscaledDeltaTime * speedMultiplier;
            while (simAccumulator >= cycleSeconds)
            {
                simAccumulator -= cycleSeconds;
                StepStandaloneTick();
            }
        }

        AnimateMachine();
    }

    private void AnimateMachine()
    {
        if (!online || current == null) return;

        bool running = current.status == "running" && !paused;
        float speedFactor = mode == SimMode.Standalone ? Mathf.Clamp(speedMultiplier * 0.35f, 0.8f, 4.5f) : 0.9f;

        if (running)
        {
            fillProgress = Mathf.MoveTowards(fillProgress, 1f, Time.unscaledDeltaTime * speedFactor);
            if (fillProgress < 0.25f)
                beltPhase = (beltPhase + Time.unscaledDeltaTime * speedFactor * 4f) % 1f;
        }

        float slatOffset = beltPhase * 0.40f;
        for (int i = 0; i < beltSlats.Count; i++)
        {
            float x = -4.2f + ((i * 0.40f + slatOffset) % 8.8f);
            if (x > 4.4f) x -= 8.8f;
            beltSlats[i].localPosition = new Vector3(x, 0.77f, 0f);
        }

        bool filling = running && fillProgress >= 0.25f && fillProgress <= 0.82f;
        float nozzleY = filling ? 2.18f : 2.34f;
        nozzleHead.localPosition = Vector3.Lerp(nozzleHead.localPosition, new Vector3(0f, nozzleY, 0f), Time.unscaledDeltaTime * 12f);
        nozzleStream.gameObject.SetActive(filling);

        float sightH = Mathf.Clamp(0.42f * tankLevel - (filling ? 0.03f : 0f), 0.05f, 0.44f);
        tankSightLiquid.localScale = new Vector3(0.055f, sightH, 0.055f);
        tankSightLiquid.localPosition = new Vector3(-0.45f, 3.22f + sightH, -0.22f);

        float slideT = Mathf.Clamp01(fillProgress / 0.25f);
        for (int i = 0; i < bottles.Count; i++)
        {
            float targetX = (i - 2) * 1.65f;
            float startX = targetX - 1.65f;
            float x = Mathf.Lerp(startX, targetX, slideT);
            float z = (i >= 3 && bottles[i].isScrap) ? Mathf.Lerp(0f, -0.35f, slideT) : 0f;
            bottles[i].root.localPosition = new Vector3(x, 0.785f, z);

            if (i == 2 && bottles[i].filled)
            {
                float fillT = Mathf.Clamp01((fillProgress - 0.25f) / 0.55f);
                float ratio = Mathf.Clamp(bottles[i].volumeMl / 500f, 0f, 1.3f);
                float h = Mathf.Lerp(0.02f, 0.31f * ratio, fillT);
                bottles[i].liquid.localScale = new Vector3(0.39f, h, 0.39f);
                bottles[i].liquid.localPosition = new Vector3(0f, 0.04f + h, 0f);
                bottles[i].cap.gameObject.SetActive(fillProgress > 0.84f);
            }
            else if (i > 2 && bottles[i].filled)
            {
                float ratio = Mathf.Clamp(bottles[i].volumeMl / 500f, 0f, 1.3f);
                float h = 0.31f * ratio;
                bottles[i].liquid.localScale = new Vector3(0.39f, h, 0.39f);
                bottles[i].liquid.localPosition = new Vector3(0f, 0.04f + h, 0f);
                bottles[i].cap.gameObject.SetActive(true);
            }
        }

        bool kickScrap = (bottles.Count > 3 && bottles[3].isScrap && fillProgress < 0.45f) || manualDiverterTestTimer > 0f;
        diverterAngle = Mathf.Lerp(diverterAngle, kickScrap ? 42f : 0f, Time.unscaledDeltaTime * 14f);
        diverterArm.localRotation = Quaternion.Euler(0f, diverterAngle, 0f);

        if (beaconLight != null)
            beaconLight.intensity = current.status == "repair" ? 1.4f + Mathf.Sin(Time.unscaledTime * 8f) * 0.9f : 1.5f;
    }

    private void HandleSceneEvents()
    {
        Event e = Event.current;
        if (e == null) return;

        if (e.type == EventType.KeyDown)
        {
            if (e.keyCode == KeyCode.M) { muted = !muted; e.Use(); }
            if (mode == SimMode.Standalone)
            {
                if (e.keyCode == KeyCode.Space) { paused = !paused; ShowToast(paused ? "Paused" : "Running"); PublishStateSnapshot(); e.Use(); }
                else if (e.keyCode == KeyCode.F) { ToggleFault(); PublishStateSnapshot(); e.Use(); }
                else if (e.keyCode == KeyCode.R) { TryManualRepair(); PublishStateSnapshot(); e.Use(); }
                else if (e.keyCode == KeyCode.B && paused) { StepStandaloneTick(); e.Use(); }
                else if (e.keyCode == KeyCode.Alpha1) { speedMultiplier = 1; PublishStateSnapshot(); e.Use(); }
                else if (e.keyCode == KeyCode.Alpha2) { speedMultiplier = 5; PublishStateSnapshot(); e.Use(); }
                else if (e.keyCode == KeyCode.Alpha3) { speedMultiplier = 20; PublishStateSnapshot(); e.Use(); }
                else if (e.keyCode == KeyCode.Alpha4) { speedMultiplier = 60; PublishStateSnapshot(); e.Use(); }
            }
        }

        bool overHud = hudRect.Contains(e.mousePosition);

        if (e.type == EventType.ScrollWheel && !overHud)
        {
            camDistance = Mathf.Clamp(camDistance + e.delta.y * 0.35f, 3.6f, 14.5f);
            e.Use();
        }
        else if (e.type == EventType.MouseDown && !overHud && (e.button == 0 || e.button == 1))
        {
            isDraggingCamera = true;
            dragAccumulated = 0f;
            e.Use();
        }
        else if (e.type == EventType.MouseDrag && isDraggingCamera)
        {
            dragAccumulated += e.delta.magnitude;
            camYaw += e.delta.x * 0.42f;
            camPitch = Mathf.Clamp(camPitch + e.delta.y * 0.35f, 8f, 70f);
            e.Use();
        }
        else if (e.type == EventType.MouseUp && isDraggingCamera)
        {
            bool wasClick = e.button == 0 && dragAccumulated < 6f && !overHud;
            isDraggingCamera = false;
            if (wasClick) ClickSceneAt(e.mousePosition);
            e.Use();
        }

        if (!overHud && (e.type == EventType.Repaint || e.type == EventType.MouseMove))
            UpdateHoverRaycast(e.mousePosition);
        else if (overHud)
            hoveredPart = null;
    }

    private void UpdateHoverRaycast(Vector2 guiPos)
    {
        if (mainCam == null) return;
        Ray ray = mainCam.ScreenPointToRay(new Vector3(guiPos.x, Screen.height - guiPos.y, 0f));
        hoveredPart = Physics.Raycast(ray, out RaycastHit hit, 50f)
            ? hit.collider.GetComponent<InteractableTag>()
            : null;
    }

    private void ClickSceneAt(Vector2 guiPos)
    {
        UpdateHoverRaycast(guiPos);
        if (hoveredPart == null)
        {
            inspectedBottleId = -1;
            return;
        }

        PlaySound(clickClip);
        switch (hoveredPart.partId)
        {
            case "valve":
                ToggleFault();
                PublishStateSnapshot();
                break;
            case "nozzle":
                TryManualRepair();
                PublishStateSnapshot();
                break;
            case "hmi":
                if (mode == SimMode.Standalone)
                {
                    policy = policy == Policy.TwinAssisted ? Policy.Baseline : Policy.TwinAssisted;
                    AddEventLog(simElapsedS, "info", $"Policy switched to {(policy == Policy.TwinAssisted ? "Twin-Assisted" : "Baseline")}");
                    ShowToast($"Policy switched to {(policy == Policy.TwinAssisted ? "Twin-Assisted" : "Baseline")}");
                    PublishStateSnapshot();
                }
                else
                {
                    ShowToast("Switch to Standalone mode to change policy");
                }
                break;
            case "tank":
                tankLevel = 1f;
                ShowToast("Supply surge tank refilled to 100%");
                break;
            case "diverter":
                manualDiverterTestTimer = 0.7f;
                ShowToast("Reject diverter gate tested");
                break;
            case "bottle":
                int slot = hoveredPart.bottleSlot;
                if (slot >= 0 && slot < bottles.Count && bottles[slot].filled)
                {
                    inspectedBottleId = bottles[slot].bottleNumber > 0 ? bottles[slot].bottleNumber : current.bottle_id;
                    inspectedVolumeMl = bottles[slot].volumeMl;
                    inspectedExpectedMl = current != null && current.expected_fill_ml > 0f ? current.expected_fill_ml : ExpectedFillMl;
                    ShowToast($"Inspecting Bottle #{inspectedBottleId}: {inspectedVolumeMl:F2} mL");
                }
                else
                {
                    ShowToast("Empty bottle entering filling zone");
                }
                break;
        }
    }

    private void ToggleFault()
    {
        if (mode != SimMode.Standalone) { ShowToast("Fault injection requires Standalone mode"); return; }
        if (simFaultActive && !simRepaired)
        {
            simFaultActive = false;
            simAffected = 0;
            AddEventLog(simElapsedS, "ok", "Flow-loss fault cleared manually");
            ShowToast("Flow-loss fault cleared");
        }
        else
        {
            simRepaired = false;
            simFaultActive = true;
            AddEventLog(simElapsedS, "onset", $"Manual fault injected (-{driftMlPerBottle:F2} mL/bottle)");
            ShowToast($"Flow-loss fault injected (-{driftMlPerBottle:F2} mL/bottle)");
        }
    }

    private void TryManualRepair()
    {
        if (mode != SimMode.Standalone) { ShowToast("Manual repair requires Standalone mode"); return; }
        if (current != null && current.status != "repair")
            TriggerRepair("Operator intervention", simFaultActive && !simRepaired);
    }

    private void UpdateCamera()
    {
        if (mainCam == null) return;
        Quaternion rot = Quaternion.Euler(camPitch, camYaw, 0f);
        mainCam.transform.position = camTarget + rot * new Vector3(0f, 0f, -camDistance);
        mainCam.transform.LookAt(camTarget);
    }

    private static string Clock(int seconds) => TimeSpan.FromSeconds(seconds).ToString(@"hh\:mm\:ss");

    private static Texture2D SolidTex(Color c)
    {
        Texture2D tex = new Texture2D(1, 1, TextureFormat.RGBA32, false);
        tex.SetPixel(0, 0, c);
        tex.Apply();
        return tex;
    }

    private void EnsureGuiStyles()
    {
        if (uiPanelStyle != null) return;
        texPanel = SolidTex(new Color(0.11f, 0.13f, 0.16f, 0.92f));
        texBox = SolidTex(new Color(0.16f, 0.19f, 0.23f, 0.95f));
        texBtn = SolidTex(new Color(0.21f, 0.25f, 0.30f, 1f));
        texBtnHover = SolidTex(new Color(0.27f, 0.32f, 0.38f, 1f));
        texPrimary = SolidTex(new Color(0.06f, 0.46f, 0.48f, 1f));
        texPrimaryHover = SolidTex(new Color(0.08f, 0.55f, 0.57f, 1f));

        uiPanelStyle = new GUIStyle(GUI.skin.box)
        {
            normal = { background = texPanel, textColor = new Color(0.92f, 0.94f, 0.96f) },
            padding = new RectOffset(12, 12, 10, 10)
        };
        uiBoxStyle = new GUIStyle(GUI.skin.box)
        {
            normal = { background = texBox, textColor = new Color(0.88f, 0.91f, 0.94f) },
            padding = new RectOffset(8, 8, 6, 6)
        };
        uiBtnStyle = new GUIStyle(GUI.skin.button)
        {
            normal = { background = texBtn, textColor = new Color(0.93f, 0.95f, 0.97f) },
            hover = { background = texBtnHover, textColor = Color.white },
            active = { background = texPrimary, textColor = Color.white },
            padding = new RectOffset(8, 8, 5, 5),
            fontSize = 12
        };
        uiPrimaryBtnStyle = new GUIStyle(uiBtnStyle)
        {
            normal = { background = texPrimary, textColor = Color.white },
            hover = { background = texPrimaryHover, textColor = Color.white },
            fontStyle = FontStyle.Bold
        };
        uiTitleStyle = new GUIStyle(GUI.skin.label)
        {
            fontSize = 14,
            fontStyle = FontStyle.Bold,
            normal = { textColor = Color.white }
        };
        uiMutedStyle = new GUIStyle(GUI.skin.label)
        {
            fontSize = 11,
            normal = { textColor = new Color(0.68f, 0.74f, 0.80f) }
        };
    }

    private void OnGUI()
    {
        HandleSceneEvents();
        EnsureGuiStyles();

        float panelW = Mathf.Min(385f, Screen.width - 24f);
        GUILayout.BeginArea(new Rect(12, 12, panelW, Screen.height - 24));
        GUILayout.BeginVertical(uiPanelStyle);

        GUILayout.BeginHorizontal();
        GUILayout.Label("BOTTLE-FILLING DIGITAL TWIN", uiTitleStyle);
        if (GUILayout.Button(hudCollapsed ? "Expand" : "Minimize", uiBtnStyle, GUILayout.Width(72)))
            hudCollapsed = !hudCollapsed;
        GUILayout.EndHorizontal();

        GUILayout.Label($"{connectionText}  |  {dashboardStatus}", uiMutedStyle);

        if (!hudCollapsed)
        {
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Open Web Dashboard", uiPrimaryBtnStyle))
            {
#if !UNITY_WEBGL
                Application.OpenURL($"http://127.0.0.1:{dashboardBridgePort}/");
#endif
            }
            if (GUILayout.Button(muted ? "Audio: Off" : "Audio: On", uiBtnStyle, GUILayout.Width(84)))
                muted = !muted;
            GUILayout.EndHorizontal();

            if (mode == SimMode.Standalone)
            {
                GUILayout.BeginHorizontal();
                if (GUILayout.Button(paused ? "Play (Space)" : "Pause (Space)", paused ? uiPrimaryBtnStyle : uiBtnStyle))
                {
                    paused = !paused;
                    PublishStateSnapshot();
                }
                if (paused && GUILayout.Button("+1 (B)", uiBtnStyle, GUILayout.Width(58))) StepStandaloneTick();
                if (GUILayout.Button($"Policy: {(policy == Policy.TwinAssisted ? "Twin" : "Baseline")}", uiBtnStyle))
                {
                    policy = policy == Policy.TwinAssisted ? Policy.Baseline : Policy.TwinAssisted;
                    AddEventLog(simElapsedS, "info", $"Policy switched to {(policy == Policy.TwinAssisted ? "Twin-Assisted" : "Baseline")}");
                    PublishStateSnapshot();
                }
                GUILayout.EndHorizontal();

                GUILayout.BeginHorizontal();
                GUILayout.Label("Speed:", uiMutedStyle, GUILayout.Width(44));
                foreach (int spd in new[] { 1, 5, 20, 60 })
                    if (GUILayout.Button($"{spd}x", speedMultiplier == spd ? uiPrimaryBtnStyle : uiBtnStyle))
                    {
                        speedMultiplier = spd;
                        PublishStateSnapshot();
                    }
                GUILayout.EndHorizontal();

                GUILayout.BeginHorizontal();
                if (GUILayout.Button(simFaultActive && !simRepaired ? "Clear Fault (F)" : "Inject Fault (F)", uiBtnStyle)) { ToggleFault(); PublishStateSnapshot(); }
                if (GUILayout.Button("Repair (R)", uiBtnStyle)) { TryManualRepair(); PublishStateSnapshot(); }
                if (GUILayout.Button(autoStopOnAlert ? "Auto-Stop: ON" : "Auto-Stop: OFF", uiBtnStyle))
                {
                    autoStopOnAlert = !autoStopOnAlert;
                    ShowToast(autoStopOnAlert ? "Twin Auto-Stop enabled" : "Manual Challenge Mode enabled");
                }
                GUILayout.EndHorizontal();

                GUILayout.BeginHorizontal();
                if (GUILayout.Button("Jump Near Fault", uiBtnStyle)) ResetStandaloneShift(jumpNearFault: true);
                if (GUILayout.Button("Reset Shift", uiBtnStyle)) ResetStandaloneShift(jumpNearFault: false);
                if (GUILayout.Button(showTuning ? "Hide Tune" : "Tune Twin", uiBtnStyle)) showTuning = !showTuning;
                GUILayout.EndHorizontal();

                if (showTuning)
                {
                    GUILayout.BeginVertical(uiBoxStyle);
                    GUILayout.Label($"Valve Open: {valveOpenS:F2} s  ->  Twin Target: {ExpectedFillMl:F1} mL", uiMutedStyle);
                    valveOpenS = GUILayout.HorizontalSlider(valveOpenS, 1.5f, 2.5f);
                    GUILayout.Label($"Drift Rate: {driftMlPerBottle:F2} mL/bottle", uiMutedStyle);
                    driftMlPerBottle = GUILayout.HorizontalSlider(driftMlPerBottle, 0.05f, 1.0f);
                    GUILayout.Label($"Twin Alert Gap: >{alertGapMl:F1} mL below target", uiMutedStyle);
                    alertGapMl = GUILayout.HorizontalSlider(alertGapMl, 1.5f, 5.0f);
                    GUILayout.EndVertical();
                }
            }

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Cam: Line", uiBtnStyle)) { camYaw = 26f; camPitch = 19f; camDistance = 8.4f; }
            if (GUILayout.Button("Cam: Nozzle", uiBtnStyle)) { camYaw = 10f; camPitch = 12f; camDistance = 4.0f; }
            if (GUILayout.Button("Cam: Top", uiBtnStyle)) { camYaw = 0f; camPitch = 62f; camDistance = 8.8f; }
            GUILayout.EndHorizontal();

            if (online && current != null)
            {
                float exp = current.expected_fill_ml > 0f ? current.expected_fill_ml : ExpectedFillMl;
                GUILayout.BeginVertical(uiBoxStyle);
                GUILayout.Label($"Shift {Clock(current.elapsed_s)}   |   Bottle #{current.bottle_id}   |   Tank {(tankLevel * 100f):F0}%");
                GUILayout.Label($"Twin Expected: {exp:F1} mL   |   Measured: {current.measured_fill_ml:F2} mL");
                GUILayout.Label($"Low Streak: {current.low_streak} / {alertStreakTarget}   |   Fault: {(simFaultActive && mode == SimMode.Standalone ? "ACTIVE" : "None")}");
                GUILayout.Label(current.status == "repair"
                    ? $"RECALIBRATING VALVE ({current.repair_remaining_s}s left)"
                    : current.low_streak > 0 ? "WARNING: Fill drifting below twin" : "RUNNING NOMINALLY");
                if (mode == SimMode.Standalone)
                    GUILayout.Label($"Acceptable: {totalAcceptable}   |   Scrap: {totalScrap}   |   False Stops: {totalFalsePauses}");
                if (lastStop.Length > 0)
                    GUILayout.Label("Last stop: " + lastStop, uiMutedStyle);
                GUILayout.EndVertical();

                GUILayout.Label("Last 30 bottles (mL)", uiMutedStyle);
                Rect plot = GUILayoutUtility.GetRect(100, 88);
                if (Event.current.type == EventType.Repaint)
                    DrawPlot(plot, exp);
            }
        }

        GUILayout.EndVertical();
        if (Event.current.type == EventType.Repaint)
            hudHeight = GUILayoutUtility.GetLastRect().height + 24f;
        GUILayout.EndArea();

        hudRect = new Rect(12, 12, panelW, Mathf.Max(90f, hudHeight));
        DrawOverlays();
    }

    private void DrawOverlays()
    {
        if (toastTimer > 0f && toastMessage.Length > 0)
        {
            float w = Mathf.Min(440f, Screen.width - 420f);
            if (w > 180f)
                GUI.Box(new Rect(Screen.width - w - 16f, 14f, w, 34f), toastMessage);
        }

        if (inspectedBottleId > 0)
        {
            float delta = inspectedVolumeMl - inspectedExpectedMl;
            string verdict = Mathf.Abs(delta) > toleranceMl ? "SCRAP (Out of tolerance)"
                : (-delta > alertGapMl ? "LOW WARNING (Below twin)" : "PASS (On target)");
            Rect card = new Rect(Screen.width - 285f, Screen.height - 108f, 270f, 94f);
            GUI.Box(card, $"<b>Bottle #{inspectedBottleId} Inspector</b>\n"
                + $"Measured: {inspectedVolumeMl:F2} mL (Twin: {inspectedExpectedMl:F1} mL)\n"
                + $"Residual: {(delta >= 0 ? "+" : "")}{delta:F2} mL  |  {verdict}");
        }

        if (hoveredPart != null && !isDraggingCamera)
        {
            Vector2 m = Event.current.mousePosition;
            string label = hoveredPart.partId == "bottle" && hoveredPart.bottleSlot >= 0 && bottles[hoveredPart.bottleSlot].filled
                ? $"Bottle ({bottles[hoveredPart.bottleSlot].volumeMl:F1} mL)\n{hoveredPart.hint}"
                : $"{hoveredPart.title}\n{hoveredPart.hint}";
            float boxW = 240f;
            float boxX = Mathf.Min(m.x + 16f, Screen.width - boxW - 10f);
            float boxY = Mathf.Clamp(m.y + 16f, 10f, Screen.height - 56f);
            GUI.Box(new Rect(boxX, boxY, boxW, 44f), label);
        }
    }

    private void DrawPlot(Rect plot, float expected)
    {
        float minY = expected - 10f;
        float maxY = expected + 10f;
        float yTop = PlotY(plot, expected + toleranceMl, minY, maxY);
        float yBot = PlotY(plot, expected - toleranceMl, minY, maxY);
        GUI.color = new Color(0.15f, 0.45f, 0.45f, 0.25f);
        GUI.DrawTexture(new Rect(plot.x, yTop, plot.width - 36, yBot - yTop), Texture2D.whiteTexture);

        foreach (float level in new[] { expected + toleranceMl, expected, expected - alertGapMl, expected - toleranceMl })
        {
            float y = PlotY(plot, level, minY, maxY);
            GUI.color = Mathf.Approximately(level, expected - alertGapMl) ? AmberColor
                : Mathf.Approximately(level, expected) ? Color.white : new Color(0.7f, 0.7f, 0.7f);
            GUI.DrawTexture(new Rect(plot.x, y, plot.width - 36, 1), Texture2D.whiteTexture);
            GUI.Label(new Rect(plot.xMax - 34, y - 9, 36, 20), level.ToString("F0"));
        }

        for (int i = 0; i < history.Count; i++)
        {
            float v = history[i];
            float x = plot.x + (plot.width - 42) * i / 29f;
            GUI.color = Mathf.Abs(v - expected) > toleranceMl ? ScrapColor
                : (expected - v > alertGapMl ? AmberColor : OkColor);
            GUI.DrawTexture(new Rect(x, PlotY(plot, v, minY, maxY) - 2.5f, 5, 5), Texture2D.whiteTexture);
        }
        GUI.color = Color.white;
    }

    private static float PlotY(Rect plot, float ml, float minY, float maxY) =>
        Mathf.Lerp(plot.yMax - 4, plot.y + 4, Mathf.InverseLerp(minY, maxY, ml));
}
