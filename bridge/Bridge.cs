using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

// Tiny HTTP bridge exposing MSI's Mystic Light SDK to Home Assistant.
public static class Bridge
{
    const string D = @"__DLL__";

    [DllImport(D, CallingConvention = CallingConvention.Cdecl)] static extern int MLAPI_Initialize();
    [DllImport(D, CallingConvention = CallingConvention.Cdecl)] static extern int MLAPI_Release();
    [DllImport(D, CallingConvention = CallingConvention.Cdecl)] static extern int MLAPI_GetErrorMessage(int code, [MarshalAs(UnmanagedType.BStr)] out string desc);
    [DllImport(D, CallingConvention = CallingConvention.Cdecl)] static extern int MLAPI_GetDeviceInfo([MarshalAs(UnmanagedType.SafeArray, SafeArraySubType = VarEnum.VT_BSTR)] out string[] types, [MarshalAs(UnmanagedType.SafeArray, SafeArraySubType = VarEnum.VT_BSTR)] out string[] counts);
    [DllImport(D, CallingConvention = CallingConvention.Cdecl)] static extern int MLAPI_GetDeviceName([MarshalAs(UnmanagedType.BStr)] string type, [MarshalAs(UnmanagedType.SafeArray, SafeArraySubType = VarEnum.VT_BSTR)] out string[] names);
    [DllImport(D, CallingConvention = CallingConvention.Cdecl)] static extern int MLAPI_GetLedInfo([MarshalAs(UnmanagedType.BStr)] string type, int index, [MarshalAs(UnmanagedType.BStr)] out string name, [MarshalAs(UnmanagedType.SafeArray, SafeArraySubType = VarEnum.VT_BSTR)] out string[] styles);
    [DllImport(D, CallingConvention = CallingConvention.Cdecl)] static extern int MLAPI_GetLedColor([MarshalAs(UnmanagedType.BStr)] string type, int index, out int r, out int g, out int b);
    [DllImport(D, CallingConvention = CallingConvention.Cdecl)] static extern int MLAPI_GetLedStyle([MarshalAs(UnmanagedType.BStr)] string type, int index, [MarshalAs(UnmanagedType.BStr)] out string style);
    [DllImport(D, CallingConvention = CallingConvention.Cdecl)] static extern int MLAPI_SetLedColor([MarshalAs(UnmanagedType.BStr)] string type, int index, int r, int g, int b);
    [DllImport(D, CallingConvention = CallingConvention.Cdecl)] static extern int MLAPI_SetLedStyle([MarshalAs(UnmanagedType.BStr)] string type, int index, [MarshalAs(UnmanagedType.BStr)] string style);

    const int OK = 0, TIMEOUT = -2, NOT_INITIALIZED = -4, NOT_SUPPORTED = -103;

    class SdkException : Exception
    {
        public readonly int Code;
        public SdkException(string call, int code) : base(call + " failed: " + ErrText(code)) { Code = code; }
        // For errors raised without touching the SDK (it may block while uninitialised).
        public SdkException(int code, string message) : base(message) { Code = code; }
    }

    static readonly object Sdk = new object();
    static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
    static bool ready;
    static string token = "";
    static string logPath;

    static void Log(string msg)
    {
        string line = DateTime.Now.ToString("s") + " " + msg;
        Console.WriteLine(line);
        if (logPath == null) return;
        lock (Json) { try { File.AppendAllText(logPath, line + Environment.NewLine); } catch { } }
    }

    static string ErrText(int code)
    {
        string desc = null;
        try { MLAPI_GetErrorMessage(code, out desc); } catch { }
        return code + (string.IsNullOrEmpty(desc) ? "" : " (" + desc + ")");
    }

    static void Check(string call, int code)
    {
        if (code == OK) return;
        if (code == TIMEOUT || code == NOT_INITIALIZED) ready = false;
        throw new SdkException(call, code);
    }

    static string lastInitError = null;

