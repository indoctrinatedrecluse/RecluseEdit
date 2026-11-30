using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using RecluseEdit.Core.Models;

namespace RecluseEdit.Core.Services;

/// <summary>
/// Manages the lifecycle of the active project's preview server (either an external CLI dev server
/// such as Vite, Angular, Next.js, SvelteKit, Astro, Flutter Web, Laravel, .NET, Python, or the
/// built-in zero-dependency <see cref="ProjectHttpServer"/>).
/// </summary>
public sealed class DevServerManager : IDisposable
{
    private static readonly Regex AnsiRegex = new(@"\x1B(?:[@-Z\\-_]|\[[0-?]*[ -/]*[@-~])", RegexOptions.Compiled);
    private static readonly Regex UrlRegex = new(@"https?://(?:localhost|127\.0\.0\.1|0\.0\.0\.0|\[::1?\]):(\d+)(?:/[^\s""'\x1B]*)?", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly ProjectHttpServer _httpServer = new();
    private Process? _process;
    private bool _disposed;

    public DevServerState State { get; private set; } = DevServerState.Stopped;
    public ProjectPreviewProfile? ActiveProfile { get; private set; }
    public string? ActiveBaseUrl { get; private set; }
    public int ActivePort { get; private set; }

    public Func<string, string?>? OpenBufferResolver
    {
        get => _httpServer.OpenBufferResolver;
        set => _httpServer.OpenBufferResolver = value;
    }

    public event Action<DevServerState>? StateChanged;
    public event Action<string>? OutputReceived;
    public event Action<string>? ServerReady;

    public void Start(ProjectPreviewProfile profile, PreviewScriptOption? scriptOverride = null)
    {
        Stop();

        ActiveProfile = profile;
        var command = scriptOverride?.Command ?? profile.Command;
        var args = scriptOverride?.Arguments ?? profile.Arguments;

        if (string.IsNullOrWhiteSpace(command) || command.Equals("built-in", StringComparison.OrdinalIgnoreCase))
        {
            StartBuiltInServer(profile);
            return;
        }

        SetState(DevServerState.Starting);

        try
        {
            int allocatedPort = profile.DefaultPort;
            if (args.Contains("{PORT}", StringComparison.OrdinalIgnoreCase))
            {
                allocatedPort = ProjectHttpServer.FindFreePort();
                args = args.Replace("{PORT}", allocatedPort.ToString(), StringComparison.OrdinalIgnoreCase);
            }

            ActivePort = allocatedPort;

            var fullCmdLine = string.IsNullOrWhiteSpace(args) ? command : $"{command} {args}";
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c {fullCmdLine}",
                WorkingDirectory = Directory.Exists(profile.ProjectRoot) ? profile.ProjectRoot : Environment.CurrentDirectory,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            // Prevent browser-auto-open popups from npm/vite/ng/cra so RecluseEdit hosts it cleanly
            psi.Environment["BROWSER"] = "none";
            psi.Environment["FORCE_COLOR"] = "0";
            psi.Environment["NO_COLOR"] = "1";

            _process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            _process.OutputDataReceived += (_, e) => { if (e.Data != null) HandleProcessLine(e.Data, isError: false); };
            _process.ErrorDataReceived += (_, e) => { if (e.Data != null) HandleProcessLine(e.Data, isError: true); };
            _process.Exited += (_, _) =>
            {
                if (State != DevServerState.Stopped)
                {
                    ActiveBaseUrl = null;
                    SetState(_process?.ExitCode is not 0 ? DevServerState.Error : DevServerState.Stopped);
                }
            };

            OutputReceived?.Invoke($"▶ Starting {profile.DisplayName}: {fullCmdLine}");
            OutputReceived?.Invoke($"📂 Working directory: {psi.WorkingDirectory}");

            _process.Start();
            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();
        }
        catch (Exception ex)
        {
            OutputReceived?.Invoke($"❌ Failed to start dev server: {ex.Message}");
            SetState(DevServerState.Error);
        }
    }

    private void StartBuiltInServer(ProjectPreviewProfile profile)
    {
        try
        {
            SetState(DevServerState.Starting);
            _httpServer.Start(profile.ProjectRoot);
            ActivePort = _httpServer.Port;
            ActiveBaseUrl = _httpServer.BaseUrl;

            OutputReceived?.Invoke($"⚡ Built-in Static Live Server listening at {ActiveBaseUrl}");
            OutputReceived?.Invoke($"📂 Serving project root: {profile.ProjectRoot}");

            SetState(DevServerState.Running);
            ServerReady?.Invoke(ActiveBaseUrl);
        }
        catch (Exception ex)
        {
            OutputReceived?.Invoke($"❌ Built-in server failed: {ex.Message}");
            SetState(DevServerState.Error);
        }
    }

    private void HandleProcessLine(string rawLine, bool isError)
    {
        var clean = StripAnsi(rawLine).TrimEnd();
        if (string.IsNullOrWhiteSpace(clean)) return;

        OutputReceived?.Invoke(isError ? clean : clean);

        var match = UrlRegex.Match(clean);
        if (match.Success)
        {
            var detected = match.Value.TrimEnd('/', '.', ',', ';', ')');
            // Normalize wildcard host 0.0.0.0 or [::] / [::1] to localhost so WebView2 navigates reliably
            detected = Regex.Replace(detected, @"://(?:0\.0\.0\.0|\[::1?\])", "://127.0.0.1", RegexOptions.IgnoreCase);

            if (int.TryParse(match.Groups[1].Value, out var port))
            {
                ActivePort = port;
            }

            if (!string.Equals(ActiveBaseUrl, detected, StringComparison.OrdinalIgnoreCase))
            {
                ActiveBaseUrl = detected;
                SetState(DevServerState.Running);
                ServerReady?.Invoke(detected);
            }
        }
        else if (State == DevServerState.Starting &&
                 (clean.Contains("Serving web assets", StringComparison.OrdinalIgnoreCase) ||
                  clean.Contains("Starting development server", StringComparison.OrdinalIgnoreCase) ||
                  clean.Contains("Development server started", StringComparison.OrdinalIgnoreCase)) &&
                 ActivePort > 0)
        {
            var inferredUrl = $"http://127.0.0.1:{ActivePort}";
            ActiveBaseUrl = inferredUrl;
            SetState(DevServerState.Running);
            ServerReady?.Invoke(inferredUrl);
        }
    }

    /// <summary>
    /// Notifies the built-in server or triggers framework hot-reload (e.g. Flutter 'r') on buffer/file change.
    /// </summary>
    public void NotifyFileChanged(string? filePath = null, bool isSave = false)
    {
        if (_httpServer.IsRunning)
        {
            _httpServer.NotifyChange(filePath);
        }
        else if (isSave && State == DevServerState.Running && ActiveProfile?.SupportsHotReloadKey == true)
        {
            SendHotReload(fullRestart: false);
        }
    }

    /// <summary>
    /// Sends a hot-reload ('r') or hot-restart ('R') key to stdin for frameworks like Flutter web-server.
    /// </summary>
    public void SendHotReload(bool fullRestart = false)
    {
        if (_process == null || _process.HasExited) return;

        try
        {
            var key = fullRestart ? "R" : (ActiveProfile?.HotReloadKey ?? "r");
            _process.StandardInput.WriteLine(key);
            _process.StandardInput.Flush();
            OutputReceived?.Invoke(fullRestart ? "🔁 Triggered Hot Restart (R)..." : "⚡ Triggered Hot Reload (r)...");
        }
        catch
        {
            // Ignore stdin errors
        }
    }

    public void Stop()
    {
        _httpServer.Stop();

        if (_process != null)
        {
            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Ignore process kill errors
            }
            finally
            {
                _process.Dispose();
                _process = null;
            }
        }

        ActiveBaseUrl = null;
        ActivePort = 0;
        if (State != DevServerState.Stopped)
        {
            SetState(DevServerState.Stopped);
            OutputReceived?.Invoke("⏹ Dev server stopped.");
        }
    }

    public static string StripAnsi(string text)
    {
        return string.IsNullOrEmpty(text) ? string.Empty : AnsiRegex.Replace(text, string.Empty);
    }

    private void SetState(DevServerState state)
    {
        if (State != state)
        {
            State = state;
            StateChanged?.Invoke(state);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        _httpServer.Dispose();
    }
}
