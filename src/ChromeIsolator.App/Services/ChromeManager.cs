using System.Diagnostics;
using System.Net.Http;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using ChromeIsolator.Models;
using Microsoft.Win32;

namespace ChromeIsolator.Services;

public sealed class ChromeManager
{
    private readonly Func<bool> _isEdgeFallbackAllowed;
    private readonly Func<ChromeInfo?>? _browserResolver;
    private readonly object _syncRoot = new();
    private readonly Dictionary<string, Process> _processes = [];
    private readonly Dictionary<string,string> _automationGenerations = [];
    private readonly Dictionary<string, Task> _stopTasks = [];
    private readonly Dictionary<string, int> _debugPorts = [];
    private readonly Dictionary<string, FingerprintInjector> _fingerprintInjectors = [];
    private static readonly HttpClient CdpHttpClient = new()
    {
        Timeout = TimeSpan.FromSeconds(2)
    };

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    private const int SW_RESTORE = 9;

    public event Action<string>? ProfileExited;
    public event Action<string, string>? ProfileWarning;

    public ChromeManager(Func<bool>? isEdgeFallbackAllowed = null)
    {
        _isEdgeFallbackAllowed = isEdgeFallbackAllowed ?? (() => false);
    }

    internal ChromeManager(Func<ChromeInfo?> browserResolver) : this()
    {
        _browserResolver = browserResolver;
    }

    public ChromeInfo? CurrentChrome => _browserResolver is null
        ? ResolveBrowser(_isEdgeFallbackAllowed()) : _browserResolver();
    public ChromeInfo? InstalledChrome => ResolveChrome();
    public ChromeInfo? InstalledEdge => ResolveEdge();
    public bool HasRunningProfiles
    {
        get
        {
            lock (_syncRoot)
            {
                return _processes.Values.Any(process => !process.HasExited);
            }
        }
    }

    public bool IsRunning(Profile profile)
    {
        lock (_syncRoot)
        {
            return _stopTasks.ContainsKey(profile.Folder) ||
                    (_processes.TryGetValue(profile.Folder, out var process) && !process.HasExited);
        }
    }

    public int? DebugPort(Profile profile)
    {
        lock (_syncRoot)
        {
            return _debugPorts.TryGetValue(profile.Folder, out var port) ? port : null;
        }
    }

    public string? AutomationGeneration(Profile profile)
    {
        lock (_syncRoot) return _processes.TryGetValue(profile.Folder, out var process) && !process.HasExited
            ? _automationGenerations.GetValueOrDefault(profile.Folder) : null;
    }
    public int? AutomationPid(Profile profile)
    {
        lock (_syncRoot) return _processes.TryGetValue(profile.Folder, out var process) && !process.HasExited ? process.Id : null;
    }

    internal async Task<bool> ConfirmStartupAsync(Profile profile)
    {
        var generation = AutomationGeneration(profile);
        if (generation is null) return false;

        // Give immediate browser startup failures time to exit, even in basic mode.
        await Task.Delay(TimeSpan.FromMilliseconds(1500)).ConfigureAwait(false);
        lock (_syncRoot)
        {
            return !_stopTasks.ContainsKey(profile.Folder) && AutomationGeneration(profile) == generation;
        }
    }

    public void BringToFront(Profile profile)
    {
        Process? process;
        lock (_syncRoot)
        {
            _processes.TryGetValue(profile.Folder, out process);
        }

        if (process is null || process.HasExited) return;

        var handle = process.MainWindowHandle;
        if (handle == IntPtr.Zero) return;

        ShowWindow(handle, SW_RESTORE);
        SetForegroundWindow(handle);
    }

