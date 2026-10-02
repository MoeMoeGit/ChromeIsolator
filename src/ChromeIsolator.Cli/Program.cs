using System.Diagnostics;
using System.Text.Json.Nodes;
using ChromeIsolator.Automation;

internal static class Program
{
    private static readonly SemaphoreSlim OutputLock = new(1);
    private static async Task Output(JsonNode value)
    {
        await OutputLock.WaitAsync();
        try
        {
            await Console.Out.WriteLineAsync(value.Text());
            await Console.Out.FlushAsync();
        }
        finally { OutputLock.Release(); }
    }
    private static async Task<JsonNode> Request(string op, JsonNode p, string? id = null)
    {
        if (op == "system.capabilities")
            return Json.Obj(("ok", true), ("result", AutomationBroker.Capabilities));
        try
        {
            return await LocalTransport.Request(Json.Obj(("operation", op), ("params", p), ("id", string.IsNullOrEmpty(id) ? Guid.NewGuid().ToString() : id)));
        }
        catch (Exception e) { return Json.Failure(e); }
    }
    public static async Task<int> Main(string[] arguments)
    {
        Console.InputEncoding = System.Text.Encoding.UTF8;
        Console.OutputEncoding = new System.Text.UTF8Encoding(false);
        try
        {
            var args = arguments.ToList();
            if (args.Count == 0 || args.Contains("--help"))
            {
                Console.WriteLine("isolator <profile|page|watch> <operation> --profile p1 [--tab ID] [--params JSON]\nisolator request < JSON\nisolator mcp serve [--vision]\nisolator system capabilities\nApp must be running. --launch PATH starts ChromeIsolator.\nScreenshots return paths; interpretation needs a vision-capable model AND image-capable tools.");
                return 0;
            }
            var launch = args.IndexOf("--launch");
            if (launch >= 0)
            {
                if (launch + 1 >= args.Count)
                    throw new AutomationException("missing_parameter", "--launch application path");
                var path = args[launch + 1];
                args.RemoveRange(launch, 2);
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                await Task.Delay(1000);
            }
            if (args.SequenceEqual(new[] { "mcp", "serve" }) || args.SequenceEqual(new[] { "mcp", "serve", "--vision" }))
            {
                await Mcp(args.Contains("--vision"));
                return 0;
            }
            if (args.SequenceEqual(new[] { "request" }))
            {
                var line = await Console.In.ReadToEndAsync();
                if (line.Length > 1024 * 1024)
                    throw new AutomationException("message_too_large", "Request exceeds 1 MiB");
                var r = JsonNode.Parse(line)!;
                var reply = await Request(r.S("operation"), r["params"] ?? new JsonObject(), r.S("id"));
                await Output(reply);
                return reply.B("ok") ? 0 : 1;
            }
            if (args.Count < 2)
                throw new AutomationException("invalid_command", "Expected group and operation");
            var op = (args[0] == "profiles" ? "profile" : args[0]) + "." + args[1];
            JsonNode p = new JsonObject();
            for (var i = 2; i < args.Count; i++)
            {
                if (!args[i].StartsWith("--"))
                    throw new AutomationException("invalid_argument", args[i]);
                var bits = args[i][2..].Split('-');
                var key = bits[0] + string.Concat(bits.Skip(1).Select(b => char.ToUpperInvariant(b[0]) + b[1..]));
                if (i + 1 < args.Count && !args[i + 1].StartsWith("--"))
                {
                    var value = args[++i];
                    if (key == "params")
                        p = JsonNode.Parse(value)!;
                    else
                    {
                        var type = AutomationBroker.Capabilities["parameterSchema"]?["properties"]?[key].S("type");
                        p[key] = type == "integer" ? JsonValue.Create(int.Parse(value)) : type == "boolean" ? JsonValue.Create(bool.Parse(value)) : type is "array" or "object" ? JsonNode.Parse(value) : JsonValue.Create(value);
                    }
                }
                else
                    p[key] = true;
            }
            if (p.S("output").Length > 0)
                p["output"] = Path.GetFullPath(p.S("output"));
            var result = await Request(op, p, p.S("requestId"));
            await Output(result);
            return result.B("ok") ? 0 : 1;
        }
        catch (Exception e) { await Output(Json.Failure(e)); return 1; }
    }
    private static async Task Mcp(bool vision)
    {
        var jobs = new List<Task>();
        while (await Console.In.ReadLineAsync() is { } line)
        {
            jobs.RemoveAll(t => t.IsCompleted);
            if (jobs.Count >= 32)
                await Task.WhenAny(jobs);
            jobs.Add(HandleMcp(line, vision));
        }
        await Task.WhenAll(jobs);
    }
    private static async Task HandleMcp(string line, bool vision)
    {
        JsonNode? request = null;
        try
        {
            if (line.Length > 1024 * 1024)
                throw new AutomationException("message_too_large", "MCP message exceeds limit");
            request = JsonNode.Parse(line)!;
            if (request["id"] is null)
                return;
            var reply = Json.Obj(("jsonrpc", "2.0"), ("id", request["id"]));
            switch (request.S("method"))
            {
                case "initialize":
                    var supported = new[] { "2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05" };
                    var v = request["params"].S("protocolVersion");
                    reply["result"] = Json.Obj(("protocolVersion", supported.Contains(v) ? v : supported[0]), ("capabilities", Json.Obj(("tools", new JsonObject()))), ("serverInfo", Json.Obj(("name", "ChromeIsolator"), ("version", "1.0"))), ("instructions", AutomationBroker.Capabilities["notice"]));
                    break;
                case "ping":
                    reply["result"] = new JsonObject();
                    break;
                case "tools/list":
                    var tools = JsonNode.Parse(Json.Resource("mcp-tools.json"))!;
                    if (vision)
                        tools["tools"]!.AsArray().Add(JsonNode.Parse(Json.Resource("mcp-image-tool.json")));
                    reply["result"] = tools;
                    break;
                case "tools/call":
                    var name = request["params"].S("name");
                    var args = request["params"]?["arguments"] ?? new JsonObject();
                    if (name == "isolator_image")
                    {
                        try
                        {
                            if (!vision)
                                throw new AutomationException("vision_disabled", "Start MCP with --vision for a model/tool chain that supports images");
                            reply["result"] = await ImageDelivery.Read(args);
                        }
                        catch (Exception e) { reply["result"] = Json.Obj(("isError", true), ("content", new JsonArray(Json.Obj(("type", "text"), ("text", Json.Failure(e).Text()))))); }
                        break;
                    }
                    var catalog = JsonNode.Parse(Json.Resource("mcp-tools.json"))!;
                    var tool = catalog["tools"].A().FirstOrDefault(t => t.S("name") == name);
                    if (tool is null || !tool["inputSchema"]?["properties"]?["operation"]?["enum"].A().Any(n => n.S() == args.S("operation")) == true)
                    {
                        reply["error"] = Json.Obj(("code", -32602), ("message", "Unknown tool or operation"));
                        break;
                    }
                    var data = await Request(args.S("operation"), args["params"] ?? new JsonObject(), args["params"].S("requestId"));
                    if (args.S("operation") == "page.screenshot" && data.B("ok"))
                        ImageDelivery.Remember(data);
                    reply["result"] = Json.Obj(("content", new JsonArray(Json.Obj(("type", "text"), ("text", data.Text())))), ("structuredContent", data), ("isError", !data.B("ok")));
                    break;
                default:
                    reply["error"] = Json.Obj(("code", -32601), ("message", "Method not found"));
                    break;
            }
            await Output(reply);
        }
        catch (Exception e) { await Output(Json.Obj(("jsonrpc", "2.0"), ("id", request?["id"]), ("error", Json.Obj(("code", request is null ? -32700 : -32602), ("message", e.Message))))); }
    }
}