    static void EnsureReady()
    {
        if (ready) return;
        try
        {
            try { MLAPI_Release(); } catch { }
            Check("MLAPI_Initialize", MLAPI_Initialize());
            BuildCatalog();
            ready = true;
            Log("Mystic Light SDK ready (" + catalog.Count + " LED areas)");
        }
        catch (SdkException e)
        {
            // Once the SDK has timed out, re-initialising in the same process never
            // recovers (seen after logon, before MSI Center is fully up). Exit so the
            // supervisor starts a fresh process.
            lastInitError = e.Message;
            Log(e.Message + "; exiting so the supervisor restarts the bridge");
            Environment.Exit(3);
        }
    }

    // Exit if the supervisor goes away (e.g. the task was stopped), so no orphaned
    // bridge keeps holding the port.
    static void WatchParent(int parentPid)
    {
        Process parent;
        try { parent = Process.GetProcessById(parentPid); }
        catch (ArgumentException) { Log("Supervisor " + parentPid + " not found; exiting"); Environment.Exit(4); return; }
        var t = new Thread(() =>
        {
            parent.WaitForExit();
            Log("Supervisor exited; exiting");
            Environment.Exit(4);
        });
        t.IsBackground = true;
        t.Start();
    }

    class LedInfo { public string Type, DevName, Name; public int Index; public string[] Styles; }

    // Device list, names and style lists never change while the SDK is up, so they are
    // read once per init. Polls then only read style and colour: the array-returning
    // calls are the ones most exposed to the SDK's memory handling.
    static List<LedInfo> catalog = new List<LedInfo>();

    static void BuildCatalog()
    {
        var leds = new List<LedInfo>();
        string[] types, counts;
        Check("MLAPI_GetDeviceInfo", MLAPI_GetDeviceInfo(out types, out counts));
        for (int i = 0; i < types.Length; i++)
        {
            string[] devNames;
            string devName = MLAPI_GetDeviceName(types[i], out devNames) == OK && devNames != null && devNames.Length > 0 ? devNames[0] : types[i];
            int n;
            int.TryParse(counts[i], out n);
            for (int j = 0; j < n; j++)
            {
                string name;
                string[] styles;
                Check("MLAPI_GetLedInfo", MLAPI_GetLedInfo(types[i], j, out name, out styles));
                leds.Add(new LedInfo { Type = types[i], Index = j, DevName = devName, Name = name ?? (types[i] + " " + j), Styles = styles ?? new string[0] });
            }
        }
        catalog = leds;
    }

    static List<Dictionary<string, object>> ListLeds()
    {
        var result = new List<Dictionary<string, object>>();
        foreach (var led in catalog) result.Add(ReadLed(led));
        return result;
    }

    static LedInfo FindLed(string type, int index)
    {
        foreach (var led in catalog) if (led.Type == type && led.Index == index) return led;
        throw new ArgumentException("Unknown LED " + type + "[" + index + "]");
    }

    static Dictionary<string, object> ReadLed(LedInfo led)
    {
        string style;
        int r, g, b;
        int res = MLAPI_GetLedStyle(led.Type, led.Index, out style);
        if (res == TIMEOUT || res == NOT_INITIALIZED) Check("MLAPI_GetLedStyle", res);
        if (res != OK) style = "";
        if (MLAPI_GetLedColor(led.Type, led.Index, out r, out g, out b) != OK) { r = g = b = 0; }
        var result = new Dictionary<string, object> {
            { "id", led.Type + "_" + led.Index }, { "type", led.Type }, { "index", led.Index },
            { "device_name", led.DevName }, { "name", led.Name },
            { "style", style ?? "" }, { "styles", led.Styles },
            { "rgb", new[] { r, g, b } },
        };
        foreach (var kv in Fx.Describe()) result[kv.Key] = kv.Value;
        // While an effect runs the SDK's own style and colour are stale: report the effect.
        if (Fx.Active) { result["style"] = "Steady"; result["rgb"] = result["rgb1"]; }
        return result;
    }

