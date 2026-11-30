using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Microsoft.Win32;
using RecluseEdit.Core.Models;
using RecluseEdit.Core.Services;
using RecluseEdit.Sdk.Models;

namespace RecluseEdit.UI.Controls;

public partial class LivePreviewControl : UserControl
{
    private CoreWebView2Environment? _sharedEnvironment;
    private readonly ObservableCollection<BrowserTabModel> _tabs = [];
    private readonly Dictionary<Guid, WebView2> _tabWebViews = [];
    private readonly HashSet<Guid> _initializedTabIds = [];
    private readonly List<(string Title, string Url)> _bookmarks =
    [
        ("Mock API Server", "http://localhost:5050/api/health"),
        ("MDN Web Docs", "https://developer.mozilla.org"),
        ("Can I Use", "https://caniuse.com")
    ];

    private readonly DevServerManager _devServerManager = new();
    private readonly DispatcherTimer _debounceTimer;

    private BrowserTabModel? _activeTab;
    private ProjectPreviewProfile? _currentProfile;
    private string? _workspaceRoot;
    private Func<string, string?>? _openBufferResolver;
    private string _currentFilePath = string.Empty;
    private string _pendingContent = string.Empty;
    private bool _pendingIsMarkdown;
    private bool _isSuppressingScriptChange;
    private double _zoomFactor = 1.0;
    private int _colorSchemeMode; // 0 = Auto, 1 = Dark, 2 = Light
    private string _lastNavigatedRouteUrl = string.Empty;
    private bool _hasRenderedInitialContent;

    public event Action<ConsoleLogItem>? ConsoleMessageReceived;
    public event Action? CloseRequested;
    public ThemeColors? ThemeColors { get; set; }

    public LivePreviewControl()
    {
        InitializeComponent();

        BrowserTabsControl.ItemsSource = _tabs;

        _debounceTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(220)
        };
        _debounceTimer.Tick += OnDebounceTick;

        _devServerManager.StateChanged += OnDevServerStateChanged;
        _devServerManager.OutputReceived += OnDevServerOutputReceived;
        _devServerManager.ServerReady += OnDevServerReady;

