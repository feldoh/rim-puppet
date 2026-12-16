using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RimWorld;
using UnityEngine;
using Verse;

namespace rim_puppet;

/// <summary>
/// HTTP server running on localhost:19876 that exposes the puppet API to
/// external test runners (puppet.py). Starts from the mod constructor and
/// runs on a background daemon thread for the lifetime of the process.
///
/// API:
///   GET  /status    → program state, version
///   GET  /snapshot  → current frame's button catalog
///   GET  /windows   → open WindowStack windows (main-thread round-trip)
///   GET  /mods      → loaded mod list (main-thread round-trip)
///   POST /action    → click_label, or future actions
/// </summary>
public static class PuppetServer
{
    public const int Port = 19876;
    public const string Version = "1.0";

    static HttpListener _listener;
    static Thread _thread;

    static readonly JsonSerializerSettings _jsonSettings = new JsonSerializerSettings
    {
        Formatting = Formatting.None,
        NullValueHandling = NullValueHandling.Ignore,
    };

    public static void Start(Harmony harmony)
    {
        if (_listener != null) return;

        // Retry binding in case the previous process hasn't fully released the port.
        const int maxRetries = 5;
        for (int attempt = 1; attempt <= maxRetries; attempt++)
        {
            var listener = new HttpListener();
            listener.Prefixes.Add($"http://localhost:{Port}/");

            try
            {
                listener.Start();
                _listener = listener;
                break;
            }
            catch (Exception e)
            {
                listener.Close();
                if (attempt == maxRetries)
                {
                    ModLog.Error($"PuppetServer: failed to bind on port {Port} after {maxRetries} attempts", e);
                    return;
                }
                ModLog.Warn($"PuppetServer: port {Port} busy, retrying ({attempt}/{maxRetries})...");
                Thread.Sleep(2000);
            }
        }

        _thread = new Thread(ListenLoop)
        {
            IsBackground = true,
            Name = "RimPuppet-HTTP"
        };
        _thread.Start();

        ModLog.Log($"PuppetServer listening on http://localhost:{Port}/");
    }

    public static void Stop()
    {
        try { _listener?.Stop(); }
        catch { /* ignore */ }
        _listener = null;
    }

    // -----------------------------------------------------------------------
    // Listen loop
    // -----------------------------------------------------------------------

    static void ListenLoop()
    {
        while (_listener != null && _listener.IsListening)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = _listener.GetContext();
            }
            catch (HttpListenerException)
            {
                break; // listener was stopped
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception e)
            {
                ModLog.Error("PuppetServer: GetContext threw", e);
                break;
            }