    static int[] RgbOf(Dictionary<string, object> body, string key)
    {
        object v;
        if (!body.TryGetValue(key, out v) || !(v is IList)) return null;
        var c = (IList)v;
        return new[] { Convert.ToInt32(c[0]), Convert.ToInt32(c[1]), Convert.ToInt32(c[2]) };
    }

    static double? NumberOf(Dictionary<string, object> body, string key)
    {
        object v;
        return body.TryGetValue(key, out v) && v != null ? Convert.ToDouble(v) : (double?)null;
    }

    static Dictionary<string, object> SetLed(string type, int index, Dictionary<string, object> body)
    {
        LedInfo led = FindLed(type, index);
        object effectValue, style, rgb, fallback;
        string effect = body.TryGetValue("effect", out effectValue) && effectValue != null ? effectValue.ToString() : null;
        body.TryGetValue("style", out style);
        bool off = style != null && style.ToString() == "Off";
        double? block = NumberOf(body, "block");
        int? blockLeds = block.HasValue ? (int)block.Value : (int?)null;

        if (effect != null && effect != "none" && !off)
        {
            // Two-colour effects bypass the SDK, which only knows one colour per board.
            Fx.Apply(effect, RgbOf(body, "rgb"), RgbOf(body, "rgb2"), blockLeds, NumberOf(body, "period"));
            return ReadLed(led);
        }
        if (Fx.Active)
        {
            if (effect == null && !off)
            {
                // Colour or speed changes while an effect runs adjust the effect.
                Fx.Apply(null, RgbOf(body, "rgb"), RgbOf(body, "rgb2"), blockLeds, NumberOf(body, "period"));
                return ReadLed(led);
            }
            // Back to one colour (or off): hand the headers back to MSI's software, then
            // make the SDK rewrite them. It may skip a write that matches its own state,
            // so go through a different style first.
            Fx.Apply("none", null, RgbOf(body, "rgb2"), blockLeds, NumberOf(body, "period"));
            Fx.ReleaseHeaders();
            if (style == null) style = "Steady";
            MLAPI_SetLedStyle(type, index, off ? "Steady" : "Off");
            if (!body.ContainsKey("rgb"))
            {
                int r, g, b;
                if (MLAPI_GetLedColor(type, index, out r, out g, out b) == OK) body["rgb"] = new ArrayList { r, g, b };
            }
        }
        else if (body.ContainsKey("rgb2") || block.HasValue || body.ContainsKey("period"))
        {
            // No effect running: remember effect settings for when one starts.
            Fx.Apply(null, null, RgbOf(body, "rgb2"), blockLeds, NumberOf(body, "period"));
        }

        if (style != null)
            Check("MLAPI_SetLedStyle", MLAPI_SetLedStyle(type, index, style.ToString()));
        if (body.TryGetValue("rgb", out rgb) && rgb is IList)
        {
            var c = (IList)rgb;
            int r = Convert.ToInt32(c[0]), g = Convert.ToInt32(c[1]), b = Convert.ToInt32(c[2]);
            int res = MLAPI_SetLedColor(type, index, r, g, b);
            if (res == NOT_SUPPORTED && body.TryGetValue("fallback_style", out fallback) && fallback != null)
            {
                // Current style ignores colour (e.g. Rainbow): switch to a solid style and retry.
                Check("MLAPI_SetLedStyle", MLAPI_SetLedStyle(type, index, fallback.ToString()));
                res = MLAPI_SetLedColor(type, index, r, g, b);
            }
            if (res != NOT_SUPPORTED) Check("MLAPI_SetLedColor", res);
        }
        return ReadLed(led);
    }

