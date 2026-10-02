using System.Text.Json.Nodes;
using System.Reflection;
using System.Collections.Concurrent;
namespace ChromeIsolator.Automation;

public sealed class AutomationException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
public static class Json
{
    private static readonly System.Text.Json.JsonSerializerOptions TextOptions = new(System.Text.Json.JsonSerializerOptions.Default)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    public static JsonNode? Clone(this JsonNode? n) => n?.DeepClone();
    public static string S(this JsonNode? n, string key = "") => (key.Length == 0 ? n : n?[key]) is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
    public static int I(this JsonNode? n, string key = "")
    {
        if ((key.Length == 0 ? n : n?[key]) is not JsonValue value)
            return 0;
        if (value.TryGetValue<int>(out var integer))
            return integer;
        return value.TryGetValue<double>(out var number) && number is > int.MinValue and < int.MaxValue ? (int)number : 0;
    }
    public static bool B(this JsonNode? n, string key = "") => (key.Length == 0 ? n : n?[key]) is JsonValue v && v.TryGetValue<bool>(out var b) && b;
    public static IEnumerable<JsonNode?> A(this JsonNode? n) => n is JsonArray a ? a : [];
    public static JsonObject Obj(params (string, object?)[] fields)
    {
        var o = new JsonObject();
        foreach (var (k, v) in fields)
            o[k] = v is JsonNode n ? n.Clone() : System.Text.Json.JsonSerializer.SerializeToNode(v);
        return o;
    }
    public static JsonArray Arr(IEnumerable<JsonNode?> items) => new(items.Select(n => n.Clone()).ToArray());
    public static string Text(this JsonNode? n) => n?.ToJsonString(TextOptions) ?? "null";
    public static string Resource(string name)
    {
        var assembly = typeof(Json).Assembly;
        using var stream = assembly.GetManifestResourceStream(assembly.GetName().Name + ".Resources." + name) ?? throw new InvalidOperationException(name);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
    public static JsonObject Failure(Exception e) => Obj(("ok", false), ("error", Obj(("code", e is AutomationException a ? a.Code : "operation_failed"), ("message", e.Message))));
}
public sealed class AutomationBroker(Func<string, JsonNode, Task<JsonNode>> profiles) : IAsyncDisposable
{
    public static JsonNode Capabilities => JsonNode.Parse(Json.Resource("protocol.json"))!;
    private readonly BrowserAutomation _browser = new();
    private readonly ConcurrentDictionary<string, (string Request, JsonNode Reply)> _completed = new();
    private readonly ConcurrentDictionary<string, bool> _inflight = new();
    private readonly ConcurrentQueue<string> _order = new();
    public async Task<JsonNode> Handle(JsonNode request)
    {
        var id = request.S("id");
        var op = request.S("operation");
        var p = request["params"] ?? new JsonObject();
        var identity = Json.Obj(("operation", op), ("params", p)).Text();
        if (id.Length > 0 && _completed.TryGetValue(id, out var old))
            return JsonNode.DeepEquals(JsonNode.Parse(old.Request), JsonNode.Parse(identity)) ? old.Reply.Clone()! : Json.Failure(new AutomationException("request_id_conflict", "Request ID was already used for different parameters"));
        if (id.Length > 0 && !_inflight.TryAdd(id, true))
            return Json.Failure(new AutomationException("request_in_progress", "Do not repeat a running action"));
        JsonNode reply;
        try
        {
            if (!Capabilities["operations"].A().Any(n => n.S() == op))
                throw new AutomationException("unknown_operation", op);
            if (p is not JsonObject)
                throw new AutomationException("invalid_params", "params must be an object");
            Validate(p);
            foreach (var f in Capabilities["required"]?[op].A() ?? [])
                if (p[f.S()] is null || p[f.S()].S().Length == 0 && f.S() != "value" && Capabilities["parameterSchema"]?["properties"]?[f.S()].S("type") == "string")
                    throw new AutomationException("missing_parameter", f.S());
            JsonNode data;
            if (op == "system.capabilities")
                data = Capabilities;
            else if (op.StartsWith("profile."))
            {
                var info = await profiles(op, p);
                if (op == "profile.stop")
                    await _browser.Invalidate(p.S("profile"));
                if (new[] { "profile.endpoint", "profile.doctor", "profile.start" }.Contains(op) && info.I("port") > 0)
                {
                    JsonNode? health = null;
                    var tries = op == "profile.start" ? 40 : 1;
                    for (var i = 0; i < tries; i++)
                    {
                        try
                        {
                            info = await _browser.Endpoint(info);
                            health = null;
                            break;
                        }
                        catch (Exception e) { health = Json.Failure(e)["error"].Clone(); if (i + 1 < tries) await Task.Delay(250); }
                    }
                    if (health is not null)
                    {
                        info["cdpReady"] = false;
                        info["readyForPageTools"] = false;
                        info["diagnostic"] = health;
                        if (op == "profile.endpoint")
                            throw new AutomationException("cdp_unavailable", health.S("message"));
                    }
                }
                data = info;
            }
            else
            {
                if (p.S("profile").Length == 0)
                    throw new AutomationException("profile_required", "Specify environment folder");
                var info = await profiles("profile.resolve", p);
                if (p.S("generation").Length > 0 && p.S("generation") != info.S("generation"))
                    throw new AutomationException("stale_session", "Browser instance changed");
                data = await _browser.Execute(op, p, info);
            }
            if (p.S("output").Length > 0 && op != "page.capture" && op != "page.screenshot")
                data = BrowserAutomation.Artifact(System.Text.Encoding.UTF8.GetBytes(data.Text()), p, Json.Obj(("operation", op)));
            reply = Json.Obj(("ok", true), ("result", op == "system.capabilities" ? data : Bound(data, p)), ("id", id), ("protocol", "isolator.local/1"));
        }
        catch (Exception e) { reply = Json.Failure(e); reply["id"] = id; }
        if (id.Length > 0)
        {
            _inflight.TryRemove(id, out _);
            _completed[id] = (identity, reply.Clone()!);
            _order.Enqueue(id);
            while (_order.Count > 128 && _order.TryDequeue(out var key))
                _completed.TryRemove(key, out _);
        }
        return reply;
    }
    private static void Validate(JsonNode p)
    {
        foreach (var field in p.AsObject())
        {
            var type = Capabilities["parameterSchema"]?["properties"]?[field.Key].S("type");
            var value = field.Value;
            var valid = type switch
            {
                "string" => value is JsonValue stringValue && stringValue.TryGetValue<string>(out _),
                "boolean" => value is JsonValue boolValue && boolValue.TryGetValue<bool>(out _),
                "integer" => value is JsonValue intValue && (intValue.TryGetValue<int>(out _) || (intValue.TryGetValue<double>(out var d) && double.IsFinite(d) && Math.Truncate(d) == d)),
                "object" => value is JsonObject,
                "array" => value is JsonArray values && values.All(n => n is JsonValue item && item.TryGetValue<string>(out _)),
                _ => false
            };
            if (!valid)
                throw new AutomationException("invalid_parameter", field.Key + " must be a declared " + type);
        }
        foreach (var q in new[] { p, p["until"] }.Where(n => n is not null))
        {
            var state = q.S("state");
            if (state.Length > 0 && !new[] { "visible", "hidden", "absent", "enabled", "text", "value", "checked" }.Contains(state))
                throw new AutomationException("invalid_state", state);
            if (state is "text" or "value" && q?[state] is null)
                throw new AutomationException("missing_parameter", state);
        }
        if (p["until"] is not null)
            Validate(p["until"]!);
    }
    private static JsonNode Bound(JsonNode data, JsonNode p)
    {
        var limit = Math.Clamp(p.I("maxChars") == 0 ? 6000 : p.I("maxChars"), 512, 100000);
        if (data.Text().Length <= limit)
            return data;
        var outNode = data.Clone()!;
        foreach (var key in new[] { "profiles", "tabs" })
        {
            if (outNode[key] is not JsonArray rows || outNode.Text().Length <= limit)
                continue;
            var original = rows.Count;
            outNode["responseTruncated"] = true;
            outNode["hint"] = "Continue with nextOffset, or increase maxChars";
            outNode["nextOffset"] = p.I("offset") + rows.Count;
            outNode["truncatedRows"] = 0;
            while (rows.Count > 0 && outNode.Text().Length > limit)
            {
                rows.RemoveAt(rows.Count - 1);
                outNode["nextOffset"] = p.I("offset") + rows.Count;
                outNode["truncatedRows"] = original - rows.Count;
            }
        }
        var omitted = new JsonArray();
        foreach (var key in new[] { "events", "changes", "outerHTML", "styles", "value", "attributes", "profiles", "tabs", "nodes" })
            if (outNode[key] is not null && outNode.Text().Length > limit)
            {
                outNode.AsObject().Remove(key);
                omitted.Add(key);
            }
        if (outNode["diff"] is not null && outNode.Text().Length > limit)
        {
            outNode["diff"]!["changes"] = new JsonArray();
            outNode["diff"]!["truncated"] = true;
            omitted.Add("diff.changes");
        }
        if (outNode["observation"] is not null && outNode.Text().Length > limit)
        {
            outNode["observation"]!["events"] = new JsonArray();
            outNode["observation"]!["diff"]!["changes"] = new JsonArray();
            outNode["observation"]!["diff"]!["truncated"] = true;
            omitted.Add("observation.details");
        }
        if (omitted.Count > 0)
        {
            outNode["responseTruncated"] = true;
            outNode["omittedFields"] = omitted;
            outNode["hint"] = "Use fields, a larger maxChars budget, or file export for full details";
        }
        if (outNode.Text().Length > limit)
        {
            var minimal = Json.Obj(("responseTruncated", true), ("omittedFieldCount", data.AsObject().Count), ("hint", "Increase maxChars or export to an output file"));
            foreach (var key in new[] { "snapshot", "tab", "watch", "generation", "path", "nextOffset", "state", "reason", "conditionMet", "businessCompletionVerified" })
                if (data[key] is not null && data[key].Text().Length < 150)
                    minimal[key] = data[key].Clone();
            if (data["observation"] is JsonObject observation)
            {
                var summary = new JsonObject();
                foreach (var key in new[] { "watch", "state", "reason", "conditionMet", "businessCompletionVerified" })
                    if (observation[key] is not null)
                        summary[key] = observation[key].Clone();
                minimal["observation"] = summary;
            }
            return minimal;
        }
        return outNode;
    }
    public ValueTask DisposeAsync() => _browser.DisposeAsync();
}
