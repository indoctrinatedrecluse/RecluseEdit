using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace RecluseEdit.Core.Services;

/// <summary>
/// Built-in lightweight HTTP development server for static and multi-page web projects.
/// Serves files from the project root over a real localhost HTTP origin, overlays live unsaved
/// editor buffers in memory, injects the console/live-reload bridge into HTML responses,
/// and enables ES Modules, Fetch, CORS, History routing, and relative assets to work seamlessly.
/// </summary>
public sealed class ProjectHttpServer : IDisposable
{
    private static readonly Dictionary<string, string> MimeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".html"] = "text/html; charset=utf-8",
        [".htm"] = "text/html; charset=utf-8",
        [".xhtml"] = "application/xhtml+xml; charset=utf-8",
        [".css"] = "text/css; charset=utf-8",
        [".js"] = "application/javascript; charset=utf-8",
        [".mjs"] = "application/javascript; charset=utf-8",
        [".cjs"] = "application/javascript; charset=utf-8",
        [".ts"] = "text/plain; charset=utf-8",
        [".tsx"] = "text/plain; charset=utf-8",
        [".jsx"] = "text/plain; charset=utf-8",
        [".json"] = "application/json; charset=utf-8",
        [".jsonc"] = "application/json; charset=utf-8",
        [".svg"] = "image/svg+xml",
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".gif"] = "image/gif",
        [".webp"] = "image/webp",
        [".avif"] = "image/avif",
        [".ico"] = "image/x-icon",
        [".woff"] = "font/woff",
        [".woff2"] = "font/woff2",
        [".ttf"] = "font/ttf",
        [".otf"] = "font/otf",
        [".wasm"] = "application/wasm",
        [".xml"] = "application/xml; charset=utf-8",
        [".txt"] = "text/plain; charset=utf-8",
        [".md"] = "text/markdown; charset=utf-8",
        [".map"] = "application/json; charset=utf-8",
        [".mp4"] = "video/mp4",
        [".webm"] = "video/webm",
        [".mp3"] = "audio/mpeg",
        [".wav"] = "audio/wav"
    };

    private HttpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _listenTask;
    private long _liveVersion = 1;
    private string _lastChangeKind = "full";
    private string? _lastChangedRelPath;

    /// <summary>
    /// Optional delegate returning live unsaved editor content for a full file path if open.
    /// </summary>
    public Func<string, string?>? OpenBufferResolver { get; set; }

    public string RootDirectory { get; private set; } = string.Empty;
    public int Port { get; private set; }
    public string BaseUrl => Port > 0 ? $"http://127.0.0.1:{Port}" : string.Empty;
    public bool IsRunning => _listener is { IsListening: true };

    public void Start(string rootDirectory, int preferredPort = 0)
    {
        Stop();

        RootDirectory = Path.GetFullPath(rootDirectory);
        Port = preferredPort > 0 && IsPortFree(preferredPort) ? preferredPort : FindFreePort();

        _listener = new HttpListener();
        _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
        _listener.Start();

        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _listenTask = Task.Run(() => ListenLoopAsync(token), token);
    }

    public void Stop()
    {
        try
        {
            _cts?.Cancel();
            _listener?.Stop();
            _listener?.Close();
        }
        catch
        {
            // Ignore shutdown errors
        }
        finally
        {
            _listener = null;
            _cts?.Dispose();
            _cts = null;
            _listenTask = null;
            Port = 0;
        }
    }

    /// <summary>
    /// Notifies connected browser pages that a file in the workspace has changed (in-memory or on disk).
    /// CSS updates trigger hot stylesheet swapping without full page reload when possible.
    /// </summary>
    public void NotifyChange(string? filePath = null)
    {
        if (!string.IsNullOrEmpty(filePath) && !string.IsNullOrEmpty(RootDirectory))
        {
            var ext = Path.GetExtension(filePath).ToLowerInvariant();
            _lastChangeKind = ext == ".css" ? "css" : "full";
            try
            {
                _lastChangedRelPath = "/" + Path.GetRelativePath(RootDirectory, Path.GetFullPath(filePath)).Replace('\\', '/').TrimStart('/');
            }
            catch
            {
                _lastChangedRelPath = null;
            }
        }
        else
        {
            _lastChangeKind = "full";
            _lastChangedRelPath = null;
        }

        Interlocked.Increment(ref _liveVersion);
    }

    private async Task ListenLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested && _listener is { IsListening: true })
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await _listener.GetContextAsync().ConfigureAwait(false);
            }
            catch
            {
                break;
            }

            _ = Task.Run(() => HandleRequestAsync(ctx), token);
        }
    }

    private async Task HandleRequestAsync(HttpListenerContext ctx)
    {
        var req = ctx.Request;
        var res = ctx.Response;

        try
        {
            res.Headers["Access-Control-Allow-Origin"] = "*";
            res.Headers["Access-Control-Allow-Methods"] = "GET, POST, PUT, DELETE, OPTIONS";
            res.Headers["Access-Control-Allow-Headers"] = "*";
            res.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate";

            if (string.Equals(req.HttpMethod, "OPTIONS", StringComparison.OrdinalIgnoreCase))
            {
                res.StatusCode = 204;
                res.Close();
                return;
            }

            var rawPath = Uri.UnescapeDataString(req.Url?.AbsolutePath ?? "/");

            // Live reload polling endpoint
            if (rawPath == "/__recluse_live_version")
            {
                var ver = Interlocked.Read(ref _liveVersion);
                var payload = $"{{\"version\":{ver},\"kind\":\"{_lastChangeKind}\",\"path\":\"{_lastChangedRelPath ?? ""}\"}}";
                var bytes = Encoding.UTF8.GetBytes(payload);
                res.ContentType = "application/json; charset=utf-8";
                res.ContentLength64 = bytes.Length;
                await res.OutputStream.WriteAsync(bytes);
                res.Close();
                return;
            }

            var resolved = ResolveRequestedFile(rawPath);
            if (resolved == null)
            {
                var notFound = Encoding.UTF8.GetBytes($"<html><body style='font-family:sans-serif;background:#111;color:#ddd;padding:2rem'><h2>404 - Not Found</h2><p>Could not find <code>{WebUtility.HtmlEncode(rawPath)}</code> in workspace.</p></body></html>");
                res.StatusCode = 404;
                res.ContentType = "text/html; charset=utf-8";
                res.ContentLength64 = notFound.Length;
                await res.OutputStream.WriteAsync(notFound);
                res.Close();
                return;
            }

            var ext = Path.GetExtension(resolved);
            var mime = MimeTypes.TryGetValue(ext, out var m) ? m : "application/octet-stream";
            res.ContentType = mime;

            // Check live unsaved buffer first!
            var openBuffer = OpenBufferResolver?.Invoke(resolved);

            if (ext.Equals(".html", StringComparison.OrdinalIgnoreCase) || ext.Equals(".htm", StringComparison.OrdinalIgnoreCase))
            {
                var html = openBuffer ?? await File.ReadAllTextAsync(resolved, Encoding.UTF8);
                html = InjectServerLiveBridge(html);
                var bytes = Encoding.UTF8.GetBytes(html);
                res.ContentLength64 = bytes.Length;
                await res.OutputStream.WriteAsync(bytes);
            }
            else if (openBuffer != null)
            {
                var bytes = Encoding.UTF8.GetBytes(openBuffer);
                res.ContentLength64 = bytes.Length;
                await res.OutputStream.WriteAsync(bytes);
            }
            else
            {
                var bytes = await File.ReadAllBytesAsync(resolved);
                res.ContentLength64 = bytes.Length;
                await res.OutputStream.WriteAsync(bytes);
            }

            res.StatusCode = 200;
            res.Close();
        }
        catch
        {
            try
            {
                res.StatusCode = 500;
                res.Close();
            }
            catch
            {
                // Ignore response close failures
            }
        }
    }

    private string? ResolveRequestedFile(string rawPath)
    {
        if (string.IsNullOrEmpty(RootDirectory) || !Directory.Exists(RootDirectory))
            return null;

        var rel = rawPath.TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
        var candidate = string.IsNullOrEmpty(rel)
            ? RootDirectory
            : Path.GetFullPath(Path.Combine(RootDirectory, rel));

        // Security check: prevent path traversal outside RootDirectory
        if (!candidate.StartsWith(RootDirectory, StringComparison.OrdinalIgnoreCase))
            return null;

        if (Directory.Exists(candidate))
        {
            var idx = Path.Combine(candidate, "index.html");
            if (File.Exists(idx) || OpenBufferResolver?.Invoke(idx) != null) return idx;
            var idxHtm = Path.Combine(candidate, "index.htm");
            if (File.Exists(idxHtm) || OpenBufferResolver?.Invoke(idxHtm) != null) return idxHtm;
        }

        if (File.Exists(candidate) || OpenBufferResolver?.Invoke(candidate) != null)
            return candidate;

        // Clean URL fallback (e.g., /about -> /about.html)
        if (!Path.HasExtension(candidate))
        {
            var withHtml = candidate + ".html";
            if (File.Exists(withHtml) || OpenBufferResolver?.Invoke(withHtml) != null)
                return withHtml;
        }

        return null;
    }

    private string InjectServerLiveBridge(string html)
    {
        var liveReloadScript = $$"""
        <script id="recluse-live-reload">
        (function() {
          if (window.__recluse_livereload_installed) return;
          window.__recluse_livereload_installed = true;
          var currentVersion = {{Interlocked.Read(ref _liveVersion)}};
          setInterval(function() {
            fetch('/__recluse_live_version', { cache: 'no-store' })
              .then(function(r) { return r.json(); })
              .then(function(data) {
                if (data && data.version && data.version !== currentVersion) {
                  currentVersion = data.version;
                  if (data.kind === 'css') {
                    var links = document.querySelectorAll('link[rel="stylesheet"]');
                    if (links.length > 0) {
                      links.forEach(function(link) {
                        var href = link.getAttribute('href') || '';
                        var baseHref = href.split('?')[0];
                        link.setAttribute('href', baseHref + '?t=' + Date.now());
                      });
                      return;
                    }
                  }
                  window.location.reload();
                }
              })
              .catch(function() {});
          }, 450);
        })();
        </script>
        """;

        var injected = $"{LivePreviewBridge.ConsoleBridgeScript}\n{liveReloadScript}\n";
        if (html.Contains("<head>", StringComparison.OrdinalIgnoreCase))
        {
            var idx = html.IndexOf("<head>", StringComparison.OrdinalIgnoreCase) + 6;
            return html.Insert(idx, "\n" + injected);
        }
        if (html.Contains("</body>", StringComparison.OrdinalIgnoreCase))
        {
            var idx = html.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
            return html.Insert(idx, "\n" + injected);
        }
        return injected + html;
    }

    public static int FindFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static bool IsPortFree(int port)
    {
        try
        {
            using var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            listener.Stop();
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        Stop();
    }
}