    public static void Run(int port, string authToken, string logFile, int parentPid)
    {
        token = authToken ?? "";
        logPath = logFile;
        if (parentPid > 0) WatchParent(parentPid);
        var listener = new TcpListener(IPAddress.Any, port);
        listener.Start();
        Log("Listening on port " + port);
        lock (Sdk) EnsureReady();
        Fx.Init(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(logFile)), "effect.json"), Log);
        Fx.Resume();
        // Requests are served one at a time on this thread so every SDK call
        // happens on the thread that initialised it.
        while (true) Handle(listener.AcceptTcpClient());
    }

    static void Handle(TcpClient client)
    {
        using (client)
        {
            try
            {
                client.ReceiveTimeout = 10000;
                var stream = client.GetStream();
                var reader = new StreamReader(stream, Encoding.UTF8);
                string requestLine = reader.ReadLine();
                if (string.IsNullOrEmpty(requestLine)) return;
                string[] parts = requestLine.Split(' ');
                string method = parts[0], path = parts.Length > 1 ? parts[1].Split('?')[0] : "/";
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                string line;
                while (!string.IsNullOrEmpty(line = reader.ReadLine()))
                {
                    int colon = line.IndexOf(':');
                    if (colon > 0) headers[line.Substring(0, colon).Trim()] = line.Substring(colon + 1).Trim();
                }
                string body = "";
                string lenText;
                if (headers.TryGetValue("Content-Length", out lenText))
                {
                    int len = Math.Min(int.Parse(lenText), 65536);
                    var buf = new char[len];
                    int read = 0;
                    while (read < len) { int n = reader.Read(buf, read, len - read); if (n <= 0) break; read += n; }
                    body = new string(buf, 0, read);
                }

                int status;
                object payload = Route(method, path, headers, body, out status);
                Respond(stream, status, payload);
            }
            catch (Exception e) { Log("Request error: " + e.Message); }
        }
    }

    static object Route(string method, string path, Dictionary<string, string> headers, string body, out int status)
    {
        status = 200;
        string auth;
        if (token.Length > 0 && (!headers.TryGetValue("Authorization", out auth) || auth != "Bearer " + token))
        {
            status = 401;
            return new Dictionary<string, object> { { "error", "unauthorized" } };
        }
        string[] seg = path.Trim('/').Split('/');
        try
        {
            lock (Sdk)
            {
                if (method == "GET" && path == "/api/health")
                {
                    return new Dictionary<string, object> { { "ok", true }, { "sdk_ready", ready }, { "sdk_error", ready ? null : lastInitError } };
                }
                if (method == "GET" && path == "/api/leds")
                {
                    EnsureReady();
                    return ListLeds();
                }
                if (method == "POST" && seg.Length == 4 && seg[0] == "api" && seg[1] == "leds")
                {
                    EnsureReady();
                    var req = Json.Deserialize<Dictionary<string, object>>(body == "" ? "{}" : body);
                    string type = Uri.UnescapeDataString(seg[2]);
                    Log("Set " + type + "[" + seg[3] + "] " + body);
                    return SetLed(type, int.Parse(seg[3]), req);
                }
            }
            status = 404;
            return new Dictionary<string, object> { { "error", "not found" } };
        }
        catch (SdkException e)
        {
            Log(e.Message);
            status = 502;
            return new Dictionary<string, object> { { "error", e.Message }, { "code", e.Code } };
        }
        catch (Exception e)
        {
            Log(e.ToString());
            status = 400;
            return new Dictionary<string, object> { { "error", e.Message } };
        }
    }

    static void Respond(NetworkStream stream, int status, object payload)
    {
        byte[] data = Encoding.UTF8.GetBytes(Json.Serialize(payload));
        string reason = status == 200 ? "OK" : status == 401 ? "Unauthorized" : status == 404 ? "Not Found" : status == 502 ? "Bad Gateway" : "Bad Request";
        byte[] head = Encoding.ASCII.GetBytes("HTTP/1.1 " + status + " " + reason + "\r\nContent-Type: application/json\r\nContent-Length: " + data.Length + "\r\nConnection: close\r\n\r\n");
        stream.Write(head, 0, head.Length);
        stream.Write(data, 0, data.Length);
        stream.Flush();
    }
}