    public void Start(Profile profile, string? initialUrl = null)
    {
        var chromePath = CurrentChrome?.ExecutablePath
            ?? throw new InvalidOperationException(L10n.GetString("ChromeNotFound"));

        var profileDir = AppPaths.ProfileDir(profile.Folder);
        Directory.CreateDirectory(profileDir);

        lock (_syncRoot)
        {
            if (_stopTasks.ContainsKey(profile.Folder))
                throw new InvalidOperationException(L10n.GetString("StatusStopping"));

            if (_processes.TryGetValue(profile.Folder, out var existing))
            {
                if (!existing.HasExited)
                {
                    return;
                }

                _processes.Remove(profile.Folder);
                _debugPorts.Remove(profile.Folder);
                if (_fingerprintInjectors.Remove(profile.Folder, out var staleInjector))
                {
                    _ = staleInjector.DisposeAsync();
                }

                existing.Dispose();
            }

            var enableEnvironmentVariation = profile.EnableEnvironmentVariation;
            var enableCollectorDebug = profile.EnableCollectorDebug;
            var port = enableCollectorDebug
                ? PortAllocator.FindAvailablePort(41000 + Math.Clamp(profile.InstanceNumber, 1, 65536), reserved: _debugPorts.Values)
                : enableEnvironmentVariation
                    ? PortAllocator.FindAvailablePort(40000 + Math.Clamp(profile.InstanceNumber, 1, 65536), reserved: _debugPorts.Values)
                    : (int?)null;
            var runningCount = _processes.Count;
            var offsetX = 50 + runningCount * 30;
            var offsetY = 50 + runningCount * 30;
            var startInfo = new ProcessStartInfo
            {
                FileName = chromePath,
                UseShellExecute = false
            };
            startInfo.ArgumentList.Add($"--user-data-dir={profileDir}");
            startInfo.ArgumentList.Add("--no-first-run");
            if (port is not null)
            {
                startInfo.ArgumentList.Add("--remote-debugging-address=127.0.0.1");
                startInfo.ArgumentList.Add($"--remote-debugging-port={port.Value}");
            }
            startInfo.ArgumentList.Add($"--window-position={offsetX},{offsetY}");
            if (!string.IsNullOrWhiteSpace(initialUrl))
            {
                startInfo.ArgumentList.Add(initialUrl);
            }

            var process = new Process
            {
                StartInfo = startInfo,
                EnableRaisingEvents = true
            };
            process.Exited += (_, _) =>
            {
                FingerprintInjector? injector;
                Process? exitedProcess;
                lock (_syncRoot)
                {
                    // An old Exited event must never remove a replacement process.
                    if (!_processes.TryGetValue(profile.Folder, out var current) ||
                        !ReferenceEquals(current, process) || _stopTasks.ContainsKey(profile.Folder)) return;
                    _fingerprintInjectors.Remove(profile.Folder, out injector);
                    _processes.Remove(profile.Folder, out exitedProcess);
                    _debugPorts.Remove(profile.Folder);
                }

                if (injector is not null)
                {
                    _ = injector.DisposeAsync();
                }

                exitedProcess?.Dispose();

                ProfileExited?.Invoke(profile.Folder);
            };

            try
            {
                if (!process.Start())
                {
                    process.Dispose();
                    throw new InvalidOperationException(L10n.GetString("ChromeNotFound"));
                }
            }
            catch
            {
                process.Dispose();
                throw;
            }

            _processes[profile.Folder] = process;
            _automationGenerations[profile.Folder] = Guid.NewGuid().ToString();
            if (process.HasExited)
            {
                _processes.Remove(profile.Folder);
                process.Dispose();
                throw new InvalidOperationException(L10n.GetString("ChromeExitedImmediately"));
            }

            if (port is not null)
            {
                _debugPorts[profile.Folder] = port.Value;

                if (enableEnvironmentVariation)
                {
                    var injector = new FingerprintInjector(port.Value, profile.InstanceNumber);
                    injector.Failed += ex => ProfileWarning?.Invoke(
                        profile.Folder,
                        ex.Message);
                    _fingerprintInjectors[profile.Folder] = injector;

                    _ = injector.StartAsync();
                }
            }
        }
    }

    public async Task OpenUrlAsync(Profile profile, string url)
    {
        var chromePath = CurrentChrome?.ExecutablePath
            ?? throw new InvalidOperationException(L10n.GetString("ChromeNotFound"));

        var profileDir = AppPaths.ProfileDir(profile.Folder);
        Directory.CreateDirectory(profileDir);

        var startInfo = new ProcessStartInfo
        {
            FileName = chromePath,
            UseShellExecute = false
        };
        startInfo.ArgumentList.Add($"--user-data-dir={profileDir}");
        startInfo.ArgumentList.Add("--no-first-run");
        startInfo.ArgumentList.Add(url);

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException(L10n.GetString("ChromeNotFound"));
        await process.WaitForExitAsync().ConfigureAwait(false);
        if (process.ExitCode != 0)
            throw new InvalidOperationException(L10n.GetString("MsgExternalLinkBrowserNotReady"));
    }

