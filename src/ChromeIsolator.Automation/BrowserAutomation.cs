using System.Text;
using System.Text.Json.Nodes;
using System.Collections.Concurrent;
namespace ChromeIsolator.Automation;

public sealed class BrowserAutomation : IAsyncDisposable
{
    private sealed record Frame(string Id, string Session, int Context, int Index);
    private sealed record Snapshot(string Generation, string Profile, string Tab, Frame[] Frames, DateTimeOffset Time, JsonNode Data);
    private sealed class Watch(string id, JsonNode p, JsonNode info, JsonNode before, int seconds, int cursor)
    {
        public string Id = id; public JsonNode Params = p.Clone()!, Info = info.Clone()!, Before = before, Latest = before;
        public DateTimeOffset Start = DateTimeOffset.UtcNow, Deadline = DateTimeOffset.UtcNow.AddSeconds(seconds);
        public string State = "running", Reason = ""; public bool Matched; public int Cursor = cursor, Dropped;
        public JsonNode? FinalResult; public int HistoryBytes;
        public List<JsonNode> Events = []; public CancellationTokenSource Cancel = new(); public readonly object Sync = new();
    }
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(3) };
    private readonly ConcurrentDictionary<string, CdpConnection> _connections = new();
    private readonly ConcurrentDictionary<string, string> _sessions = new();
    private readonly ConcurrentDictionary<string, string> _profileGenerations = new();
    private readonly ConcurrentDictionary<string, Snapshot> _snapshots = new();
    private readonly ConcurrentDictionary<string, Watch> _watches = new();
    private readonly ConcurrentDictionary<string, bool> _busy = new();
    private readonly object _pruneSync = new();
    private readonly SemaphoreSlim _connect = new(1), _watchAdmission = new(1);
    private readonly string _script = Json.Resource("page-agent.js");
    private async Task<JsonNode> Http(string path, int port)
    {
        if (port is < 1 or > 65535)
            throw new AutomationException("cdp_unavailable", "No local debugging endpoint");
        using var response = await _http.GetAsync($"http://127.0.0.1:{port}/{path}", HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();
        using var input = await response.Content.ReadAsStreamAsync();
        using var data = new MemoryStream();
        var buf = new byte[8192];
        int n;
        while ((n = await input.ReadAsync(buf)) > 0)
        {
            if (data.Length + n > 32 * 1024 * 1024)
                throw new AutomationException("message_too_large", "CDP HTTP response exceeds limit");
            data.Write(buf, 0, n);
        }
        return JsonNode.Parse(data.ToArray())!;
    }
    private async Task<CdpConnection> Connection(JsonNode info)
    {
        var key = info.S("generation");
        await _connect.WaitAsync();
        try
        {
            var profile = info.S("profile");
            if (_profileGenerations.TryGetValue(profile, out var previous) && previous != key)
                await Invalidate(profile);
            _profileGenerations[profile] = key;
            if (_connections.TryGetValue(key, out var old))
            {
                if (!old.IsClosed)
                    return old;
                await Invalidate(profile, "connection_lost");
                _profileGenerations[profile] = key;
            }
            if (_connections.Count >= 32)
                throw new AutomationException("resource_limit", "At most 32 connections");
            var version = await Http("json/version", info.I("port"));
            if (!Uri.TryCreate(version.S("webSocketDebuggerUrl"), UriKind.Absolute, out var uri) || uri.Scheme != "ws" || uri.Port != info.I("port") || uri.Host is not ("127.0.0.1" or "localhost" or "[::1]"))
                throw new AutomationException("invalid_endpoint", "Browser WebSocket must use verified loopback port");
            var c = new CdpConnection();
            await c.Connect(uri);
            await c.Send("Target.setDiscoverTargets", Json.Obj(("discover", true)));
            _connections[key] = c;
            return c;
        }
        finally { _connect.Release(); }
    }
    private async Task<JsonNode> Tab(JsonNode p, JsonNode info)
    {
        if (p.S("tab").Length == 0)
            throw new AutomationException("tab_required", "Select explicit tab from page list/open");
        return (await Http("json/list", info.I("port"))).A().FirstOrDefault(t => t.S("id") == p.S("tab") && t.S("type") == "page") ?? throw new AutomationException("page_closed", "Selected tab no longer exists");
    }
    private async Task<(CdpConnection C, Frame[] Frames, JsonArray Gaps)> Frames(JsonNode p, JsonNode info)
    {
        await Tab(p, info);
        var c = await Connection(info);
        var key = info.S("generation") + ":" + p.S("tab");
        if (!_sessions.TryGetValue(key, out var session))
        {
            session = (await c.Send("Target.attachToTarget", Json.Obj(("targetId", p["tab"]), ("flatten", true)))).S("sessionId");
            _sessions[key] = session;
        }
        var tree = await c.Send("Page.getFrameTree", session: session);
        var ids = new List<string>();
        void Collect(JsonNode? t)
        {
            ids.Add(t?["frame"].S("id") ?? "");
            foreach (var child in t?["childFrames"].A() ?? [])
                Collect(child);
        }
        Collect(tree["frameTree"]);
        var targets = await c.Send("Target.getTargets");
        foreach (var target in targets["targetInfos"].A().Where(t => t.S("type") == "iframe" && !ids.Contains(t.S("targetId"))))
            try
            {
                await c.Send("DOM.getFrameOwner", Json.Obj(("frameId", target?["targetId"])), session);
                ids.Add(target.S("targetId"));
            }
            catch { }

        var frames = new List<Frame>();
        var owners = new Dictionary<string, string>();
        var gaps = new JsonArray();
        for (var index = 0; index < ids.Count; index++)
        {
            if (index >= 64)
            {
                gaps.Add(Json.Obj(("reason", "frame_limit")));
                break;
            }
            var id = ids[index];
            var frameSession = owners.GetValueOrDefault(id, session);
            try
            {
                JsonNode world;
                try
                {
                    world = await c.Send("Page.createIsolatedWorld", Json.Obj(("frameId", id), ("worldName", "IsolatorAutomation")), frameSession);
                }
                catch { var childKey = key + ":" + id; if (!_sessions.TryGetValue(childKey, out frameSession)) { frameSession = (await c.Send("Target.attachToTarget", Json.Obj(("targetId", id), ("flatten", true)))).S("sessionId"); _sessions[childKey] = frameSession; } world = await c.Send("Page.createIsolatedWorld", Json.Obj(("frameId", id), ("worldName", "IsolatorAutomation")), frameSession); }
                var f = new Frame(id, frameSession, world.I("executionContextId"), index);
                await c.Evaluate(_script, f.Session, f.Context);
                foreach (var domain in new[] { "Page", "Runtime", "Network" })
                    try
                    {
                        await c.Send(domain + ".enable", domain == "Network" ? Json.Obj(("maxTotalBufferSize", 1048576), ("maxResourceBufferSize", 262144)) : null, f.Session);
                    }
                    catch { }
                frames.Add(f);
                try
                {
                    var subtree = await c.Send("Page.getFrameTree", session: f.Session);
                    void Add(JsonNode? t)
                    {
                        var child = t?["frame"].S("id") ?? "";
                        if (child.Length > 0 && !ids.Contains(child))
                        {
                            ids.Add(child);
                            owners[child] = f.Session;
                        }
                        foreach (var n in t?["childFrames"].A() ?? [])
                            Add(n);
                    }
                    Add(subtree["frameTree"]);
                }
                catch { }
                foreach (var target in targets["targetInfos"].A().Where(t => t.S("type") == "iframe" && !ids.Contains(t.S("targetId"))))
                    try
                    {
                        await c.Send("DOM.getFrameOwner", Json.Obj(("frameId", target?["targetId"])), f.Session);
                        ids.Add(target.S("targetId"));
                        owners[target.S("targetId")] = f.Session;
                    }
                    catch { }
            }
            catch (Exception e) { gaps.Add(Json.Obj(("frame", id), ("reason", e.Message))); }
        }
        if (frames.Count == 0)
            throw new AutomationException("frame_unavailable", "No readable document");
        return (c, frames.ToArray(), gaps);
    }
    private static async Task<JsonNode> Call(CdpConnection c, Frame f, string method, JsonNode p) => await c.Evaluate($"globalThis.__isolator_page_agent_v1.{method}({p.Text()})", f.Session, f.Context) ?? new JsonObject();
    private void Prune()
    {
        lock (_pruneSync)
            PruneHistory();
    }
    private void PruneHistory()
    {
        foreach (var entry in _snapshots)
            if (DateTimeOffset.UtcNow - entry.Value.Time > TimeSpan.FromMinutes(10))
                _snapshots.TryRemove(entry.Key, out _);
        while (_snapshots.Count > 16)
        {
            var oldest = _snapshots.MinBy(x => x.Value.Time);
            _snapshots.TryRemove(oldest.Key, out _);
        }
        foreach (var entry in _watches)
            lock (entry.Value.Sync)
                if (entry.Value.State != "running")
                {
                    CompactWatch(entry.Value);
                    if (DateTimeOffset.UtcNow - entry.Value.Start > TimeSpan.FromMinutes(10))
                        _watches.TryRemove(entry.Key, out _);
                }
        var history = _watches.Values.Where(w => w.FinalResult is not null).OrderBy(w => w.Start).ToList();
        var bytes = history.Sum(w => w.HistoryBytes);
        while (history.Count > 16 || bytes > 2 * 1024 * 1024)
        {
            var old = history[0];
            history.RemoveAt(0);
            _watches.TryRemove(old.Id, out _);
            bytes -= old.HistoryBytes;
        }
    }
    private async Task<JsonNode> Capture(JsonNode p, JsonNode info)
    {
        Prune();
        var id = "s-" + Guid.NewGuid();
        var (c, fs, gaps) = await Frames(p, info);
        var nodes = new JsonArray();
        JsonNode metadata = new JsonObject();
        var collected = new List<Frame>();
        var frameInfo = new JsonArray();
        var remaining = Math.Clamp(p.I("maxNodes") == 0 ? 20000 : p.I("maxNodes"), 1, 100000);
        var bytes = Math.Clamp(p.I("maxCaptureBytes") == 0 ? 8388608 : p.I("maxCaptureBytes"), 1024, 33554432);
        foreach (var f in fs)
        {
            if (remaining <= 0 || bytes <= 1024)
            {
                gaps.Add(Json.Obj(("frame", f.Id), ("reason", "capture_limit")));
                continue;
            }
            try
            {
                var r = await Call(c, f, "capture", Json.Obj(("token", id), ("maxNodes", remaining), ("maxCaptureBytes", bytes)));
                if (f.Index == 0)
                {
                    metadata = r.Clone()!;
                    metadata.AsObject().Remove("nodes");
                }
                collected.Add(f);
                frameInfo.Add(Json.Obj(("id", f.Id), ("index", f.Index), ("url", r["url"]), ("title", r["title"])));
                foreach (var raw in r["nodes"].A())
                {
                    var n = raw.Clone()!;
                    n["ref"] = $"f{f.Index}:" + raw.S("ref");
                    if (raw?["parent"] is not null)
                        n["parent"] = $"f{f.Index}:" + raw.S("parent");
                    n["frameId"] = f.Id;
                    nodes.Add(n);
                }
                remaining -= r["nodes"].A().Count();
                bytes -= Encoding.UTF8.GetByteCount(r.Text());
                if (!r.B("captureComplete"))
                    gaps.Add(Json.Obj(("frame", f.Id), ("reason", "capture_limit")));
            }
            catch (Exception e) { gaps.Add(Json.Obj(("frame", f.Id), ("reason", e.Message))); }
        }
        metadata["snapshot"] = id;
        metadata["nodes"] = nodes;
        metadata["frames"] = frameInfo;
        metadata["gaps"] = gaps;
        metadata["captureComplete"] = gaps.Count == 0;
        metadata["totalNodes"] = nodes.Count;
        metadata["consistency"] = "best_effort";
        metadata["generation"] = info["generation"].Clone();
        metadata["profile"] = info["profile"].Clone();
        metadata["tab"] = p["tab"].Clone();
        metadata["coverage"] = Json.Obj(("dom", "elements_and_text"), ("shadow", "open_roots; closed_roots_in_raw_capture_only"), ("canvas", "bitmap_requires_screenshot"), ("virtualized", "currently_loaded_DOM_only"), ("accessibility", "semantic_approximation_not_full_AX_tree"));
        _snapshots[id] = new(info.S("generation"), info.S("profile"), p.S("tab"), collected.ToArray(), DateTimeOffset.UtcNow, metadata);
        return metadata;
    }
    private Snapshot Stored(JsonNode p, JsonNode info)
    {
        Prune();
        if (!_snapshots.TryGetValue(p.S("snapshot"), out var s))
            throw new AutomationException("snapshot_expired", "Capture fresh snapshot");
        if (s.Generation != info.S("generation") || s.Profile != info.S("profile") || s.Tab != p.S("tab"))
            throw new AutomationException("stale_reference", "Reference belongs to another browser/tab");
        return s;
    }
    private static JsonNode Project(JsonNode raw, JsonNode p)
    {
        var result = raw.Clone()!;
        var nodes = raw["nodes"].A().ToList();
        if (p.S("root").Length > 0)
        {
            var refs = new HashSet<string> { p.S("root") };
            foreach (var n in nodes)
                if (refs.Contains(n.S("parent")))
                    refs.Add(n.S("ref"));
            nodes = nodes.Where(n => refs.Contains(n.S("ref"))).ToList();
        }
        if (p.S("query").Length > 0)
            nodes = nodes.Where(n => n.Text().Contains(p.S("query"), StringComparison.OrdinalIgnoreCase)).ToList();
        if (!p.B("includeHidden"))
            nodes = nodes.Where(n => n.B("visible")).ToList();
        var view = p.S("view");
        if (view.Length == 0)
            view = "summary";
        if (view == "text")
            nodes = nodes.Where(n => n.S("type") == "text").ToList();
        else if (view == "summary")
            nodes = nodes.Where(n => n.S("type") == "text" || n.S("role") != "generic" || n?["attributes"].S("id").Length > 0 || n?["attributes"].S("data-testid").Length > 0).ToList();
        var offset = Math.Clamp(p.I("offset"), 0, nodes.Count);
        var limit = Math.Clamp(p.I("limit") == 0 ? 40 : p.I("limit"), 1, 500);
        var budget = Math.Clamp(p.I("maxChars") == 0 ? 6000 : p.I("maxChars"), 512, 100000);
        var fields = p.S("fields").Length > 0 ? p.S("fields").Split(',') : view == "full" ? [] : new[] { "ref", "parent", "frameId", "tag", "role", "name", "text", "visible", "disabled", "value", "checked", "expanded" };
        var head = raw.Clone()!;
        head["nodes"] = new JsonArray();
        budget = Math.Max(0, budget - head.Text().Length - 350);
        var page = new JsonArray();
        var length = 0;
        foreach (var node in nodes.Skip(offset).Take(limit))
        {
            var n = fields.Length == 0 ? node.Clone()! : Json.Obj(node!.AsObject().Where(x => fields.Contains(x.Key)).Select(x => (x.Key, (object?)x.Value)).ToArray());
            if (length + n.Text().Length > budget)
                break;
            length += n.Text().Length;
            page.Add(n);
        }
        result["nodes"] = page;
        result["total"] = nodes.Count;
        result["offset"] = offset;
        result["nextOffset"] = offset + page.Count < nodes.Count ? offset + page.Count : null;
        result["responseTruncated"] = offset + page.Count < nodes.Count;
        result["view"] = view;
        if (page.Count == 0 && offset < nodes.Count)
            result["hint"] = "Node exceeds budget; select fields, increase maxChars, or export";
        return result;
    }
    private async Task<(CdpConnection C, Frame F, JsonNode P)> Location(JsonNode p, JsonNode info)
    {
        if (p.S("ref").Length > 0)
        {
            var active = await Connection(info);
            var s = Stored(p, info);
            var parts = p.S("ref").Split(':', 2);
            if (parts.Length != 2 || !int.TryParse(parts[0].TrimStart('f'), out var index))
                throw new AutomationException("element_not_found", "Invalid frame ref");
            var f = s.Frames.FirstOrDefault(f => f.Index == index) ?? throw new AutomationException("frame_unavailable", "Missing frame");
            var q = p.Clone()!;
            q["ref"] = parts[1];
            return (active, f, q);
        }
        var (c, fs, _) = await Frames(p, info);
        var frame = p.S("frame").Length == 0 ? fs.FirstOrDefault(f => f.Index == 0) : fs.FirstOrDefault(f => f.Id == p.S("frame"));
        return (c, frame ?? throw new AutomationException("frame_unavailable", "Unreadable frame"), p);
    }
    private static JsonNode Diff(JsonNode before, JsonNode after)
    {
        var fields = new[] { "frameId", "tag", "role", "name", "text", "visible", "disabled", "checked", "expanded", "value" };
        JsonNode Filter(JsonNode? n) => Json.Obj(n!.AsObject().Where(x => fields.Contains(x.Key)).Select(x => (x.Key, (object?)x.Value)).ToArray());
        var a = before["nodes"].A().Select(Filter).ToArray();
        var b = after["nodes"].A().Select(Filter).ToArray();
        var changes = new JsonArray();
        var total = 0;
        for (var i = 0; i < Math.Max(a.Length, b.Length); i++)
        {
            var x = i < a.Length ? a[i] : null;
            var y = i < b.Length ? b[i] : null;
            if (!JsonNode.DeepEquals(x, y))
            {
                total++;
                if (changes.Count < 30)
                    changes.Add(Json.Obj(("kind", x is null ? "added" : y is null ? "removed" : "changed"), ("before", x), ("after", y)));
            }
        }
        return Json.Obj(("beforeSnapshot", before["snapshot"]), ("afterSnapshot", after["snapshot"]), ("urlChanged", !JsonNode.DeepEquals(before["url"], after["url"])), ("url", after["url"]), ("changes", changes), ("totalChanges", total), ("truncated", total > changes.Count), ("comparison", "ordered_structure"), ("causality", "observed_after_action_not_proven"));
    }
    private async Task<bool> Check(JsonNode p, JsonNode info)
    {
        if (p.S("urlContains").Length > 0)
            return (await Tab(p, info)).S("url").Contains(p.S("urlContains"));
        var (c, f, q) = await Location(p, info);
        return (await Call(c, f, "condition", q)).B("matched");
    }
    private async Task<JsonNode> Action(string op, JsonNode p, JsonNode info)
    {
        var (c, f, q) = await Location(p, info);
        if (op == "page.evaluate")
            return Json.Obj(("value", await c.Evaluate(p.S("expression"), f.Session, f.Context)), ("mayModifyPage", true));
        if (op == "page.scroll")
            return Json.Obj(("value", await c.Evaluate($"scrollBy({{left:{p.I("x")},top:{(p["y"] is null ? 600 : p.I("y"))},behavior:'instant'}}); ({{x:scrollX,y:scrollY}})", f.Session, f.Context)));
        if (op == "page.select")
        {
            var v = q.Clone()!;
            v["action"] = "select";
            return await Call(c, f, "action", v);
        }
        if (op == "page.key")
        {
            if (new[] { "ref", "selector", "role", "name" }.Any(k => q.S(k).Length > 0))
            {
                var target = q.Clone()!;
                target["focus"] = true;
                await Call(c, f, "prepare", target);
            }
            var key = p.S("key");
            var keys = new Dictionary<string, (string, int)> { { "Enter", ("\r", 13) }, { "Tab", ("", 9) }, { "Escape", ("", 27) }, { "Backspace", ("", 8) }, { "ArrowDown", ("", 40) }, { "ArrowUp", ("", 38) }, { "ArrowLeft", ("", 37) }, { "ArrowRight", ("", 39) }, { "Space", (" ", 32) } };
            if (!keys.TryGetValue(key, out var code))
                throw new AutomationException("invalid_key", "Supported: Enter, Tab, Escape, Backspace, Arrow*, Space");
            await c.Send("Input.dispatchKeyEvent", Json.Obj(("type", "keyDown"), ("key", key), ("text", code.Item1), ("windowsVirtualKeyCode", code.Item2)), f.Session);
            await c.Send("Input.dispatchKeyEvent", Json.Obj(("type", "keyUp"), ("key", key), ("windowsVirtualKeyCode", code.Item2)), f.Session);
            return Json.Obj(("performed", true));
        }
        if (op == "page.upload")
        {
            var detail = await Call(c, f, "resolve", q);
            if (detail.S("inputType") != "file")
                throw new AutomationException("invalid_element", "Upload requires file input");
            var files = p["files"].A().Select(n => n.S()).ToArray();
            if (files.Length == 0 || files.Any(path => !Path.IsPathFullyQualified(path) || !File.Exists(path)))
                throw new AutomationException("file_not_found", "Provide existing absolute files");
            var obj = await c.Send("Runtime.evaluate", Json.Obj(("expression", $"globalThis.__isolator_page_agent_v1.element({q.Text()})"), ("contextId", f.Context)), f.Session);
            await c.Send("DOM.setFileInputFiles", Json.Obj(("files", files), ("objectId", obj["result"]?["objectId"])), f.Session);
            return Json.Obj(("performed", true));
        }
        var prep = q.Clone()!;
        prep["focus"] = op == "page.fill";
        prep["editable"] = op == "page.fill";
        var point = await Call(c, f, "prepare", prep);
        var element = await c.Send("Runtime.evaluate", Json.Obj(("expression", $"globalThis.__isolator_page_agent_v1.element({q.Text()})"), ("contextId", f.Context)), f.Session);
        var quads = await c.Send("DOM.getContentQuads", Json.Obj(("objectId", element["result"]?["objectId"])), f.Session);
        var quad = quads["quads"].A().FirstOrDefault()?.AsArray();
        if (quad?.Count != 8)
            throw new AutomationException("element_not_visible", "No element quad");
        var x = (quad[0].I() + quad[2].I() + quad[4].I() + quad[6].I()) / 4;
        var y = (quad[1].I() + quad[3].I() + quad[5].I() + quad[7].I()) / 4;
        if (op == "page.fill")
        {
            var clear = q.Clone()!;
            clear["action"] = "clear";
            await Call(c, f, "action", clear);
            await c.Send("Input.insertText", Json.Obj(("text", p["value"])), f.Session);
            await Call(c, f, "verifyFill", q);
        }
        else
        {
            if (op == "page.check")
            {
                if (point.S("inputType") is not ("checkbox" or "radio"))
                    throw new AutomationException("invalid_element", "Expected checkbox or radio");
                if (point.S("inputType") == "radio" && point.B("checked") && !p.B("checked"))
                    throw new AutomationException("unsupported_state", "Select another radio in group; clicking cannot uncheck radio");
                if (point.B("checked") == p.B("checked"))
                    return Json.Obj(("performed", false), ("alreadySatisfied", true));
            }
            await c.Send("Input.dispatchMouseEvent", Json.Obj(("type", "mouseMoved"), ("x", x), ("y", y)), f.Session);
            if (op != "page.hover")
                foreach (var type in new[] { "mousePressed", "mouseReleased" })
                    await c.Send("Input.dispatchMouseEvent", Json.Obj(("type", type), ("x", x), ("y", y), ("button", "left"), ("clickCount", 1)), f.Session);
        }
        return Json.Obj(("performed", true), ("actionDispatched", true));
    }
    public async Task<JsonNode> Execute(string op, JsonNode p, JsonNode info)
    {
        Prune();
        if (op == "page.list")
        {
            var tabs = (await Http("json/list", info.I("port"))).A().Where(t => t.S("type") == "page").ToArray();
            var offset = Math.Clamp(p.I("offset"), 0, tabs.Length);
            var limit = Math.Clamp(p.I("limit") == 0 ? 40 : p.I("limit"), 1, 500);
            var selected = tabs.Skip(offset).Take(limit).ToArray();
            return Json.Obj(("tabs", Json.Arr(selected.Select(t => Json.Obj(("id", t?["id"]), ("url", t?["url"]), ("title", t?["title"]))))), ("generation", info["generation"]), ("total", tabs.Length), ("offset", offset), ("nextOffset", offset + selected.Length < tabs.Length ? (object)(offset + selected.Length) : null));
        }
        var c = await Connection(info);
        void ValidateUrl()
        {
            if (!Uri.TryCreate(p.S("url"), UriKind.Absolute, out var u) || (u.Scheme is not ("http" or "https") || string.IsNullOrEmpty(u.Host)))
                throw new AutomationException("invalid_url", "Only absolute http/https URLs accepted");
        }
        if (op == "page.open")
        {
            ValidateUrl();
            var r = await c.Send("Target.createTarget", Json.Obj(("url", p["url"]), ("background", true)));
            return Json.Obj(("tab", r["targetId"]), ("generation", info["generation"]));
        }
        if (op is "watch.get" or "watch.cancel")
        {
            if (!_watches.TryGetValue(p.S("watch"), out var w) || w.Info.S("generation") != info.S("generation"))
                throw new AutomationException("watch_expired", "Watch unavailable for instance");
            if (op == "watch.cancel" && w.State == "running")
            {
                lock (w.Sync)
                {
                    w.State = "cancelled";
                    w.Reason = "cancelled";
                    w.Cancel.Cancel();
                    CompactWatch(w);
                }
                Prune();
            }
            return WatchResult(w);
        }
        await Tab(p, info);
        if (op is "page.snapshot" or "page.expand" or "page.search" or "page.text")
        {
            var q = p.Clone()!;
            if (op == "page.text")
                q["view"] = "text";
            var raw = op == "page.snapshot" || p.S("snapshot").Length == 0 ? await Capture(p, info) : Stored(p, info).Data;
            return Project(raw, q);
        }
        if (op == "page.inspect")
        {
            if (p.S("ref").Length > 0 && !p.B("live"))
                return Stored(p, info).Data["nodes"].A().FirstOrDefault(n => n.S("ref") == p.S("ref"))?.Clone() ?? throw new AutomationException("element_not_found", "Unknown ref");
            var (conn, f, q) = await Location(p, info);
            return await Call(conn, f, "inspect", q);
        }
        if (op == "page.capture")
        {
            var raw = (await Capture(p, info)).Clone()!;
            var (conn, fs, gaps) = await Frames(p, info);
            var documents = new JsonArray();
            var remaining = Math.Clamp(p.I("maxCaptureBytes") == 0 ? 33554432 : p.I("maxCaptureBytes"), 1024, 33554432);
            foreach (var f in fs)
            {
                if (remaining <= 1024)
                {
                    gaps.Add(Json.Obj(("frame", f.Id), ("reason", "raw_capture_limit")));
                    continue;
                }
                try
                {
                    var data = await conn.Send("DOMSnapshot.captureSnapshot", Json.Obj(("computedStyles", p["styles"] ?? new JsonArray()), ("includeDOMRects", true)), f.Session);
                    var document = Json.Obj(("frame", f.Id), ("data", data), ("accessibility", await conn.Send("Accessibility.getFullAXTree", Json.Obj(("frameId", f.Id)), f.Session)));
                    var bytes = Encoding.UTF8.GetByteCount(document.Text());
                    if (bytes > remaining)
                        gaps.Add(Json.Obj(("frame", f.Id), ("reason", "raw_capture_limit")));
                    else
                    {
                        documents.Add(document);
                        remaining -= bytes;
                    }
                }
                catch (Exception e) { gaps.Add(Json.Obj(("frame", f.Id), ("reason", e.Message))); }
            }
            raw["rawDocuments"] = documents;
            raw["rawGaps"] = gaps;
            raw["captureComplete"] = raw.B("captureComplete") && gaps.Count == 0;
            return Artifact(Encoding.UTF8.GetBytes(raw.Text()), p, Json.Obj(("snapshot", raw["snapshot"]), ("captureComplete", raw["captureComplete"]), ("gaps", gaps)));
        }
        if (op == "page.screenshot")
            return await Screenshot(p, info);
        if (op is "watch.start" or "page.wait")
        {
            var w = await StartWatch(p, info);
            if (op == "page.wait")
                while (w.State == "running")
                    await Task.Delay(100);
            return WatchResult(w);
        }
        var key = info.S("generation") + ":" + p.S("tab");
        if (!_busy.TryAdd(key, true))
            throw new AutomationException("page_busy", "Another operation changing this tab");
        try
        {
            if (op == "page.close")
            {
                _sessions.TryRemove(key, out _);
                return await c.Send("Target.closeTarget", Json.Obj(("targetId", p["tab"])));
            }
            if (op == "page.navigate")
            {
                ValidateUrl();
                var navigationWatch = p.B("observe") ? await StartWatch(p, info) : null;
                var (_, fs, _) = await Frames(p, info);
                var navigationResult = await c.Send("Page.navigate", Json.Obj(("url", p["url"])), fs[0].Session);
                if (navigationWatch is not null)
                {
                    while (navigationWatch.State == "running")
                        await Task.Delay(100);
                    navigationResult["observation"] = WatchResult(navigationWatch);
                }
                return navigationResult;
            }
            if (op == "diagnostics.get")
            {
                var (_, fs, _) = await Frames(p, info);
                return Json.Obj(("events", Json.Arr(c.EventsSince(0).Where(e => fs.Any(f => f.Session == e.S("sessionId")) && (e.S("method").StartsWith("Network.") || e.S("method") is "Runtime.consoleAPICalled" or "Runtime.exceptionThrown")).Select(SafeEvent).TakeLast(100))), ("scope", "events_observed_after_target_subscription"), ("requestBodiesIncluded", false));
            }
            var watch = p.B("observe") ? await StartWatch(p, info) : null;
            JsonNode result;
            try
            {
                result = await Action(op, p, info);
            }
            catch { if (watch is not null) { watch.Cancel.Cancel(); watch.State = "failed"; watch.Reason = "action_failed"; } throw; }
            if (watch is not null)
            {
                while (watch.State == "running")
                    await Task.Delay(100);
                result["observation"] = WatchResult(watch);
            }
            return result;
        }
        finally { _busy.TryRemove(key, out _); }
    }
    private async Task<Watch> StartWatch(JsonNode p, JsonNode info)
    {
        await _watchAdmission.WaitAsync();
        try
        {
            if (_watches.Values.Count(w => w.State == "running") >= 8)
                throw new AutomationException("resource_limit", "At most eight watches");
            var before = await Capture(p, info);
            var (c, fs, _) = await Frames(p, info);
            var seconds = Math.Clamp(p.I("timeout") == 0 ? p.B("observe") ? 5 : 30 : p.I("timeout"), 1, 300);
            var w = new Watch("w-" + Guid.NewGuid(), p, info, before, seconds, c.Cursor);
            foreach (var f in fs)
                try
                {
                    await Call(c, f, "watchStart", Json.Obj(("watch", w.Id), ("durationMs", seconds * 1000)));
                }
                catch { w.Dropped++; }
            _watches[w.Id] = w;
            _ = RunWatch(w, c, fs);
            return w;
        }
        finally { _watchAdmission.Release(); }
    }
    private async Task RunWatch(Watch w, CdpConnection c, Frame[] frames)
    {
        var lastChange = DateTimeOffset.UtcNow;
        var before = w.Before;
        var parameters = w.Params;
        var last = before;
        try
        {
            while (!w.Cancel.IsCancellationRequested && w.State == "running")
            {
                await Task.Delay(250, w.Cancel.Token);
                var events = new List<JsonNode>();
                foreach (var f in frames)
                    try
                    {
                        var poll = await Call(c, f, "watchPoll", Json.Obj(("watch", w.Id)));
                        events.AddRange(poll["events"].A().Select(e => e.Clone()!));
                        if (poll.B("dropped"))
                            events.Add(Json.Obj(("kind", "event_limit")));
                    }
                    catch { }
                var observed = c.EventsSince(w.Cursor);
                if (observed.Length > 0 && observed[0].I("sequence") > w.Cursor + 1)
                    w.Dropped += observed[0].I("sequence") - w.Cursor - 1;
                if (observed.Length > 0)
                    w.Cursor = observed[^1].I("sequence");
                events.AddRange(observed.Where(e => frames.Any(f => f.Session == e.S("sessionId")) || (e.S("method") == "Target.targetCreated" && e["params"]?["targetInfo"].S("openerId") == parameters.S("tab"))).Select(SafeEvent));
                var previous = w.Latest.S("snapshot");
                var latest = await Capture(parameters, w.Info);
                if (previous != before.S("snapshot") && _snapshots.TryRemove(previous, out var stale))
                    foreach (var frame in stale.Frames)
                        try
                        {
                            await Call(c, frame, "forget", Json.Obj(("snapshot", previous)));
                        }
                        catch { }
                if (Diff(last, latest).I("totalChanges") > 0 || !JsonNode.DeepEquals(last["url"], latest["url"]))
                    lastChange = DateTimeOffset.UtcNow;
                last = latest;
                var condition = parameters["until"] ?? parameters;
                var q = parameters["until"] is null ? parameters.Clone()! : Json.Obj(parameters.AsObject().Where(x => new[] { "profile", "tab", "frame", "generation" }.Contains(x.Key)).Select(x => (x.Key, (object?)x.Value)).ToArray());
                foreach (var field in condition.AsObject())
                    q[field.Key] = field.Value.Clone();
                var has = new[] { "selector", "ref", "role", "name", "urlContains" }.Any(k => condition.S(k).Length > 0);
                var matched = has && (!parameters.B("observe") || parameters["until"] is not null) && await Check(q, w.Info);
                lock (w.Sync)
                {
                    if (w.State != "running")
                        break;
                    w.Latest = latest;
                    w.Events.AddRange(events);
                    if (w.Events.Count > 200)
                    {
                        w.Dropped += w.Events.Count - 200;
                        w.Events = w.Events.TakeLast(200).ToList();
                    }
                    var eventBytes = w.Events.Sum(e => Encoding.UTF8.GetByteCount(e.Text()));
                    while (eventBytes > 2 * 1024 * 1024 && w.Events.Count > 0)
                    {
                        eventBytes -= Encoding.UTF8.GetByteCount(w.Events[0].Text());
                        w.Events.RemoveAt(0);
                        w.Dropped++;
                    }
                    if (matched)
                    {
                        w.Matched = true;
                        w.State = "completed";
                        w.Reason = "condition_met";
                    }
                    else if (parameters.B("observe") && (!has || parameters["until"] is null) && DateTimeOffset.UtcNow - w.Start > TimeSpan.FromSeconds(.75) && DateTimeOffset.UtcNow - lastChange > TimeSpan.FromSeconds(.5))
                    {
                        w.State = "completed";
                        w.Reason = "quiet_window_business_completion_unverified";
                    }
                    if (DateTimeOffset.UtcNow >= w.Deadline && w.State == "running")
                    {
                        w.State = "completed";
                        w.Reason = "timeout";
                    }
                    CompactWatch(w);
                }
                Prune();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { lock (w.Sync) { if (w.State == "running") { w.State = "failed"; w.Reason = e.Message; CompactWatch(w); } } }
        finally { before = new JsonObject(); last = new JsonObject(); parameters = new JsonObject(); foreach (var f in frames) try { await Call(c, f, "watchStop", Json.Obj(("watch", w.Id))); } catch { } }
    }
    private static void CompactWatch(Watch w)
    {
        if (w.State == "running" || w.FinalResult is not null)
            return;
        var result = WatchResult(w);
        result["historyCompacted"] = true;
        result["historyTruncated"] = false;
        result["reason"] = result.S("reason")[..Math.Min(1000, result.S("reason").Length)];
        var diff = result["diff"]!;
        diff["url"] = diff.S("url")[..Math.Min(2048, diff.S("url").Length)];
        while (Encoding.UTF8.GetByteCount(result.Text()) > 256 * 1024)
        {
            result["historyTruncated"] = true;
            if (result["events"]!.AsArray() is { Count: > 0 } events)
            {
                events.RemoveAt(0);
                result["droppedEvents"] = result.I("droppedEvents") + 1;
            }
            else if (diff["changes"]!.AsArray() is { Count: > 0 } changes)
            {
                changes.RemoveAt(changes.Count - 1);
                diff["truncated"] = true;
            }
            else
                break;
        }
        w.FinalResult = result;
        w.HistoryBytes = Encoding.UTF8.GetByteCount(result.Text());
        w.Before = new JsonObject();
        w.Latest = new JsonObject();
        w.Params = new JsonObject();
        w.Events = [];
    }
    private static JsonNode WatchResult(Watch w)
    {
        lock (w.Sync)
        {
            if (w.FinalResult is not null)
                return w.FinalResult.Clone()!;
            return Json.Obj(("watch", w.Id), ("state", w.State), ("reason", w.Reason), ("conditionMet", w.Matched), ("diff", Diff(w.Before, w.Latest)), ("events", Json.Arr(w.Events)), ("afterSnapshotTemporary", w.State == "running"), ("eventLimit", 200), ("droppedEvents", w.Dropped), ("businessCompletionVerified", w.Matched), ("coverage", Json.Obj(("dom", "polling plus mutations in roots present at subscription"), ("network", "after_subscription; bodies_and_headers_excluded"), ("consistency", "best_effort"))));
        }
    }
    private static JsonNode SafeEvent(JsonNode e)
    {
        var p = e["params"];
        var m = e.S("method");
        var o = Json.Obj(("method", m), ("observedAt", e["observedAt"]), ("sequence", e["sequence"]), ("sessionId", e["sessionId"]));
        if (m == "Target.targetCreated")
        {
            o["target"] = p?["targetInfo"]?["targetId"].Clone();
            o["opener"] = p?["targetInfo"]?["openerId"].Clone();
            o["url"] = p?["targetInfo"]?["url"].Clone();
            o["title"] = p?["targetInfo"]?["title"].Clone();
        }
        else if (m.StartsWith("Network."))
        {
            o["requestId"] = p?["requestId"].Clone();
            o["url"] = (p?["request"]?["url"] ?? p?["response"]?["url"]).Clone();
            o["status"] = p?["response"]?["status"].Clone();
            o["errorText"] = p?["errorText"].Clone();
        }
        else if (m == "Runtime.consoleAPICalled")
        {
            o["type"] = p?["type"].Clone();
            o["args"] = Json.Arr(p?["args"].A().Select(a => Json.Obj(("type", a?["type"]), ("value", a?["value"]), ("description", a?["description"]))) ?? []);
        }
        else if (m == "Runtime.exceptionThrown")
        {
            o["text"] = p?["exceptionDetails"]?["text"].Clone();
            o["description"] = p?["exceptionDetails"]?["exception"]?["description"].Clone();
        }
        return o;
    }
    public static JsonNode Artifact(byte[] data, JsonNode p, JsonNode metadata)
    {
        var path = p.S("output");
        if (!Path.IsPathFullyQualified(path))
            throw new AutomationException("output_required", "Provide absolute output file path");
        if (File.Exists(path) && !p.B("overwrite"))
            throw new AutomationException("output_exists", "Choose new path or explicit overwrite");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid() + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, data);
            File.Move(temporary, path, p.B("overwrite"));
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        var result = metadata.Clone()!;
        result["path"] = path;
        result["bytes"] = data.Length;
        result["delivery"] = "file_only";
        return result;
    }
    private async Task<JsonNode> Screenshot(JsonNode p, JsonNode info)
    {
        var (c, fs, _) = await Frames(p, info);
        var f = fs.First(x => x.Index == 0);
        var metrics = await c.Send("Page.getLayoutMetrics", session: f.Session);
        var full = p.B("fullPage");
        var size = metrics[full ? "cssContentSize" : "cssVisualViewport"]!;
        var width = size.I(full ? "width" : "clientWidth");
        var height = size.I(full ? "height" : "clientHeight");
        var x = full ? 0 : size.I("pageX");
        var y = full ? 0 : size.I("pageY");
        if (new[] { "ref", "selector", "role", "name" }.Any(k => p.S(k).Length > 0))
        {
            var (_, target, q) = await Location(p, info);
            var obj = await c.Send("Runtime.evaluate", Json.Obj(("expression", $"globalThis.__isolator_page_agent_v1.element({q.Text()})"), ("contextId", target.Context)), target.Session);
            var r = await c.Send("DOM.getBoxModel", Json.Obj(("objectId", obj["result"]?["objectId"])), target.Session);
            var points = r["model"]?["border"].A().Select(n => (double)n.I()).ToArray() ?? [];
            if (points.Length != 8)
                throw new AutomationException("element_not_visible", "No element screenshot bounds");
            var current = fs.FirstOrDefault(candidate => candidate.Session == target.Session) ?? target;
            var visited = new HashSet<string>();
            while (current.Session != f.Session)
            {
                if (!visited.Add(current.Id))
                    throw new AutomationException("frame_unavailable", "Coordinate cycle");
                var mapped = false;
                foreach (var parent in fs.Where(parent => parent.Session != current.Session))
                {
                    JsonNode owner, model;
                    try
                    {
                        owner = await c.Send("DOM.getFrameOwner", Json.Obj(("frameId", current.Id)), parent.Session);
                        model = await c.Send("DOM.getBoxModel", Json.Obj(("backendNodeId", owner["backendNodeId"])), parent.Session);
                    }
                    catch { continue; }
                    var border = model["model"]?["content"].A().Select(n => (double)n.I()).ToArray() ?? [];
                    var meta = await Call(c, current, "meta", new JsonObject());
                    var vw = Math.Max(1, meta["viewport"].I("width"));
                    var vh = Math.Max(1, meta["viewport"].I("height"));
                    if (border.Length != 8)
                        continue;
                    for (var i = 0; i < 8; i += 2)
                    {
                        var u = points[i] / vw;
                        var v = points[i + 1] / vh;
                        points[i] = border[0] + u * (border[2] - border[0]) + v * (border[6] - border[0]);
                        points[i + 1] = border[1] + u * (border[3] - border[1]) + v * (border[7] - border[1]);
                    }
                    current = fs.FirstOrDefault(candidate => candidate.Session == parent.Session) ?? parent;
                    mapped = true;
                    break;
                }
                if (!mapped)
                    throw new AutomationException("frame_unavailable", "Could not map element to root viewport");
            }
            var xs = Enumerable.Range(0, 4).Select(i => points[i * 2]).ToArray();
            var ys = Enumerable.Range(0, 4).Select(i => points[i * 2 + 1]).ToArray();
            x = (int)xs.Min() + metrics["cssVisualViewport"].I("pageX");
            y = (int)ys.Min() + metrics["cssVisualViewport"].I("pageY");
            width = (int)(xs.Max() - xs.Min());
            height = (int)(ys.Max() - ys.Min());
        }
        if (width <= 0 || height <= 0)
            throw new AutomationException("invalid_viewport", "No screenshot area");
        var max = Math.Clamp(p.I("maxSide") == 0 ? 1600 : p.I("maxSide"), 320, 4096);
        async Task<JsonNode> Tile(int top, int h, JsonNode q)
        {
            var scale = Math.Min(1, (double)max / Math.Max(width, h));
            var clip = Json.Obj(("x", x), ("y", top), ("width", width), ("height", h), ("scale", scale));
            var r = await c.Send("Page.captureScreenshot", Json.Obj(("format", "png"), ("clip", clip), ("captureBeyondViewport", full)), f.Session);
            var data = Convert.FromBase64String(r.S("data"));
            if (data.Length > 2097152)
                throw new AutomationException("image_too_large", "Image exceeds 2 MiB; reduce maxSide");
            return Artifact(data, q, Json.Obj(("y", top), ("width", (int)(width * scale)), ("height", (int)(h * scale)), ("visionRequiredForInterpretation", true), ("notice", AutomationBroker.Capabilities["notice"]), ("loadedContentOnly", true)));
        }
        if (!full || height <= 2400)
            return await Tile(y, height, p);
        var count = (height + 2399) / 2400;
        if (count > 32)
            throw new AutomationException("image_too_large", "Full-page export exceeds 32 tiles");
        var output = p.S("output");
        if (!Path.IsPathFullyQualified(output))
            throw new AutomationException("output_required", "Provide absolute manifest path");
        var dir = Path.Combine(Path.GetDirectoryName(output)!, Path.GetFileNameWithoutExtension(output) + "-tiles");
        if (Directory.Exists(dir))
            throw new AutomationException("output_exists", "Tile directory exists; choose new path");
        Directory.CreateDirectory(dir);
        var tiles = new JsonArray();
        try
        {
            for (var i = 0; i < count; i++)
            {
                var q = p.Clone()!;
                q["output"] = Path.Combine(dir, $"tile-{i + 1}.png");
                tiles.Add(await Tile(y + i * 2400, Math.Min(2400, height - i * 2400), q));
            }
            var manifest = Json.Obj(("tiles", tiles), ("fullWidth", width), ("fullHeight", height), ("consistency", "best_effort"), ("loadedContentOnly", true), ("visionRequiredForInterpretation", true), ("notice", AutomationBroker.Capabilities["notice"]));
            return Artifact(Encoding.UTF8.GetBytes(manifest.Text()), p, Json.Obj(("tileCount", count), ("tiles", tiles), ("notice", AutomationBroker.Capabilities["notice"]), ("visionRequiredForInterpretation", true)));
        }
        catch { Directory.Delete(dir, true); throw; }
    }
    public async Task<JsonNode> Endpoint(JsonNode info)
    {
        var v = await Http("json/version", info.I("port"));
        if (!Uri.TryCreate(v.S("webSocketDebuggerUrl"), UriKind.Absolute, out var u) || u.Scheme != "ws" || u.Port != info.I("port") || u.Host is not ("127.0.0.1" or "localhost" or "[::1]"))
            throw new AutomationException("invalid_endpoint", "Local endpoint did not verify");
        var result = info.Clone()!;
        result["cdpReady"] = true;
        result["browserVersion"] = v["Browser"].Clone();
        result["webSocketDebuggerUrl"] = v["webSocketDebuggerUrl"].Clone();
        return result;
    }
    public async Task Invalidate(string profile, string reason = "browser_instance_changed")
    {
        if (!_profileGenerations.TryRemove(profile, out var generation))
            return;
        if (_connections.TryRemove(generation, out var c))
            await c.DisposeAsync();
        foreach (var key in _sessions.Keys.Where(k => k.StartsWith(generation + ":")))
            _sessions.TryRemove(key, out _);
        foreach (var key in _snapshots.Where(e => e.Value.Generation == generation).Select(e => e.Key))
            _snapshots.TryRemove(key, out _);
        foreach (var w in _watches.Values.Where(w => w.Info.S("generation") == generation && w.State == "running"))
        {
            lock (w.Sync)
            {
                w.Cancel.Cancel();
                w.State = "failed";
                w.Reason = reason;
                CompactWatch(w);
            }
        }
    }
    public async ValueTask DisposeAsync()
    {
        foreach (var w in _watches.Values)
            w.Cancel.Cancel();
        foreach (var c in _connections.Values)
            await c.DisposeAsync();
        _http.Dispose();
    }
}