// Direct access to the Mystic Light controller (USB 0DB0:0076) for what the SDK can't
// do: MSI's SDK only offers one colour for the whole board ("SELECT ALL"). The packets
// follow OpenRGB's MSIMotherboard761Controller for the MS-7E56 boards: a 0x50 setup
// report (18 rows of 16 bytes) that puts JARGB_1..3 in per-LED mode, then a 0x51 report
// per header carrying one colour per LED.
public static class Hid
{
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr sa, uint disposition, uint flags, IntPtr template);
    [DllImport("hid.dll", SetLastError = true)] static extern bool HidD_GetFeature(Microsoft.Win32.SafeHandles.SafeFileHandle h, byte[] buf, int len);
    [DllImport("hid.dll", SetLastError = true)] static extern bool HidD_SetFeature(Microsoft.Win32.SafeHandles.SafeFileHandle h, byte[] buf, int len);

    public const int SetupSize = 290;
    const int ReportLength = 761;   // the controller's feature report length; shorter reports are zero-padded
    const string Device = @"SYSTEM\CurrentControlSet\Enum\HID\VID_0DB0&PID_0076";
    const string HidInterface = "{4d1e55b2-f16f-11cf-88cb-001111000030}";

    public static Microsoft.Win32.SafeHandles.SafeFileHandle Open()
    {
        using (var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(Device))
        {
            // Enum can also list instances from before a re-plug: use the one that opens.
            if (key != null)
                foreach (string instance in key.GetSubKeyNames())
                {
                    var h = CreateFile(@"\\?\HID#VID_0DB0&PID_0076#" + instance + "#" + HidInterface,
                        0xC0000000 /* read|write */, 3 /* share read|write */, IntPtr.Zero, 3 /* open existing */, 0, IntPtr.Zero);
                    if (!h.IsInvalid) return h;
                    h.Dispose();
                }
        }
        throw new IOException("Mystic Light controller (USB 0DB0:0076) not found");
    }

    public static byte[] Get(Microsoft.Win32.SafeHandles.SafeFileHandle h, byte id, int len)
    {
        var buf = new byte[ReportLength];
        buf[0] = id;
        if (!HidD_GetFeature(h, buf, buf.Length)) throw new IOException("reading report 0x" + id.ToString("X2") + " failed: " + Marshal.GetLastWin32Error());
        var result = new byte[len];
        Array.Copy(buf, result, len);
        return result;
    }

    public static void Set(Microsoft.Win32.SafeHandles.SafeFileHandle h, byte[] data)
    {
        var buf = new byte[Math.Max(data.Length, ReportLength)];
        Array.Copy(data, buf, data.Length);
        if (!HidD_SetFeature(h, buf, buf.Length)) throw new IOException("writing report 0x" + data[0].ToString("X2") + " failed: " + Marshal.GetLastWin32Error());
    }

    // Setup rows 0..2 are JARGB_1..3; row r is bytes r*16+1 .. r*16+16, the last being the LED count.
    public static bool IsPerLed(byte[] setup, int row) { return setup[row * 16 + 1] == 0x09 && setup[row * 16 + 15] == 0x15; }

    public static void MakePerLed(byte[] setup, int row)
    {
        byte leds = setup[row * 16 + 16];
        var perLed = new byte[] { 0x09, 0xFF, 0, 0, 0, 0xFF, 0, 0, 0, 0xFF, 0xFF, 0xFF, 0xFF, 0x03, 0x15, leds };
        Array.Copy(perLed, 0, setup, row * 16 + 1, 16);
    }

    // The form MSI's software leaves the rows in (static black); it rewrites them itself
    // when told a colour through the SDK.
    public static void MakeMsi(byte[] setup, int row)
    {
        byte leds = setup[row * 16 + 16];
        Array.Clear(setup, row * 16 + 1, 16);
        setup[row * 16 + 1] = 0x01;
        setup[row * 16 + 14] = 0x03;
        setup[row * 16 + 15] = 0x94;
        setup[row * 16 + 16] = leds;
    }

    // One header's colours: [0x51, 0x09, 0x04, header 0..2, 0, 0, LED count, RGB per LED].
    public static byte[] ColorReport(int header, byte[] rgb, int leds)
    {
        var p = new byte[7 + 720];
        p[0] = 0x51; p[1] = 0x09; p[2] = 0x04; p[3] = (byte)header; p[6] = (byte)leds;
        Array.Copy(rgb, 0, p, 7, Math.Min(rgb.Length, 720));
        return p;
    }
}