            // Handle each request on a threadpool thread so the listener loop
            // is never blocked by slow handlers.
            ThreadPool.QueueUserWorkItem(_ => HandleRequest(ctx));
        }
    }

    // -----------------------------------------------------------------------
    // Request dispatch
    // -----------------------------------------------------------------------

    static void HandleRequest(HttpListenerContext ctx)
    {
        var req = ctx.Request;
        var res = ctx.Response;

        try
        {
            string path   = req.Url?.AbsolutePath?.TrimEnd('/') ?? "/";
            string method = req.HttpMethod?.ToUpperInvariant() ?? "GET";

            object result;
            int    status = 200;

            if (method == "GET" && path == "/status")
                result = RouteStatus();
            else if (method == "GET" && path == "/snapshot")
                result = RouteSnapshot();
            else if (method == "GET" && path == "/windows")
                result = RouteWindows();
            else if (method == "GET" && path == "/mods")
                result = RouteMods();
            else if (method == "POST" && path == "/action")
                result = RouteAction(ReadBody(req));
            else
            {
                status = 404;
                result = new { ok = false, error = $"Unknown route: {method} {path}" };
            }

            WriteJson(res, status, result);
        }
        catch (Exception e)
        {
            ModLog.Error("PuppetServer: unhandled request error", e);
            try { WriteJson(res, 500, new { ok = false, error = e.Message }); }
            catch { /* response already closed */ }
        }
    }

    // -----------------------------------------------------------------------
    // Routes
    // -----------------------------------------------------------------------

    static object RouteStatus()
    {
        // Current.ProgramState is an int-backed enum — safe to read off main thread on x86/x64.
        return new
        {
            running       = true,
            version       = Version,
            port          = Port,
            program_state = Current.ProgramState.ToString()
        };
    }

    static object RouteSnapshot()
    {
        var snap = UISnapshot.GetSnapshot();
        return new
        {
            frame    = snap.frame,
            screen_w = snap.screenW,
            screen_h = snap.screenH,
            buttons  = snap.buttons,
            labels   = snap.labels
        };
    }

    static object RouteWindows()
    {
        List<object> windows = null;
        bool completed = MainThreadQueue.EnqueueAndWait(() =>
        {
            windows = WindowInspector.GetWindows();
        });

        if (!completed)
            return new { ok = false, error = "timeout waiting for main thread" };

        return new { windows };
    }

    static object RouteMods()
    {
        List<object> mods = null;
        bool completed = MainThreadQueue.EnqueueAndWait(() =>
        {
            mods = WindowInspector.GetLoadedMods();
        });

        if (!completed)
            return new { ok = false, error = "timeout waiting for main thread" };

        return new { mods };
    }

    static object RouteAction(string body)
    {
        JObject args;
        try
        {
            args = JObject.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
        }
        catch (JsonReaderException)
        {
            return new { ok = false, error = "invalid JSON body" };
        }

        string actionType = args.Value<string>("type");
        if (string.IsNullOrEmpty(actionType))
            return new { ok = false, error = "missing 'type' field" };

        switch (actionType)
        {
            case "click_label":
                string label = args.Value<string>("label");
                if (string.IsNullOrEmpty(label))
                    return new { ok = false, error = "click_label requires 'label'" };
                PendingClicks.Enqueue(label);
                return new { ok = true, queued = true, label };

            case "clear_clicks":
                PendingClicks.Clear();
                return new { ok = true };

            case "spawn_thing":
                return ActionSpawnThing(args);

            case "select_thing":
                return ActionSelectThing(args);

            case "god_mode":
                return ActionGodMode(args);

            case "exec":
                return ActionExec(args);

            case "key_press":
                return ActionKeyPress(args);

            default:
                return new { ok = false, error = $"unknown action type: {actionType}" };
        }
    }

    // -----------------------------------------------------------------------
    // Action implementations
    // -----------------------------------------------------------------------

    static object ActionSpawnThing(JObject args)
    {
        string defName = args.Value<string>("def");
        if (string.IsNullOrEmpty(defName))
            return new { ok = false, error = "spawn_thing requires 'def'" };

        object result = null;
        bool completed = MainThreadQueue.EnqueueAndWait(() =>
        {
            var def = DefDatabase<ThingDef>.GetNamedSilentFail(defName);
            if (def == null)
            {
                result = new { ok = false, error = $"ThingDef '{defName}' not found" };
                return;
            }

            var map = Find.CurrentMap;
            if (map == null)
            {
                result = new { ok = false, error = "no current map" };
                return;
            }

            // Find a walkable cell near map center
            IntVec3 cell = map.Center;
            if (!cell.Standable(map))
            {
                cell = CellFinder.StandableCellNear(cell, map, 20);
            }

            Thing thing;
            if (def.race != null)
            {
                // It's a pawn
                thing = PawnGenerator.GeneratePawn(def.race != null ? PawnKindDefOf.Colonist : null, Faction.OfPlayer);
            }
            else
            {
                thing = ThingMaker.MakeThing(def, def.MadeFromStuff ? GenStuff.DefaultStuffFor(def) : null);
                if (thing.def.minifiedDef != null)
                {
                    // It's a minifiable building — place it directly (not minified)
                }
                thing.SetFactionDirect(Faction.OfPlayer);
            }

            GenSpawn.Spawn(thing, cell, map);
            result = new { ok = true, def = defName, cell = $"{cell.x},{cell.z}", thingId = thing.ThingID };
        });

        if (!completed)
            return new { ok = false, error = "timeout waiting for main thread" };
        return result;
    }

    static object ActionSelectThing(JObject args)
    {
        string defName = args.Value<string>("def");
        string thingId = args.Value<string>("thing_id");

        object result = null;
        bool completed = MainThreadQueue.EnqueueAndWait(() =>
        {
            var map = Find.CurrentMap;
            if (map == null)
            {
                result = new { ok = false, error = "no current map" };
                return;
            }

            Thing target = null;
            if (!string.IsNullOrEmpty(thingId))
            {
                target = map.listerThings.AllThings.FirstOrDefault(t => t.ThingID == thingId);
            }
            else if (!string.IsNullOrEmpty(defName))
            {
                var def = DefDatabase<ThingDef>.GetNamedSilentFail(defName);
                if (def == null) { result = new { ok = false, error = $"ThingDef '{defName}' not found" }; return; }
                target = map.listerThings.ThingsOfDef(def).FirstOrDefault();
            }

            if (target == null) { result = new { ok = false, error = "thing not found on map" }; return; }

            Find.Selector.ClearSelection();
            Find.Selector.Select(target);
            result = new { ok = true, selected = target.ThingID, def = target.def.defName, position = $"{target.Position.x},{target.Position.z}" };
        });

        if (!completed)
            return new { ok = false, error = "timeout waiting for main thread" };
        return result;
    }

    static object ActionKeyPress(JObject args)
    {
        string text = args.Value<string>("text");
        string key = args.Value<string>("key");
        if (string.IsNullOrEmpty(text) && string.IsNullOrEmpty(key))
            return new { ok = false, error = "key_press requires 'text' or 'key'" };

        object result = null;
        bool completed = MainThreadQueue.EnqueueAndWait(() =>
        {
            if (!string.IsNullOrEmpty(text))
            {
                // Search all open windows for a QuickSearchWidget field and set its text
                if (Find.WindowStack?.Windows == null)
                {
                    result = new { ok = false, error = "no window stack" };
                    return;
                }
                foreach (var window in Find.WindowStack.Windows)
                {
                    var fields = window.GetType().GetFields(
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
                    foreach (var field in fields)
                    {
                        if (field.FieldType == typeof(QuickSearchWidget))
                        {
                            var widget = (QuickSearchWidget)field.GetValue(window);
                            if (widget != null)
                            {
                                widget.filter.Text = text;
                                result = new { ok = true, action = "set_search", text, window = window.GetType().Name };
                                return;
                            }
                        }
                    }
                }
                result = new { ok = false, error = "No QuickSearchWidget found in any open window" };
            }
            else if (!string.IsNullOrEmpty(key))
            {
                result = new { ok = false, error = "key simulation not yet implemented" };
            }
        });

        if (!completed)
            return new { ok = false, error = "timeout waiting for main thread" };
        return result;
    }

    static object ActionGodMode(JObject args)
    {
        bool? enable = args.Value<bool?>("enable");
        object result = null;
        bool completed = MainThreadQueue.EnqueueAndWait(() =>
        {
            if (enable.HasValue)
                DebugSettings.godMode = enable.Value;
            else
                DebugSettings.godMode = !DebugSettings.godMode;
            result = new { ok = true, god_mode = DebugSettings.godMode };
        });
        if (!completed)
            return new { ok = false, error = "timeout waiting for main thread" };
        return result;
    }

    static object ActionExec(JObject args)
    {
        string code = args.Value<string>("code");
        if (string.IsNullOrEmpty(code))
            return new { ok = false, error = "exec requires 'code' field" };

        object result = null;
        bool completed = MainThreadQueue.EnqueueAndWait(() =>
        {
            try
            {
                // Execute as a debug console command by evaluating a limited set of known commands
                // For safety, we support specific patterns rather than arbitrary code execution
                if (code.StartsWith("DebugSettings."))
                {
                    // Toggle debug settings: e.g. "DebugSettings.godMode = true"
                    var parts = code.Split(new[] { " = " }, 2, StringSplitOptions.None);
                    if (parts.Length == 2)
                    {
                        var field = typeof(DebugSettings).GetField(parts[0].Substring("DebugSettings.".Length));
                        if (field != null)
                        {
                            object val = bool.TryParse(parts[1], out var b) ? (object)b : parts[1];
                            field.SetValue(null, val);
                            result = new { ok = true, field = field.Name, value = field.GetValue(null) };
                            return;
                        }
                    }
                    result = new { ok = false, error = $"unknown DebugSettings field in: {code}" };
                }
                else
                {
                    result = new { ok = false, error = "exec only supports 'DebugSettings.X = value' patterns" };
                }
            }
            catch (Exception e)
            {
                result = new { ok = false, error = e.Message };
            }
        });

        if (!completed)
            return new { ok = false, error = "timeout waiting for main thread" };
        return result;
    }

    // -----------------------------------------------------------------------
    // HTTP helpers
    // -----------------------------------------------------------------------

    static string ReadBody(HttpListenerRequest req)
    {
        if (!req.HasEntityBody) return "";
        using var reader = new StreamReader(req.InputStream, req.ContentEncoding ?? Encoding.UTF8);
        return reader.ReadToEnd();
    }

    static void WriteJson(HttpListenerResponse res, int statusCode, object obj)
    {
        string json  = JsonConvert.SerializeObject(obj, _jsonSettings);
        byte[] bytes = Encoding.UTF8.GetBytes(json);

        res.StatusCode      = statusCode;
        res.ContentType     = "application/json; charset=utf-8";
        res.ContentLength64 = bytes.Length;
        res.AddHeader("Access-Control-Allow-Origin", "*"); // allow local tooling

        try
        {
            res.OutputStream.Write(bytes, 0, bytes.Length);
        }
        finally
        {
            res.OutputStream.Close();
        }
    }
}
