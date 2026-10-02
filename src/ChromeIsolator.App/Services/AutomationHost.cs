using System.Text.Json.Nodes;
using System.Windows.Threading;
using ChromeIsolator.Automation;
using ChromeIsolator.ViewModels;
namespace ChromeIsolator.Services;

// A separate pipe leaves the existing single-instance and external URL messages untouched.
public sealed class AutomationHost : IAsyncDisposable
{
    private readonly AutomationBroker _broker;
    private readonly AutomationServer _server;
    public AutomationHost(Dispatcher dispatcher, MainViewModel model, ChromeManager chrome)
    {
        _broker = new AutomationBroker(async (operation, p) => await dispatcher.InvokeAsync(() => Profile(operation, p, model, chrome)).Task.Unwrap());
        _server = new AutomationServer(_broker.Handle);
    }
    public void Start() => _server.Start();
    public string? ListenerError => _server.ListenerError;
    private static JsonNode Info(ProfileViewModel profile, ChromeManager chrome)
    {
        var p = profile.Model;
        var info = Json.Obj(("profile", p.Folder), ("name", p.DisplayName), ("running", chrome.IsRunning(p)), ("starting", profile.IsStarting), ("stopping", profile.IsStopping), ("debugEnabled", p.EnableCollectorDebug || p.EnableEnvironmentVariation), ("collectorDebugEnabled", p.EnableCollectorDebug), ("variationEnabled", p.EnableEnvironmentVariation), ("browserReady", chrome.CurrentChrome is not null));
        if (chrome.AutomationGeneration(p) is { } generation)
        {
            info["generation"] = generation;
            info["pid"] = chrome.AutomationPid(p);
            if (chrome.DebugPort(p) is { } port)
            {
                info["port"] = port;
                info["endpoint"] = $"http://127.0.0.1:{port}";
            }
        }
        if (profile.Error is not null)
            info["lastError"] = profile.Error;
        return info;
    }
    private static async Task<JsonNode> Profile(string op, JsonNode p, MainViewModel model, ChromeManager chrome)
    {
        if (op == "profile.list")
        {
            var offset = Math.Clamp(p.I("offset"), 0, model.Profiles.Count);
            var limit = Math.Clamp(p.I("limit") == 0 ? 40 : p.I("limit"), 1, 500);
            var selected = model.Profiles.Skip(offset).Take(limit).ToArray();
            return Json.Obj(("profiles", Json.Arr(selected.Select(profile => Info(profile, chrome)))), ("total", model.Profiles.Count), ("offset", offset), ("nextOffset", offset + selected.Length < model.Profiles.Count ? (object)(offset + selected.Length) : null));
        }
        var profile = model.Profiles.FirstOrDefault(profile => profile.Model.Folder == p.S("profile")) ?? throw new AutomationException("profile_not_found", "Select folder returned by profile list");
        if (p.S("generation").Length > 0 && p.S("generation") != chrome.AutomationGeneration(profile.Model))
            throw new AutomationException("stale_session", "Browser instance changed");
        if (op == "profile.start")
        {
            if (chrome.CurrentChrome is null)
                throw new AutomationException("browser_not_ready", "Complete browser setup in app");
            if (profile.IsStopping)
                throw new AutomationException("profile_stopping", "Wait for stop to finish");
            model.StartProfile(profile);
            if (!chrome.IsRunning(profile.Model))
                throw new AutomationException("start_failed", profile.Error ?? "Browser did not start");
        }
        if (op == "profile.stop")
            await model.StopProfileAsync(profile);
        var info = Info(profile, chrome);
        if (op is "profile.resolve" or "profile.endpoint")
        {
            if (info.B("stopping"))
                throw new AutomationException("profile_stopping", "Wait for stop to finish");
            if (!info.B("running"))
                throw new AutomationException("profile_not_running", "Start environment in app or with profile start");
            if (info.I("port") == 0)
                throw new AutomationException("debug_disabled", "Enable collection/debug mode in app then restart; tool does not change modes");
        }
        if (op == "profile.doctor")
        {
            info["readyForPageTools"] = info.B("running") && info.I("port") > 0;
            info["configurationChanged"] = false;
        }
        return info;
    }
    public async ValueTask DisposeAsync()
    {
        await _server.DisposeAsync();
        await _broker.DisposeAsync();
    }
}