// Two-colour effects on JARGB_1..3. The chip only shows what it is sent, so a thread
// streams frames (~30 fps while moving) and re-sends the setup every few seconds in
// case MSI's software has taken the headers back. The chosen effect is saved so it
// resumes when the bridge restarts.
public static class Fx
{
    public static readonly string[] Effects = { "none", "two_tone", "spin", "flow", "swap" };

    public class Settings   // public so JavaScriptSerializer can load it from effect.json
    {
        public string Effect = "none";
        public int[] A = { 255, 0, 0 };
        public int[] B = { 0, 255, 0 };
        public int Block = 6;        // LEDs per colour section
        public double Period = 3;    // seconds per animation cycle
    }

    static readonly object Lock = new object();
    static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
    static Settings cur = new Settings();
    static Thread thread;
    static volatile bool stopping;
    static string statePath;
    static Action<string> log = s => { };

    public static void Init(string stateFile, Action<string> logger) { statePath = stateFile; log = logger; }

    public static bool Active { get { lock (Lock) return cur.Effect != "none"; } }

    public static Dictionary<string, object> Describe()
    {
        lock (Lock)
            return new Dictionary<string, object> {
                { "effect", cur.Effect }, { "effects", Effects },
                { "rgb1", (int[])cur.A.Clone() }, { "rgb2", (int[])cur.B.Clone() },
                { "block", cur.Block }, { "period", cur.Period },
            };
    }

    // Change the effect (null keeps the current one); null values keep their setting.
    public static void Apply(string effect, int[] a, int[] b, int? block, double? period)
    {
        if (effect != null && Array.IndexOf(Effects, effect) < 0)
            throw new ArgumentException("Unknown effect '" + effect + "'; expected one of " + string.Join(", ", Effects));
        bool run;
        lock (Lock)
        {
            if (effect != null) cur.Effect = effect;
            if (a != null) cur.A = Clamp(a);
            if (b != null) cur.B = Clamp(b);
            if (block.HasValue) cur.Block = Math.Max(1, Math.Min(240, block.Value));
            if (period.HasValue) cur.Period = Math.Max(0.2, Math.Min(60, period.Value));
            run = cur.Effect != "none";
        }
        Save();
        if (run) Start(); else Stop();
    }

    public static void Resume()
    {
        try
        {
            if (statePath == null || !File.Exists(statePath)) return;
            var saved = Json.Deserialize<Settings>(File.ReadAllText(statePath));
            if (saved == null || Array.IndexOf(Effects, saved.Effect) < 0) return;
            lock (Lock) cur = saved;
            if (saved.Effect != "none") { log("Resuming effect " + saved.Effect); Start(); }
        }
        catch (Exception e) { log("Couldn't resume effect: " + e.Message); }
    }

    // Put JARGB_1..3 back in the form MSI's software uses (call once the effect has stopped).
    public static void ReleaseHeaders()
    {
        try
        {
            using (var h = Hid.Open())
            {
                var setup = Hid.Get(h, 0x50, Hid.SetupSize);
                for (int row = 0; row < 3; row++) if (Hid.IsPerLed(setup, row)) Hid.MakeMsi(setup, row);
                Hid.Set(h, setup);
            }
        }
        catch (Exception e) { log("Couldn't hand the ARGB headers back to MSI: " + e.Message); }
    }