        Loaded += OnLoaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        await EnsureWebViewInitializedAsync();
    }

    public void SetWorkspaceContext(string? workspaceRoot, Func<string, string?>? openBufferResolver)
    {
        _workspaceRoot = workspaceRoot;
        _openBufferResolver = openBufferResolver;
        _devServerManager.OpenBufferResolver = openBufferResolver;

        if (!string.IsNullOrEmpty(workspaceRoot) && Directory.Exists(workspaceRoot))
        {
            RefreshDetectedProfile(workspaceRoot);
        }
    }

    private void RefreshDetectedProfile(string projectRoot)
    {
        var sameRoot = _currentProfile != null &&
                       string.Equals(_currentProfile.ProjectRoot, Path.GetFullPath(projectRoot), StringComparison.OrdinalIgnoreCase);

        if (sameRoot) return;

        var profile = ProjectFrameworkDetector.DetectProfile(projectRoot);
        _currentProfile = profile;

        Dispatcher.Invoke(() =>
        {
            FrameworkBadgeText.Text = $"{profile.Icon} {profile.DisplayName}";
            BtnHotReload.Visibility = profile.SupportsHotReloadKey ? Visibility.Visible : Visibility.Collapsed;

            _isSuppressingScriptChange = true;
            ScriptSelectorCombo.ItemsSource = profile.AvailableScripts;
            if (profile.AvailableScripts.Count > 0)
            {
                var matched = profile.AvailableScripts.FirstOrDefault(s =>
                    string.Equals(s.Command, profile.Command, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(s.Arguments, profile.Arguments, StringComparison.OrdinalIgnoreCase));
                ScriptSelectorCombo.SelectedItem = matched ?? profile.AvailableScripts[0];
            }
            _isSuppressingScriptChange = false;
        });
    }

    private async Task EnsureEnvironmentAsync()
    {
        if (_sharedEnvironment != null) return;

        ShowStatus("Initializing Chromium Browser Engine...", false);
        var userDataFolder = Path.Combine(Path.GetTempPath(), "RecluseEdit_WebView2");
        Directory.CreateDirectory(userDataFolder);
        _sharedEnvironment = await CoreWebView2Environment.CreateAsync(null, userDataFolder);
    }

    public async Task EnsureWebViewInitializedAsync()
    {
        try
        {
            await EnsureEnvironmentAsync();

            if (_tabs.Count == 0)
            {
                await CreateAndSelectTabAsync("about:blank", isPinnedToProject: true, title: "Live Preview");
            }
            else if (_activeTab != null && !_initializedTabIds.Contains(_activeTab.Id))
            {
                await InitializeTabWebViewAsync(_activeTab);
            }

            HideStatus();

            if (!_hasRenderedInitialContent && !string.IsNullOrEmpty(_pendingContent))
            {
                _hasRenderedInitialContent = true;
                RenderCurrentDocumentOrProject();
            }
        }
        catch (Exception ex)
        {
            ShowStatus($"WebView2 Initialization failed: {ex.Message}\nMake sure Microsoft Edge WebView2 Runtime is installed.", true);
        }
    }

    private async Task<BrowserTabModel> CreateAndSelectTabAsync(string initialUrl, bool isPinnedToProject = false, string title = "New Tab")
    {
        var tab = new BrowserTabModel
        {
            Title = title,
            Url = initialUrl,
            Icon = isPinnedToProject ? "⚡" : "🌐",
            IsPinnedToProject = isPinnedToProject
        };

        var webView = new WebView2
        {
            Visibility = Visibility.Collapsed
        };

        _tabs.Add(tab);
        _tabWebViews[tab.Id] = webView;
        WebViewHostGrid.Children.Add(webView);

        SelectTab(tab);
        await InitializeTabWebViewAsync(tab);

        if (initialUrl == "about:blank" && !isPinnedToProject)
        {
            webView.NavigateToString(BuildStartPageHtml());
        }
        else if (!string.IsNullOrEmpty(initialUrl) && initialUrl != "about:blank")
        {
            NavigateWebView(webView, initialUrl);
        }

        return tab;
    }

    private async Task InitializeTabWebViewAsync(BrowserTabModel tab)
    {
        if (_initializedTabIds.Contains(tab.Id)) return;
        if (!_tabWebViews.TryGetValue(tab.Id, out var webView)) return;

        await EnsureEnvironmentAsync();
        await webView.EnsureCoreWebView2Async(_sharedEnvironment);

        var core = webView.CoreWebView2;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.AreDevToolsEnabled = true;
        core.Settings.AreDefaultScriptDialogsEnabled = true;
        core.Settings.IsWebMessageEnabled = true;
        core.Settings.IsZoomControlEnabled = true;
        core.Settings.IsBuiltInErrorPageEnabled = true;
        core.Settings.IsGeneralAutofillEnabled = true;
        core.Settings.IsPinchZoomEnabled = true;
        core.Settings.IsSwipeNavigationEnabled = true;

        ApplyColorSchemeToWebView(core);

        try
        {
            await core.AddScriptToExecuteOnDocumentCreatedAsync(LivePreviewBridge.RawConsoleBridgeJs);
        }
        catch
        {
            // Ignore script injection failures on restricted origins
        }

        core.WebMessageReceived += OnWebMessageReceived;

        core.NavigationStarting += (_, args) =>
        {
            Dispatcher.Invoke(() =>
            {
                tab.IsLoading = true;
                if (tab == _activeTab)
                {
                    NavProgressBar.Visibility = Visibility.Visible;
                    BtnReloadStop.Content = "✕";
                    BtnReloadStop.ToolTip = "Stop Loading";
                }
            });
        };

        core.NavigationCompleted += (_, args) =>
        {
            Dispatcher.Invoke(() =>
            {
                tab.IsLoading = false;
                tab.CanGoBack = webView.CanGoBack;
                tab.CanGoForward = webView.CanGoForward;

                if (tab == _activeTab)
                {
                    NavProgressBar.Visibility = Visibility.Collapsed;
                    BtnReloadStop.Content = "↻";
                    BtnReloadStop.ToolTip = "Reload Page";
                    UpdateNavigationToolbarForTab(tab);
                }
            });
        };

        core.SourceChanged += (_, _) =>
        {
            Dispatcher.Invoke(() =>
            {
                var src = core.Source ?? "about:blank";
                if (src.StartsWith("data:text/html", StringComparison.OrdinalIgnoreCase) || src == "about:blank")
                    return;

                tab.Url = src;
                if (tab == _activeTab)
                {
                    UpdateNavigationToolbarForTab(tab);
                }
            });
        };

        core.DocumentTitleChanged += (_, _) =>
        {
            Dispatcher.Invoke(() =>
            {
                var docTitle = core.DocumentTitle;
                if (!string.IsNullOrWhiteSpace(docTitle))
                {
                    tab.Title = docTitle;
                }
            });
        };

        core.NewWindowRequested += async (_, args) =>
        {
            args.Handled = true;
            var targetUrl = args.Uri;
            if (!string.IsNullOrWhiteSpace(targetUrl))
            {
                await Dispatcher.InvokeAsync(async () =>
                {
                    await CreateAndSelectTabAsync(targetUrl, isPinnedToProject: false, title: targetUrl);
                });
            }
        };

        core.DownloadStarting += (_, args) =>
        {
            var fileName = Path.GetFileName(args.ResultFilePath);
            EmitBrowserConsole(ConsoleLogLevel.Info, $"Downloading: {fileName}", "Browser");
        };

        _initializedTabIds.Add(tab.Id);
    }

    private void SelectTab(BrowserTabModel tab)
    {
        if (_activeTab != null)
        {
            _activeTab.IsActive = false;
            if (_tabWebViews.TryGetValue(_activeTab.Id, out var prevWv))
            {
                prevWv.Visibility = Visibility.Collapsed;
            }
        }

        _activeTab = tab;
        tab.IsActive = true;

        if (_tabWebViews.TryGetValue(tab.Id, out var activeWv))
        {
            activeWv.Visibility = Visibility.Visible;
            activeWv.ZoomFactor = _zoomFactor;
            tab.CanGoBack = activeWv.CanGoBack;
            tab.CanGoForward = activeWv.CanGoForward;
        }

        UpdateNavigationToolbarForTab(tab);
    }

    private void UpdateNavigationToolbarForTab(BrowserTabModel tab)
    {
        BtnBack.IsEnabled = tab.CanGoBack;
        BtnForward.IsEnabled = tab.CanGoForward;
        NavProgressBar.Visibility = tab.IsLoading ? Visibility.Visible : Visibility.Collapsed;
        BtnReloadStop.Content = tab.IsLoading ? "✕" : "↻";

        if (!AddressTextBox.IsKeyboardFocusWithin)
        {
            AddressTextBox.Text = tab.Url;
        }

        // Update security/mode pill
        var url = tab.Url ?? string.Empty;
        if (_pendingIsMarkdown && tab.IsPinnedToProject && url == "about:blank")
        {
            ModeBadgeText.Text = "Markdown";
            LiveDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#A855F7"));
        }
        else if (url.StartsWith("http://127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
                 url.StartsWith("http://localhost", StringComparison.OrdinalIgnoreCase))
        {
            ModeBadgeText.Text = _devServerManager.State == DevServerState.Running ? "Dev Live" : "Local";
            LiveDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#4EC9B0"));
        }
        else if (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            ModeBadgeText.Text = "HTTPS";
            LiveDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#22C55E"));
        }
        else if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            ModeBadgeText.Text = "HTTP";
            LiveDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F59E0B"));
        }
        else
        {
            ModeBadgeText.Text = "Preview";
            LiveDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#38BDF8"));
        }

        UpdateBookmarkButtonState(url);
    }

    private void UpdateBookmarkButtonState(string url)
    {
        bool isBookmarked = _bookmarks.Any(b => string.Equals(b.Url, url, StringComparison.OrdinalIgnoreCase));
        BtnBookmark.Content = isBookmarked ? "★" : "☆";
        BtnBookmark.Foreground = isBookmarked
            ? new SolidColorBrush((Color)ColorConverter.ConvertFromString("#FBBF24"))
            : (Brush)FindResource("FgPrimary");
    }

    private WebView2? GetActiveWebView()
    {
        if (_activeTab != null && _tabWebViews.TryGetValue(_activeTab.Id, out var wv))
            return wv;
        return null;
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            var rawJson = e.TryGetWebMessageAsString();
            if (string.IsNullOrEmpty(rawJson)) return;

            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            if (root.TryGetProperty("type", out var typeProp) && typeProp.GetString() == "console")
            {
                var levelStr = root.TryGetProperty("level", out var lProp) ? lProp.GetString() : "Info";
                var msg = root.TryGetProperty("message", out var mProp) ? mProp.GetString() : "";

                var level = levelStr switch
                {
                    "Error" => ConsoleLogLevel.Error,
                    "Warn" => ConsoleLogLevel.Warn,
                    "Debug" => ConsoleLogLevel.Debug,
                    _ => ConsoleLogLevel.Info
                };

                EmitBrowserConsole(level, msg ?? "", string.IsNullOrEmpty(_currentFilePath) ? "Browser" : Path.GetFileName(_currentFilePath));
            }
        }
        catch
        {
            // Ignore malformed messages
        }
    }

    private void EmitBrowserConsole(ConsoleLogLevel level, string message, string source)
    {
        var item = new ConsoleLogItem
        {
            Level = level,
            Message = message,
            Timestamp = DateTime.Now,
            Source = source
        };
        Dispatcher.Invoke(() => ConsoleMessageReceived?.Invoke(item));
    }

    public void UpdateContent(string content, string filePath, bool isMarkdown)
    {
        PreviewFileOrProject(content, filePath, isMarkdown, _workspaceRoot);
    }

    public void PreviewFileOrProject(string content, string? filePath, bool isMarkdown, string? workspaceRoot)
    {
        _workspaceRoot = workspaceRoot;
        _currentFilePath = filePath ?? string.Empty;
        _pendingContent = content;
        _pendingIsMarkdown = isMarkdown;

        var projectRoot = ProjectFrameworkDetector.FindProjectRoot(_workspaceRoot, _currentFilePath);
        if (!string.IsNullOrEmpty(projectRoot))
        {
            RefreshDetectedProfile(projectRoot);
        }

        _debounceTimer.Stop();
        _debounceTimer.Start();
    }

    public void NotifyBufferChanged(string? filePath = null, bool isSave = false)
    {
        _devServerManager.NotifyFileChanged(filePath, isSave);
    }

    private void OnDebounceTick(object? sender, EventArgs e)
    {
        _debounceTimer.Stop();
        if (_activeTab != null && _initializedTabIds.Contains(_activeTab.Id))
        {
            _hasRenderedInitialContent = true;
            RenderCurrentDocumentOrProject();
        }
    }

    private void RenderCurrentDocumentOrProject()
    {
        var targetTab = _tabs.FirstOrDefault(t => t.IsPinnedToProject) ?? _activeTab;
        if (targetTab == null || !_tabWebViews.TryGetValue(targetTab.Id, out var wv) || wv.CoreWebView2 == null)
            return;

        // 1. Markdown documents always get rich themed document preview unless inside an active dev server route
        if (_pendingIsMarkdown)
        {
            var html = LivePreviewBridge.MarkdownToHtml(_pendingContent, _currentFilePath, ThemeColors);
            targetTab.Title = string.IsNullOrEmpty(_currentFilePath) ? "Markdown Preview" : Path.GetFileName(_currentFilePath);
            targetTab.Icon = "📖";
            targetTab.Url = "about:blank";
            wv.NavigateToString(html);
            if (targetTab == _activeTab) UpdateNavigationToolbarForTab(targetTab);
            return;
        }

        // 2. Project-Aware Whole-Project Rendering Engine
        if (_currentProfile != null && !string.IsNullOrEmpty(_currentProfile.ProjectRoot) && Directory.Exists(_currentProfile.ProjectRoot))
        {
            // Ensure dev server is started for this project root
            if (_devServerManager.State == DevServerState.Stopped ||
                !string.Equals(_devServerManager.ActiveProfile?.ProjectRoot, _currentProfile.ProjectRoot, StringComparison.OrdinalIgnoreCase))
            {
                _lastNavigatedRouteUrl = string.Empty;
                _devServerManager.Start(_currentProfile);
            }

            if (_devServerManager.State == DevServerState.Running && !string.IsNullOrEmpty(_devServerManager.ActiveBaseUrl))
            {
                if (BtnFollowFile.IsChecked == true)
                {
                    NavigateProjectTabToCurrentFileRoute(targetTab, wv);
                }
                else
                {
                    // Static built-in server hot-swaps via live-reload polling without full Navigate()
                    _devServerManager.NotifyFileChanged(_currentFilePath, isSave: false);
                }
                return;
            }

            if (_devServerManager.State == DevServerState.Starting)
            {
                targetTab.Title = $"Starting {_currentProfile.DisplayName}...";
                targetTab.Icon = _currentProfile.Icon;
                wv.NavigateToString(BuildStartingServerHtml(_currentProfile));
                return;
            }
        }

        // 3. Fallback: Standalone untitled or isolated HTML snippet
        try
        {
            var html = LivePreviewBridge.PrepareHtmlContent(_pendingContent, _currentFilePath);
            targetTab.Title = string.IsNullOrEmpty(_currentFilePath) ? "HTML Preview" : Path.GetFileName(_currentFilePath);
            targetTab.Icon = "🌐";
            wv.NavigateToString(html);
        }
        catch
        {
            // Ignore mid-typing render issues
        }
    }

    private void NavigateProjectTabToCurrentFileRoute(BrowserTabModel targetTab, WebView2 wv)
    {
        if (_currentProfile == null || string.IsNullOrEmpty(_devServerManager.ActiveBaseUrl)) return;

        var route = ProjectFrameworkDetector.ResolvePageRoute(_currentProfile.ProjectRoot, _currentProfile, _currentFilePath);
        var fullUrl = _devServerManager.ActiveBaseUrl.TrimEnd('/') + route;

        if (!string.Equals(_lastNavigatedRouteUrl, fullUrl, StringComparison.OrdinalIgnoreCase))
        {
            _lastNavigatedRouteUrl = fullUrl;
            targetTab.Icon = _currentProfile.Icon;
            targetTab.Url = fullUrl;
            NavigateWebView(wv, fullUrl);
            if (targetTab == _activeTab) UpdateNavigationToolbarForTab(targetTab);
        }
        else if (_currentProfile.UsesBuiltInHttpServer)
        {
            _devServerManager.NotifyFileChanged(_currentFilePath, isSave: false);
        }
    }

    private void OnDevServerReady(string baseUrl)
    {
        Dispatcher.Invoke(() =>
        {
            if (_pendingIsMarkdown) return;

            var targetTab = _tabs.FirstOrDefault(t => t.IsPinnedToProject) ?? _activeTab;
            if (targetTab != null && _tabWebViews.TryGetValue(targetTab.Id, out var wv) && wv.CoreWebView2 != null)
            {
                _lastNavigatedRouteUrl = string.Empty;
                NavigateProjectTabToCurrentFileRoute(targetTab, wv);
            }
        });
    }

    private void OnDevServerStateChanged(DevServerState state)
    {
        Dispatcher.Invoke(() =>
        {
            var dotHex = state switch
            {
                DevServerState.Running => "#22C55E",
                DevServerState.Starting => "#F59E0B",
                DevServerState.Error => "#EF4444",
                _ => "#6E6E6E"
            };
            ServerStatusDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString(dotHex));

            BtnServerStartStop.Content = state == DevServerState.Running || state == DevServerState.Starting
                ? "↻ Restart"
                : "▶ Run Project";
            BtnServerStop.Visibility = state == DevServerState.Running || state == DevServerState.Starting
                ? Visibility.Visible
                : Visibility.Collapsed;

            if (state == DevServerState.Error && _currentProfile != null && !_currentProfile.UsesBuiltInHttpServer)
            {
                // Surface server logs automatically on CLI error so user sees what failed
                BtnServerLogs.IsChecked = true;
                ServerLogDrawer.Visibility = Visibility.Visible;
            }

            if (_activeTab != null) UpdateNavigationToolbarForTab(_activeTab);
        });
    }

    private void OnDevServerOutputReceived(string line)
    {
        Dispatcher.Invoke(() =>
        {
            if (ServerLogsTextBox.Text.Length > 32000)
            {
                ServerLogsTextBox.Text = ServerLogsTextBox.Text[^16000..];
            }
            ServerLogsTextBox.AppendText(line + Environment.NewLine);
            ServerLogsTextBox.ScrollToEnd();
        });
    }

    public void UpdateTheme(ThemeColors colors)
    {
        ThemeColors = colors;
        if (_activeTab != null && _initializedTabIds.Contains(_activeTab.Id) && _pendingIsMarkdown && !string.IsNullOrEmpty(_pendingContent))
        {
            RenderCurrentDocumentOrProject();
        }
    }

    public void NavigateToUrl(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return;
        var wv = GetActiveWebView();
        if (wv == null || _activeTab == null) return;

        var resolved = ResolveOmniboxInput(input.Trim());
        _activeTab.Url = resolved;
        NavigateWebView(wv, resolved);
        UpdateNavigationToolbarForTab(_activeTab);
    }

    public async void OpenNewTab(string? url = null)
    {
        await CreateAndSelectTabAsync(url ?? "about:blank", isPinnedToProject: false, title: url ?? "New Tab");
    }

    public async Task<string> EvaluateJavaScriptAsync(string script)
    {
        var wv = GetActiveWebView();
        if (wv == null || wv.CoreWebView2 == null)
            return "Browser not initialized.";

        try
        {
            var rawResult = await wv.CoreWebView2.ExecuteScriptAsync(script);
            if (string.IsNullOrEmpty(rawResult) || rawResult == "null") return "undefined";
            try
            {
                using var doc = JsonDocument.Parse(rawResult);
                return doc.RootElement.ValueKind == JsonValueKind.String
                    ? doc.RootElement.GetString() ?? string.Empty
                    : rawResult;
            }
            catch
            {
                return rawResult;
            }
        }
        catch (Exception ex)
        {
            return $"Error: {ex.Message}";
        }
    }

    private string ResolveOmniboxInput(string input)
    {
        // 1. Relative project route (e.g. "/about", "/dashboard")
        if (input.StartsWith('/'))
        {
            var baseUrl = _devServerManager.ActiveBaseUrl;
            if (!string.IsNullOrEmpty(baseUrl))
                return baseUrl.TrimEnd('/') + input;
        }

        // 2. Explicit scheme
        if (input.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            input.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            input.StartsWith("file://", StringComparison.OrdinalIgnoreCase) ||
            input.Equals("about:blank", StringComparison.OrdinalIgnoreCase))
        {
            return input;
        }

        // 3. Bare localhost or domain
        if (input.StartsWith("localhost", StringComparison.OrdinalIgnoreCase) ||
            input.StartsWith("127.0.0.1", StringComparison.OrdinalIgnoreCase))
        {
            return "http://" + input;
        }

        if (!input.Contains(' ') && input.Contains('.'))
        {
            return "https://" + input;
        }

        // 4. Fallback web search
        return "https://duckduckgo.com/?q=" + Uri.EscapeDataString(input);
    }

    private static void NavigateWebView(WebView2 wv, string url)
    {
        try
        {
            if (wv.CoreWebView2 != null)
            {
                wv.CoreWebView2.Navigate(url);
            }
        }
        catch
        {
            // Ignore invalid URI formatting during user edit
        }
    }

    // ─── Event Handlers ──────────────────────────────────────────────────────

    private async void OnNewTabClick(object sender, RoutedEventArgs e)
    {
        await CreateAndSelectTabAsync("about:blank", isPinnedToProject: false, title: "New Tab");
    }

    private void OnBrowserTabClicked(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: BrowserTabModel tab })
        {
            SelectTab(tab);
        }
    }

    private void OnBrowserTabMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Middle && sender is FrameworkElement { DataContext: BrowserTabModel tab })
        {
            CloseBrowserTab(tab);
            e.Handled = true;
        }
    }

    private void OnCloseBrowserTabClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: BrowserTabModel tab })
        {
            CloseBrowserTab(tab);
        }
    }

    private async void CloseBrowserTab(BrowserTabModel tab)
    {
        if (_tabs.Count <= 1)
        {
            // Reset last tab to clean start page
            tab.Title = "New Tab";
            tab.Url = "about:blank";
            tab.Icon = "🌐";
            if (_tabWebViews.TryGetValue(tab.Id, out var singleWv) && singleWv.CoreWebView2 != null)
            {
                singleWv.NavigateToString(BuildStartPageHtml());
            }
            UpdateNavigationToolbarForTab(tab);
            return;
        }

        int idx = _tabs.IndexOf(tab);
        _tabs.Remove(tab);
        _initializedTabIds.Remove(tab.Id);

        if (_tabWebViews.Remove(tab.Id, out var wv))
        {
            WebViewHostGrid.Children.Remove(wv);
            try { wv.Dispose(); } catch { }
        }

        if (tab == _activeTab && _tabs.Count > 0)
        {
            var next = _tabs[Math.Min(idx, _tabs.Count - 1)];
            SelectTab(next);
            if (!_initializedTabIds.Contains(next.Id))
            {
                await InitializeTabWebViewAsync(next);
            }
        }
    }

    private void OnBackClick(object sender, RoutedEventArgs e)
    {
        var wv = GetActiveWebView();
        if (wv is { CanGoBack: true }) wv.GoBack();
    }

    private void OnForwardClick(object sender, RoutedEventArgs e)
    {
        var wv = GetActiveWebView();
        if (wv is { CanGoForward: true }) wv.GoForward();
    }

    private void OnReloadStopClick(object sender, RoutedEventArgs e)
    {
        var wv = GetActiveWebView();
        if (wv?.CoreWebView2 == null || _activeTab == null) return;

        if (_activeTab.IsLoading)
        {
            wv.CoreWebView2.Stop();
        }
        else if (_activeTab.Url == "about:blank" && _activeTab.IsPinnedToProject)
        {
            RenderCurrentDocumentOrProject();
        }
        else
        {
            wv.CoreWebView2.Reload();
        }
    }

    private void OnHomeClick(object sender, RoutedEventArgs e)
    {
        var targetTab = _tabs.FirstOrDefault(t => t.IsPinnedToProject) ?? _activeTab;
        if (targetTab == null) return;
        SelectTab(targetTab);
        _lastNavigatedRouteUrl = string.Empty;
        RenderCurrentDocumentOrProject();
    }

    private void OnAddressKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            NavigateToUrl(AddressTextBox.Text);
            GetActiveWebView()?.Focus();
        }
    }

    private void OnAddressGotFocus(object sender, RoutedEventArgs e)
    {
        AddressTextBox.SelectAll();
    }

    private void OnRoutesDropdownClick(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();

        if (_currentProfile != null && _currentProfile.DiscoveredRoutes.Count > 0)
        {
            var header = new MenuItem { Header = $"Project Routes ({_currentProfile.DisplayName})", IsEnabled = false };
            menu.Items.Add(header);

            foreach (var route in _currentProfile.DiscoveredRoutes)
            {
                var item = new MenuItem { Header = $"  {route}" };
                item.Click += (_, _) =>
                {
                    if (!string.IsNullOrEmpty(_devServerManager.ActiveBaseUrl))
                        NavigateToUrl(_devServerManager.ActiveBaseUrl.TrimEnd('/') + route);
                    else
                        NavigateToUrl(route);
                };
                menu.Items.Add(item);
            }

            menu.Items.Add(new Separator());
        }

        var bmHeader = new MenuItem { Header = "Bookmarks", IsEnabled = false };
        menu.Items.Add(bmHeader);
        foreach (var (title, url) in _bookmarks)
        {
            var item = new MenuItem { Header = $"★ {title}  ({url})" };
            item.Click += (_, _) => NavigateToUrl(url);
            menu.Items.Add(item);
        }

        menu.PlacementTarget = BtnRoutesDropdown;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void OnToggleBookmarkClick(object sender, RoutedEventArgs e)
    {
        if (_activeTab == null || string.IsNullOrWhiteSpace(_activeTab.Url) || _activeTab.Url == "about:blank")
            return;

        var url = _activeTab.Url;
        var existing = _bookmarks.FindIndex(b => string.Equals(b.Url, url, StringComparison.OrdinalIgnoreCase));
        if (existing >= 0)
        {
            _bookmarks.RemoveAt(existing);
        }
        else
        {
            _bookmarks.Insert(0, (string.IsNullOrWhiteSpace(_activeTab.Title) ? url : _activeTab.Title, url));
        }
        UpdateBookmarkButtonState(url);
    }

    private void OnToggleFindBarClick(object sender, RoutedEventArgs e)
    {
        bool open = BtnFindInPage.IsChecked == true;
        FindInPageBar.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (open)
        {
            FindInPageInput.Focus();
            FindInPageInput.SelectAll();
        }
    }

    private void OnCloseFindBarClick(object sender, RoutedEventArgs e)
    {
        BtnFindInPage.IsChecked = false;
        FindInPageBar.Visibility = Visibility.Collapsed;
    }

    private async void FindInPage(bool backwards)
    {
        var query = FindInPageInput.Text;
        if (string.IsNullOrEmpty(query)) return;

        var escaped = JsonSerializer.Serialize(query);
        var backLiteral = backwards ? "true" : "false";
        await EvaluateJavaScriptAsync($"window.find({escaped}, false, {backLiteral}, true, false, true, false)");
    }

    private void OnFindInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            FindInPage((Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            OnCloseFindBarClick(sender, e);
            e.Handled = true;
        }
    }

    private void OnFindNextClick(object sender, RoutedEventArgs e) => FindInPage(false);
    private void OnFindPrevClick(object sender, RoutedEventArgs e) => FindInPage(true);

    private void OnToggleColorSchemeClick(object sender, RoutedEventArgs e)
    {
        _colorSchemeMode = (_colorSchemeMode + 1) % 3;
        BtnColorScheme.Content = _colorSchemeMode switch { 1 => "🌙", 2 => "☀️", _ => "🌓" };
        BtnColorScheme.ToolTip = _colorSchemeMode switch
        {
            1 => "Color Scheme: Forced Dark (prefers-color-scheme: dark)",
            2 => "Color Scheme: Forced Light (prefers-color-scheme: light)",
            _ => "Color Scheme: Auto"
        };

        foreach (var wv in _tabWebViews.Values)
        {
            if (wv.CoreWebView2 != null) ApplyColorSchemeToWebView(wv.CoreWebView2);
        }
    }

    private void ApplyColorSchemeToWebView(CoreWebView2 core)
    {
        try
        {
            core.Profile.PreferredColorScheme = _colorSchemeMode switch
            {
                1 => CoreWebView2PreferredColorScheme.Dark,
                2 => CoreWebView2PreferredColorScheme.Light,
                _ => CoreWebView2PreferredColorScheme.Auto
            };
        }
        catch { }
    }

    private async void OnScreenshotClick(object sender, RoutedEventArgs e)
    {
        var wv = GetActiveWebView();
        if (wv?.CoreWebView2 == null) return;

        var dlg = new SaveFileDialog
        {
            Title = "Save Browser Screenshot",
            Filter = "PNG Image (*.png)|*.png",
            FileName = $"recluse-preview-{DateTime.Now:yyyyMMdd-HHmmss}.png"
        };

        if (dlg.ShowDialog() == true)
        {
            try
            {
                await using var fs = File.Create(dlg.FileName);
                await wv.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, fs);
                EmitBrowserConsole(ConsoleLogLevel.Info, $"Saved screenshot to {dlg.FileName}", "Browser");
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Screenshot failed: {ex.Message}", "Inbuilt Browser", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    private void OnDevToolsClick(object sender, RoutedEventArgs e)
    {
        var wv = GetActiveWebView();
        if (wv?.CoreWebView2 == null) return;
        wv.CoreWebView2.OpenDevToolsWindow();
    }

    private void OnServerStartStopClick(object sender, RoutedEventArgs e)
    {
        if (_currentProfile == null && !string.IsNullOrEmpty(_workspaceRoot))
        {
            RefreshDetectedProfile(_workspaceRoot);
        }
        if (_currentProfile == null)
        {
            MessageBox.Show("Open a project folder or save an HTML file first to launch a Project Server.", "Live Render Engine", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        _lastNavigatedRouteUrl = string.Empty;
        var selectedScript = ScriptSelectorCombo.SelectedItem as PreviewScriptOption;
        _devServerManager.Start(_currentProfile, selectedScript);
    }

    private void OnServerStopClick(object sender, RoutedEventArgs e)
    {
        _devServerManager.Stop();
    }

    private void OnHotReloadClick(object sender, RoutedEventArgs e)
    {
        _devServerManager.SendHotReload(fullRestart: false);
    }

    private void OnScriptSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isSuppressingScriptChange || _currentProfile == null) return;
        if (ScriptSelectorCombo.SelectedItem is PreviewScriptOption option)
        {
            _lastNavigatedRouteUrl = string.Empty;
            _devServerManager.Start(_currentProfile, option);
        }
    }

    private void OnToggleServerLogsClick(object sender, RoutedEventArgs e)
    {
        ServerLogDrawer.Visibility = BtnServerLogs.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnClearServerLogsClick(object sender, RoutedEventArgs e) => ServerLogsTextBox.Clear();

    private void OnCloseServerLogsClick(object sender, RoutedEventArgs e)
    {
        BtnServerLogs.IsChecked = false;
        ServerLogDrawer.Visibility = Visibility.Collapsed;
    }

    private void OnPresetChanged(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton btn || btn.Tag is not string tag) return;

        if (tag == "Full")
        {
            ViewportBorder.HorizontalAlignment = HorizontalAlignment.Stretch;
            ViewportBorder.VerticalAlignment = VerticalAlignment.Stretch;
            ViewportBorder.Width = double.NaN;
            ViewportBorder.Height = double.NaN;
            ViewportBorder.BorderThickness = new Thickness(0);
            BtnRotateViewport.Visibility = Visibility.Collapsed;
            ViewportSizeLabel.Text = "";
        }
        else
        {
            var parts = tag.Split('x');
            if (parts.Length == 2 && double.TryParse(parts[0], out var w) && double.TryParse(parts[1], out var h))
            {
                ViewportBorder.HorizontalAlignment = HorizontalAlignment.Center;
                ViewportBorder.VerticalAlignment = VerticalAlignment.Center;
                ViewportBorder.Width = w;
                ViewportBorder.Height = h;
                ViewportBorder.BorderThickness = new Thickness(1);
                BtnRotateViewport.Visibility = Visibility.Visible;
                ViewportSizeLabel.Text = $"{(int)w}×{(int)h}";
            }
        }
    }

    private void OnRotateViewportClick(object sender, RoutedEventArgs e)
    {
        if (double.IsNaN(ViewportBorder.Width) || double.IsNaN(ViewportBorder.Height)) return;
        var w = ViewportBorder.Width;
        var h = ViewportBorder.Height;
        ViewportBorder.Width = h;
        ViewportBorder.Height = w;
        ViewportSizeLabel.Text = $"{(int)h}×{(int)w}";
    }

    private void ApplyZoom(double zoom)
    {
        _zoomFactor = Math.Clamp(zoom, 0.5, 2.0);
        BtnZoomReset.Content = $"{(int)Math.Round(_zoomFactor * 100)}%";
        var wv = GetActiveWebView();
        if (wv != null) wv.ZoomFactor = _zoomFactor;
    }

    private void OnZoomOutClick(object sender, RoutedEventArgs e) => ApplyZoom(_zoomFactor - 0.1);
    private void OnZoomInClick(object sender, RoutedEventArgs e) => ApplyZoom(_zoomFactor + 0.1);
    private void OnZoomResetClick(object sender, RoutedEventArgs e) => ApplyZoom(1.0);

    private void OnExternalBrowserClick(object sender, RoutedEventArgs e)
    {
        var url = _activeTab?.Url;
        if (!string.IsNullOrEmpty(url) && (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
                return;
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Failed to open external browser: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
        }

        if (!string.IsNullOrEmpty(_currentFilePath) && File.Exists(_currentFilePath))
        {
            Process.Start(new ProcessStartInfo { FileName = _currentFilePath, UseShellExecute = true });
        }
        else if (!string.IsNullOrEmpty(_pendingContent))
        {
            var tempFile = Path.Combine(Path.GetTempPath(), "recluse_preview.html");
            var html = _pendingIsMarkdown
                ? LivePreviewBridge.MarkdownToHtml(_pendingContent, _currentFilePath, ThemeColors)
                : LivePreviewBridge.PrepareHtmlContent(_pendingContent, _currentFilePath);
            File.WriteAllText(tempFile, html);
            Process.Start(new ProcessStartInfo { FileName = tempFile, UseShellExecute = true });
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();

    private async void OnRetryInitClick(object sender, RoutedEventArgs e) => await EnsureWebViewInitializedAsync();

    private void ShowStatus(string message, bool showError)
    {
        StatusMessageText.Text = message;
        StatusActionBtn.Visibility = showError ? Visibility.Visible : Visibility.Collapsed;
        StatusOverlay.Visibility = Visibility.Visible;
    }

    private void HideStatus() => StatusOverlay.Visibility = Visibility.Collapsed;

    private string BuildStartingServerHtml(ProjectPreviewProfile profile)
    {
        var bg = ThemeColors?.BgPrimary ?? "#1E1E1E";
        var fg = ThemeColors?.FgPrimary ?? "#D4D4D4";
        var accent = ThemeColors?.Accent ?? "#007ACC";
        return $$"""
        <!DOCTYPE html>
        <html>
        <head><meta charset="utf-8"><style>
          body { margin:0; height:100vh; display:flex; align-items:center; justify-content:center;
                 background:{{bg}}; color:{{fg}}; font-family:-apple-system,BlinkMacSystemFont,'Segoe UI',sans-serif; }
          .card { text-align:center; padding:32px; border:1px solid rgba(255,255,255,0.12); border-radius:12px; max-width:440px; }
          .spinner { width:36px; height:36px; border:3px solid rgba(255,255,255,0.12); border-top-color:{{accent}};
                     border-radius:50%; margin:0 auto 16px; animation:spin .8s linear infinite; }
          @keyframes spin { to { transform:rotate(360deg); } }
          code { background:rgba(255,255,255,0.08); padding:3px 7px; border-radius:5px; font-size:12px; }
        </style></head>
        <body>
          <div class="card">
            <div class="spinner"></div>
            <h2 style="margin:0 0 8px">{{WebUtility.HtmlEncode(profile.Icon)}} Launching {{WebUtility.HtmlEncode(profile.DisplayName)}}</h2>
            <p style="opacity:.8;margin:0 0 12px;font-size:13px">Starting project dev server and waiting for ready URL...</p>
            <code>{{WebUtility.HtmlEncode(profile.Command + " " + profile.Arguments)}}</code>
          </div>
        </body>
        </html>
        """;
    }

    private string BuildStartPageHtml()
    {
        var bg = ThemeColors?.BgPrimary ?? "#121216";
        var card = ThemeColors?.BgSecondary ?? "#1E1E24";
        var fg = ThemeColors?.FgPrimary ?? "#E4E4E7";
        var accent = ThemeColors?.Accent ?? "#38BDF8";
        var serverLink = !string.IsNullOrEmpty(_devServerManager.ActiveBaseUrl)
            ? $"<a class='chip' href='{WebUtility.HtmlEncode(_devServerManager.ActiveBaseUrl)}'>⚡ Active Project ({WebUtility.HtmlEncode(_devServerManager.ActiveBaseUrl)})</a>"
            : "";

        return $$"""
        <!DOCTYPE html>
        <html>
        <head><meta charset="utf-8"><title>RecluseEdit Browser</title><style>
          body { margin:0; min-height:100vh; display:flex; align-items:center; justify-content:center;
                 background:{{bg}}; color:{{fg}}; font-family:-apple-system,BlinkMacSystemFont,'Segoe UI',sans-serif; }
          .wrap { text-align:center; padding:32px; max-width:560px; }
          .chips { display:flex; flex-wrap:wrap; gap:8px; justify-content:center; margin-top:20px; }
          .chip { text-decoration:none; color:{{fg}}; background:{{card}}; border:1px solid rgba(255,255,255,0.12);
                  padding:8px 14px; border-radius:8px; font-size:13px; transition:border-color .15s; }
          .chip:hover { border-color:{{accent}}; }
        </style></head>
        <body>
          <div class="wrap">
            <h1 style="margin:0 0 8px;font-size:24px;">🌐 RecluseEdit Chromium Browser</h1>
            <p style="opacity:.75;margin:0;font-size:13px;">Enter any URL, <code>localhost:port</code>, or project route like <code>/dashboard</code> in the address bar above.</p>
            <div class="chips">
              {{serverLink}}
              <a class="chip" href="https://developer.mozilla.org">📘 MDN Docs</a>
              <a class="chip" href="https://caniuse.com">🧪 Can I Use</a>
              <a class="chip" href="http://localhost:5050/api/health">🌐 Mock Server (:5050)</a>
            </div>
          </div>
        </body>
        </html>
        """;
    }

    public void Shutdown()
    {
        _debounceTimer.Stop();
        _devServerManager.Dispose();

        foreach (var wv in _tabWebViews.Values)
        {
            try { wv.Dispose(); } catch { }
        }
        _tabWebViews.Clear();
        _tabs.Clear();
        _initializedTabIds.Clear();
    }
}