    public Task StopAsync(Profile profile)
    {
        lock (_syncRoot)
        {
            if (_stopTasks.TryGetValue(profile.Folder, out var stopping)) return stopping;
            if (!_processes.TryGetValue(profile.Folder, out var process)) return Task.CompletedTask;
            _fingerprintInjectors.Remove(profile.Folder, out var injector);
            int? port = _debugPorts.TryGetValue(profile.Folder, out var value) ? value : null;
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _stopTasks[profile.Folder] = completion.Task;
            _ = StopCoreAsync(profile, process, injector, port, completion);
            return completion.Task;
        }
    }

    private async Task StopCoreAsync(Profile profile, Process process, FingerprintInjector? injector,
        int? port, TaskCompletionSource completion)
    {
        Exception? failure = null;
        var stopped = false;
        try
        {
            if (injector is not null)
            {
                var disposeTask = injector.DisposeAsync().AsTask();
                await Task.WhenAny(disposeTask, Task.Delay(TimeSpan.FromSeconds(2))).ConfigureAwait(false);
            }

            if (!process.HasExited)
            {
                if (port is not null)
                {
                    var cdpTask = TryCloseBrowserViaCdpAsync(port.Value);
                    await Task.WhenAny(cdpTask, Task.Delay(TimeSpan.FromSeconds(2))).ConfigureAwait(false);
                }

                if (!process.HasExited)
                {
                    process.CloseMainWindow();
                }

                using var processCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try
                {
                    await process.WaitForExitAsync(processCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    if (!process.HasExited)
                    {
                        try
                        {
                            process.Kill(entireProcessTree: true);
                        }
                        catch
                        {
                            // Ignore exceptions if process has already exited or access is denied
                        }

                        using var killCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                        try
                        {
                            await process.WaitForExitAsync(killCts.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        finally
        {
            lock (_syncRoot)
            {
                if (process.HasExited)
                {
                    stopped = true;
                    _processes.Remove(profile.Folder);
                    _debugPorts.Remove(profile.Folder);
                    process.Dispose();
                }
                else
                {
                    failure ??= new TimeoutException("Browser process did not exit.");
                }
                _stopTasks.Remove(profile.Folder);
            }
            try
            {
                if (stopped) ProfileExited?.Invoke(profile.Folder);
            }
            finally
            {
                if (failure is null) completion.TrySetResult();
                else completion.TrySetException(failure);
            }
        }
    }

    public Task StopAllAsync(IEnumerable<Profile> profiles)
    {
        var tasks = profiles.ToList().Select(StopAsync);
        return Task.WhenAll(tasks);
    }

    public async Task PrepareChromeAsync(IProgress<(double Percent, string Status)>? progress = null, CancellationToken cancellationToken = default)
    {
        if (ResolveChrome() is not null)
        {
            progress?.Report((100, L10n.GetString("ChromeReady")));
            return;
        }

        Directory.CreateDirectory(AppPaths.ChromeDir);
        var installerPath = Path.Combine(AppPaths.ChromeDir, "GoogleChromeStandaloneEnterprise64.msi");
        var downloadUrl = new Uri("https://dl.google.com/chrome/install/GoogleChromeStandaloneEnterprise64.msi");

        progress?.Report((0, L10n.GetString("ChromeConnecting")));

        const int maxRetries = 3;
        Exception? lastException = null;

        for (int attempt = 1; attempt <= maxRetries; attempt++)
        {
            try
            {
                using (var httpClient = new HttpClient())
                using (var response = await httpClient.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken))
                {
                    response.EnsureSuccessStatusCode();
                    var totalBytes = response.Content.Headers.ContentLength;

                    progress?.Report((0, L10n.GetString("ChromeDownloading")));

                    await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
                    await using var destination = File.Create(installerPath);
                    var buffer = new byte[128 * 1024];
                    long readBytes = 0;
                    while (true)
                    {
                        var read = await source.ReadAsync(buffer, cancellationToken);
                        if (read == 0)
                        {
                            break;
                        }

                        await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                        readBytes += read;
                        if (totalBytes is > 0)
                        {
                            var percent = (double)readBytes / totalBytes.Value * 80;
                            var downloadedMB = readBytes / (1024.0 * 1024.0);
                            var totalMB = totalBytes.Value / (1024.0 * 1024.0);
                            progress?.Report((percent, L10n.Format("ChromeDownloadingProgress", $"{downloadedMB:F1}", $"{totalMB:F1}")));
                        }
                    }
                }

                lastException = null;
                break; // Download succeeded
            }
            catch (OperationCanceledException)
            {
                throw; // Don't retry if user canceled
            }
            catch (Exception ex)
            {
                lastException = ex;
                if (attempt < maxRetries)
                {
                    progress?.Report((0, L10n.GetString("ChromeConnecting") + $" (Retrying {attempt}/{maxRetries - 1})"));
                    await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
                }
            }
        }

        if (lastException is not null)
        {
            throw new InvalidOperationException($"{L10n.GetString("ChromeInstallFailed")} ({lastException.Message})", lastException);
        }

        cancellationToken.ThrowIfCancellationRequested();
        progress?.Report((80, L10n.GetString("ChromeInstalling")));

        var process = Process.Start(new ProcessStartInfo
        {
            FileName = "msiexec.exe",
            UseShellExecute = true,
            Verb = "runas",
            Arguments = $"/i \"{installerPath}\" /passive /norestart"
        });
        if (process is not null)
        {
            await process.WaitForExitAsync();
        }

        progress?.Report((90, L10n.GetString("ChromeVerifying")));

        if (ResolveChrome() is null)
        {
            throw new InvalidOperationException(L10n.GetString("ChromeInstallFailed"));
        }

        progress?.Report((100, L10n.GetString("ChromeDone")));
    }

    private static ChromeInfo? ResolveBrowser(bool allowEdgeFallback)
    {
        return ResolveChrome() ?? (allowEdgeFallback ? ResolveEdge() : null);
    }

    private static ChromeInfo? ResolveChrome()
    {
        if (!OperatingSystem.IsWindows()) return null;
        var candidates = new[]
        {
            (ReadChromePathFromRegistry(Registry.LocalMachine), "系统 Chrome"),
            (ReadChromePathFromRegistry(Registry.CurrentUser), "用户 Chrome"),
            (Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Google", "Chrome", "Application", "chrome.exe"), "系统 Chrome"),
            (Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Google", "Chrome", "Application", "chrome.exe"), "系统 Chrome"),
            (Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Google", "Chrome", "Application", "chrome.exe"), "用户 Chrome")
        };

        foreach (var (path, source) in candidates)
        {
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                return new ChromeInfo(BrowserEngineKind.Chrome, path, source, FileVersionInfo.GetVersionInfo(path).ProductVersion);
            }
        }

        return null;
    }

    private static ChromeInfo? ResolveEdge()
    {
        if (!OperatingSystem.IsWindows()) return null;
        var candidates = new[]
        {
            (ReadEdgePathFromRegistry(Registry.LocalMachine), "备用 Edge"),
            (ReadEdgePathFromRegistry(Registry.CurrentUser), "备用 Edge"),
            (Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft", "Edge", "Application", "msedge.exe"), "备用 Edge"),
            (Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft", "Edge", "Application", "msedge.exe"), "备用 Edge"),
            (Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Edge", "Application", "msedge.exe"), "备用 Edge")
        };

        foreach (var (path, source) in candidates)
        {
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                return new ChromeInfo(BrowserEngineKind.Edge, path, source, FileVersionInfo.GetVersionInfo(path).ProductVersion);
            }
        }

        return null;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static string? ReadChromePathFromRegistry(RegistryKey root)
    {
        using var key = root.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\App Paths\chrome.exe");
        return key?.GetValue("") as string;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static string? ReadEdgePathFromRegistry(RegistryKey root)
    {
        using var key = root.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\App Paths\msedge.exe");
        return key?.GetValue("") as string;
    }

    private static async Task TryCloseBrowserViaCdpAsync(int port)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            using var response = await CdpHttpClient.GetAsync($"http://127.0.0.1:{port}/json/version", cts.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
            using var json = await JsonDocument.ParseAsync(stream, cancellationToken: cts.Token).ConfigureAwait(false);
            if (!json.RootElement.TryGetProperty("webSocketDebuggerUrl", out var wsUrl) ||
                !Uri.TryCreate(wsUrl.GetString(), UriKind.Absolute, out var uri))
            {
                return;
            }

            using var webSocket = new ClientWebSocket();
            await webSocket.ConnectAsync(uri, cts.Token).ConfigureAwait(false);
            var payload = Encoding.UTF8.GetBytes("""{"id":1,"method":"Browser.close"}""");
            await webSocket.SendAsync(payload, WebSocketMessageType.Text, true, cts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Fall back to the normal window close / process kill path.
        }
    }
}