    static int[] Clamp(int[] c) { return new[] { Math.Max(0, Math.Min(255, c[0])), Math.Max(0, Math.Min(255, c[1])), Math.Max(0, Math.Min(255, c[2])) }; }

    static void Save()
    {
        if (statePath == null) return;
        try { string json; lock (Lock) json = Json.Serialize(cur); File.WriteAllText(statePath, json); }
        catch (Exception e) { log("Couldn't save effect: " + e.Message); }
    }

    static void Start()
    {
        if (thread != null && thread.IsAlive) return;
        stopping = false;
        thread = new Thread(Loop) { IsBackground = true, Name = "Effects" };
        thread.Start();
    }

    static void Stop()
    {
        stopping = true;
        if (thread != null) thread.Join(3000);
        thread = null;
    }

    static void Loop()
    {
        Microsoft.Win32.SafeHandles.SafeFileHandle h = null;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        double lastSetup = double.NegativeInfinity;
        int leds = 30;
        string lastError = null;
        while (!stopping)
        {
            Settings s;
            lock (Lock) s = new Settings { Effect = cur.Effect, A = cur.A, B = cur.B, Block = cur.Block, Period = cur.Period };
            try
            {
                if (h == null) { h = Hid.Open(); lastSetup = double.NegativeInfinity; }
                double now = clock.Elapsed.TotalSeconds;
                if (now - lastSetup > 5)
                {
                    var setup = Hid.Get(h, 0x50, Hid.SetupSize);
                    bool changed = false;
                    for (int row = 0; row < 3; row++)
                        if (!Hid.IsPerLed(setup, row)) { Hid.MakePerLed(setup, row); changed = true; }
                    if (changed) Hid.Set(h, setup);
                    leds = setup[16] > 0 ? setup[16] : 30;   // MSI's LED count for JARGB_1
                    lastSetup = now;
                }
                byte[] frame = Frame(s, leds, now);
                for (int header = 0; header < 3; header++) Hid.Set(h, Hid.ColorReport(header, frame, leds));
                lastError = null;
            }
            catch (Exception e)
            {
                if (e.Message != lastError) log("Effect " + s.Effect + ": " + e.Message + "; retrying");
                lastError = e.Message;
                if (h != null) { h.Dispose(); h = null; }
                Thread.Sleep(2000);
                continue;
            }
            Thread.Sleep(s.Effect == "two_tone" ? 500 : 33);
        }
        if (h != null) h.Dispose();
    }

    static byte Mix(int a, int b, double t) { return (byte)Math.Round(a + (b - a) * t); }

    static byte[] Frame(Settings s, int leds, double seconds)
    {
        double t = seconds / s.Period;                 // cycles elapsed
        var rgb = new byte[leds * 3];
        for (int i = 0; i < leds; i++)
        {
            double k;                                  // 0 = colour A, 1 = colour B
            switch (s.Effect)
            {
                case "spin":
                    int shift = (int)Math.Floor(t * 2 * s.Block);   // one full pattern per cycle
                    k = ((i + shift) / s.Block) % 2;
                    break;
                case "flow":
                    k = (Math.Sin(2 * Math.PI * (i / (2.0 * s.Block) - t)) + 1) / 2;
                    break;
                case "swap":
                    double fade = (Math.Sin(2 * Math.PI * t) + 1) / 2;
                    k = (i / s.Block) % 2 == 0 ? fade : 1 - fade;
                    break;
                default:                               // two_tone
                    k = (i / s.Block) % 2;
                    break;
            }
            for (int c = 0; c < 3; c++) rgb[i * 3 + c] = Mix(s.A[c], s.B[c], k);
        }
        return rgb;
    }
}
