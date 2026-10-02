using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using ChromeIsolator.Automation;
internal static class ImageDelivery
{
    private static readonly ConcurrentDictionary<string, bool> Paths = new();
    public static void Remember(JsonNode reply)
    {
        var r = reply["result"];
        if (r.S("path").EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            Paths[r.S("path")] = true;
        foreach (var tile in r?["tiles"].A() ?? [])
            if (tile.S("path").EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                Paths[tile.S("path")] = true;
        while (Paths.Count > 128)
            Paths.TryRemove(Paths.Keys.First(), out _);
    }
    public static async Task<JsonNode> Read(JsonNode p)
    {
        if (!p.B("vision"))
            throw new AutomationException("vision_required", "Confirm model and tool chain support image input");
        var path = p.S("path");
        if (!Paths.ContainsKey(path))
            throw new AutomationException("unknown_artifact", "Only screenshots generated in this MCP session");
        var size = new FileInfo(path).Length;
        if (size is <= 0 or > 2097152)
            throw new AutomationException("image_too_large", "PNG limit is 2 MiB");
        var bytes = await File.ReadAllBytesAsync(path);
        if (bytes.Length > 2097152 || !bytes.Take(8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
            throw new AutomationException("invalid_image", "Not a bounded PNG");
        return Json.Obj(("content", new JsonArray(Json.Obj(("type", "image"), ("mimeType", "image/png"), ("data", Convert.ToBase64String(bytes))))), ("isError", false));
    }
}
