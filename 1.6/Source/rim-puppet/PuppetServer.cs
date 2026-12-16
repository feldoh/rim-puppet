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

            case "await_signal":
                return ActionAwaitSignal(args);

            case "ideo_report":
                return ActionIdeoReport(args);

            case "save_game":
                return ActionSaveGame(args);

            case "load_game":
                return ActionLoadGame(args);

            case "incident":
                return ActionIncident(args);

            case "generate_pawn":
                return ActionGeneratePawn(args);

            case "inspect":
                return ActionInspect(args);

            case "cancel_signal":
                UserSignal.Cancel();
                return new { ok = true };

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

    static object ActionAwaitSignal(JObject args)
    {
        string prompt = args.Value<string>("prompt") ?? "Signal when ready (Ctrl+Shift+P)";
        int timeoutMs = args.Value<int?>("timeout") ?? 30000;

        // StartWaiting must be called on main thread so the overlay draws
        bool started = MainThreadQueue.EnqueueAndWait(() =>
        {
            UserSignal.StartWaiting(prompt);
        });
        if (!started)
            return new { ok = false, error = "timeout starting signal wait" };

        // Block this HTTP thread until signal arrives (or timeout)
        var signal = UserSignal.WaitForSignal(timeoutMs);
        if (signal == null)
            return new { ok = false, error = "timeout waiting for user signal" };

        return new
        {
            ok = true,
            mouse_screen = new { x = signal.mouseScreenX, y = signal.mouseScreenY },
            mouse_cell = new { x = signal.cellX, z = signal.cellZ },
            thing_under_cursor = signal.thingUnderCursor != null ? new
            {
                thing_id = signal.thingUnderCursor.thingId,
                def = signal.thingUnderCursor.defName,
                label = signal.thingUnderCursor.label,
                x = signal.thingUnderCursor.x,
                z = signal.thingUnderCursor.z,
            } : null,
            selected_things = signal.selectedThings.Select(t => new
            {
                thing_id = t.thingId,
                def = t.defName,
                label = t.label,
                x = t.x,
                z = t.z,
            }).ToList<object>(),
            windows = signal.windows,
        };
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

    /// <summary>
    /// Dump ideology state: every Ideo in the game, every faction's primary/minor ideos,
    /// and the kind/faction/ideo of humanlike pawns on the current map. Ideology-DLC aware.
    /// </summary>
    static object ActionIdeoReport(JObject args)
    {
        object result = null;
        bool completed = MainThreadQueue.EnqueueAndWait(() =>
        {
            if (Verse.Current.Game == null)
            {
                result = new { ok = false, error = "no game in progress" };
                return;
            }

            var ideos = Find.IdeoManager.IdeosListForReading.Select(i => new
            {
                id = i.id,
                name = i.name,
                memes = i.memes.Select(m => m.defName).ToList(),
            }).ToList<object>();

            var factions = Find.FactionManager.AllFactionsListForReading.Select(f => new
            {
                name = f.Name,
                def = f.def.defName,
                load_id = f.loadID,
                is_player = f.IsPlayer,
                primary_ideo_id = f.ideos?.PrimaryIdeo?.id,
                primary_ideo_name = f.ideos?.PrimaryIdeo?.name,
                minor_ideo_ids = f.ideos?.IdeosMinorListForReading.Select(i => i.id).ToList(),
                leader_kind = f.leader?.kindDef?.defName,
                leader_ideo_id = f.leader?.Ideo?.id,
            }).ToList<object>();

            var pawns = new List<object>();
            var map = Find.CurrentMap;
            if (map != null)
            {
                foreach (var p in map.mapPawns.AllPawnsSpawned)
                {
                    if (p.RaceProps?.Humanlike != true) continue;
                    pawns.Add(new
                    {
                        name = p.LabelShort,
                        kind = p.kindDef?.defName,
                        faction = p.Faction?.Name,
                        faction_load_id = p.Faction?.loadID,
                        ideo_id = p.Ideo?.id,
                        ideo_name = p.Ideo?.name,
                        // >0 means the pawn was switched after generation rather than generated
                        // on its ideo (e.g. via a post-gen SetIdeo) — useful for verifying that
                        // forced-ideology mods use the FixedIdeo generation path.
                        previous_ideo_count = p.ideo?.PreviousIdeos?.Count,
                    });
                }
            }

            result = new { ok = true, ideos, factions, map_pawns = pawns };
        });

        if (!completed)
            return new { ok = false, error = "timeout waiting for main thread" };
        return result;
    }

    /// <summary>Save the current game. Args: name (save file name, no extension).</summary>
    static object ActionSaveGame(JObject args)
    {
        string name = args.Value<string>("name");
        if (string.IsNullOrEmpty(name))
            return new { ok = false, error = "save_game requires 'name'" };

        object result = null;
        bool completed = MainThreadQueue.EnqueueAndWait(() =>
        {
            if (Verse.Current.Game == null)
            {
                result = new { ok = false, error = "no game in progress" };
                return;
            }
            GameDataSaveLoader.SaveGame(name);
            result = new { ok = true, saved = name };
        });

        if (!completed)
            return new { ok = false, error = "timeout waiting for main thread" };
        return result;
    }

    /// <summary>Load a saved game by name (works from main menu or in game). Args: name.</summary>
    static object ActionLoadGame(JObject args)
    {
        string name = args.Value<string>("name");
        if (string.IsNullOrEmpty(name))
            return new { ok = false, error = "load_game requires 'name'" };

        object result = null;
        bool completed = MainThreadQueue.EnqueueAndWait(() =>
        {
            string path = GenFilePaths.FilePathForSavedGame(name);
            if (!File.Exists(path))
            {
                result = new { ok = false, error = $"no save named '{name}'" };
                return;
            }
            GameDataSaveLoader.LoadGame(name);
            result = new { ok = true, loading = name };
        });

        if (!completed)
            return new { ok = false, error = "timeout waiting for main thread" };
        return result;
    }

    /// <summary>
    /// Fire an incident (e.g. RaidEnemy) on the current map.
    /// Args: incident (defName, default RaidEnemy), faction (defName, optional), points (optional).
    /// </summary>
    static object ActionIncident(JObject args)
    {
        string incidentName = args.Value<string>("incident") ?? "RaidEnemy";
        string factionDefName = args.Value<string>("faction");
        float? points = args.Value<float?>("points");

        object result = null;
        bool completed = MainThreadQueue.EnqueueAndWait(() =>
        {
            var incidentDef = DefDatabase<IncidentDef>.GetNamedSilentFail(incidentName);
            if (incidentDef == null)
            {
                result = new { ok = false, error = $"IncidentDef '{incidentName}' not found" };
                return;
            }
            var map = Find.CurrentMap;
            if (map == null)
            {
                result = new { ok = false, error = "no current map" };
                return;
            }

            var parms = StorytellerUtility.DefaultParmsNow(incidentDef.category, map);
            if (points.HasValue)
                parms.points = points.Value;

            if (!string.IsNullOrEmpty(factionDefName))
            {
                var faction = Find.FactionManager.AllFactionsListForReading
                    .FirstOrDefault(f => f.def.defName == factionDefName);
                if (faction == null)
                {
                    result = new { ok = false, error = $"no faction with def '{factionDefName}' in this game" };
                    return;
                }
                parms.faction = faction;
            }

            bool fired = incidentDef.Worker.TryExecute(parms);
            result = new { ok = fired, incident = incidentName, faction = parms.faction?.Name, points = parms.points, error = fired ? null : "IncidentWorker.TryExecute returned false" };
        });

        if (!completed)
            return new { ok = false, error = "timeout waiting for main thread" };
        return result;
    }

    /// <summary>
    /// Generate and spawn a single pawn with an explicit PawnGenerationRequest — a deterministic
    /// harness for testing generation-affecting mods. Args: kind (PawnKindDef defName, required),
    /// faction (FactionDef defName, optional), fixed_ideo_id (Ideo.id to pass as the request's
    /// FixedIdeo, optional — simulates callers like trader group workers that pin an ideology).
    /// Returns the resulting pawn's kind/faction/ideo and previous-ideo count.
    /// </summary>
    static object ActionGeneratePawn(JObject args)
    {
        string kindName = args.Value<string>("kind");
        string factionDefName = args.Value<string>("faction");
        int? fixedIdeoId = args.Value<int?>("fixed_ideo_id");
        if (string.IsNullOrEmpty(kindName))
            return new { ok = false, error = "generate_pawn requires 'kind'" };

        object result = null;
        bool completed = MainThreadQueue.EnqueueAndWait(() =>
        {
            var map = Find.CurrentMap;
            if (map == null)
            {
                result = new { ok = false, error = "no current map" };
                return;
            }
            Faction faction = null;
            if (!string.IsNullOrEmpty(factionDefName))
            {
                faction = Find.FactionManager.AllFactionsListForReading.FirstOrDefault(f => f.def.defName == factionDefName);
                if (faction == null)
                {
                    result = new { ok = false, error = $"no faction with def '{factionDefName}'" };
                    return;
                }
            }

            // Resolve the kind the way real generation does: prefer the object referenced by the
            // faction's own group makers. Mods (e.g. Total Control) may substitute cloned
            // PawnKindDefs there that share a defName with the DefDatabase original but carry
            // different data — a DefDatabase lookup would silently miss them.
            PawnKindDef kind = null;
            bool viaFactionGroups = false;
            if (faction?.def != null)
            {
                IEnumerable<PawnKindDef> factionKinds = (faction.def.pawnGroupMakers ?? new List<PawnGroupMaker>())
                    .SelectMany(g =>
                        (g.options ?? new List<PawnGenOption>())
                            .Concat(g.traders ?? new List<PawnGenOption>())
                            .Concat(g.carriers ?? new List<PawnGenOption>())
                            .Concat(g.guards ?? new List<PawnGenOption>())
                    )
                    .Select(o => o.kind)
                    .Concat(faction.def.fixedLeaderKinds ?? new List<PawnKindDef>());
                if (faction.def.basicMemberKind != null)
                    factionKinds = factionKinds.Append(faction.def.basicMemberKind);
                kind = factionKinds.FirstOrDefault(k => k != null && k.defName == kindName);
                viaFactionGroups = kind != null;
            }
            kind ??= DefDatabase<PawnKindDef>.GetNamedSilentFail(kindName);
            if (kind == null)
            {
                result = new { ok = false, error = $"PawnKindDef '{kindName}' not found" };
                return;
            }
            Ideo fixedIdeo = null;
            if (fixedIdeoId.HasValue)
            {
                fixedIdeo = Find.IdeoManager.IdeosListForReading.FirstOrDefault(i => i.id == fixedIdeoId.Value);
                if (fixedIdeo == null)
                {
                    result = new { ok = false, error = $"no ideo with id {fixedIdeoId.Value}" };
                    return;
                }
            }

            var request = new PawnGenerationRequest(kind, faction, PawnGenerationContext.NonPlayer, map.Tile,
                forceGenerateNewPawn: true, fixedIdeo: fixedIdeo);
            Pawn pawn = PawnGenerator.GeneratePawn(request);
            IntVec3 cell = CellFinder.StandableCellNear(map.Center, map, 20);
            GenSpawn.Spawn(pawn, cell, map);

            result = new
            {
                ok = true,
                name = pawn.LabelShort,
                kind = pawn.kindDef?.defName,
                kind_via_faction_groups = viaFactionGroups,
                faction = pawn.Faction?.Name,
                requested_fixed_ideo_id = fixedIdeoId,
                ideo_id = pawn.Ideo?.id,
                ideo_name = pawn.Ideo?.name,
                previous_ideo_count = pawn.ideo?.PreviousIdeos?.Count,
            };
        });

        if (!completed)
            return new { ok = false, error = "timeout waiting for main thread" };
        return result;
    }

    /// <summary>
    /// Reflectively read a static member path: "Some.Namespace.Type.StaticMember.field.prop".
    /// Walks fields/properties (public or not) and renders the leaf value: dictionaries and
    /// enumerables are expanded one level (up to 100 entries), everything else is ToString'd.
    /// Read-only; intended for mod diagnostics without a rebuild.
    /// </summary>
    static object ActionInspect(JObject args)
    {
        string path = args.Value<string>("path");
        if (string.IsNullOrEmpty(path))
            return new { ok = false, error = "inspect requires 'path'" };

        object result = null;
        bool completed = MainThreadQueue.EnqueueAndWait(() =>
        {
            try
            {
                string[] parts = path.Split('.');
                const System.Reflection.BindingFlags flags =
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic |
                    System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Instance;

                // Find the longest prefix that resolves to a type.
                Type type = null;
                int consumed = 0;
                for (int i = parts.Length; i >= 1; i--)
                {
                    string candidate = string.Join(".", parts.Take(i));
                    type = GenTypes.GetTypeInAnyAssembly(candidate);
                    if (type != null) { consumed = i; break; }
                }
                if (type == null)
                {
                    result = new { ok = false, error = $"no type found in path '{path}'" };
                    return;
                }

                object current = null; // static context
                Type currentType = type;
                for (int i = consumed; i < parts.Length; i++)
                {
                    // Dictionary key / list index access: dict entries win over member names.
                    if (current is System.Collections.IDictionary walkDict && walkDict.Contains(parts[i]))
                    {
                        current = walkDict[parts[i]];
                        currentType = current?.GetType() ?? currentType;
                        continue;
                    }
                    if (current is System.Collections.IList walkList && int.TryParse(parts[i], out int idx) && idx >= 0 && idx < walkList.Count)
                    {
                        current = walkList[idx];
                        currentType = current?.GetType() ?? currentType;
                        continue;
                    }

                    var field = currentType.GetField(parts[i], flags);
                    if (field != null)
                    {
                        current = field.GetValue(field.IsStatic ? null : current);
                    }
                    else
                    {
                        var prop = currentType.GetProperty(parts[i], flags);
                        if (prop == null)
                        {
                            result = new { ok = false, error = $"member '{parts[i]}' not found on {currentType.Name}" };
                            return;
                        }
                        current = prop.GetValue(prop.GetMethod?.IsStatic == true ? null : current);
                    }
                    if (current == null && i < parts.Length - 1)
                    {
                        result = new { ok = false, error = $"'{parts[i]}' is null; cannot continue path" };
                        return;
                    }
                    currentType = current?.GetType() ?? currentType;
                }

                result = new { ok = true, path, value = RenderValue(current, 0) };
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

    static object RenderValue(object value, int depth)
    {
        if (value == null) return null;
        if (value is string || value.GetType().IsPrimitive || value is Enum)
            return value.ToString();
        if (depth >= 2)
            return value.ToString();

        if (value is System.Collections.IDictionary dict)
        {
            var entries = new Dictionary<string, object>();
            int n = 0;
            foreach (System.Collections.DictionaryEntry e in dict)
            {
                if (n++ >= 100) { entries["..."] = "truncated"; break; }
                entries[e.Key?.ToString() ?? "<null>"] = RenderValue(e.Value, depth + 1);
            }
            return entries;
        }
        if (value is System.Collections.IEnumerable seq)
        {
            var items = new List<object>();
            int n = 0;
            foreach (object item in seq)
            {
                if (n++ >= 100) { items.Add("...truncated"); break; }
                items.Add(RenderValue(item, depth + 1));
            }
            return items;
        }
        return value.ToString();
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
