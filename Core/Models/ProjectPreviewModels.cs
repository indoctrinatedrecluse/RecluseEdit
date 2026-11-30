using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace RecluseEdit.Core.Models;

/// <summary>
/// Detected web/frontend framework or project type for live project rendering.
/// </summary>
public enum ProjectFrameworkKind
{
    StaticWeb,
    Vite,
    React,
    Angular,
    NextJs,
    Nuxt,
    SvelteKit,
    Astro,
    Vue,
    Remix,
    FlutterWeb,
    Laravel,
    Php,
    DotNetWeb,
    Django,
    Flask,
    FastApi,
    Streamlit,
    Rails,
    GoWeb,
    RustTrunk,
    MarkdownDocument,
    Custom
}

/// <summary>
/// Execution state of a project dev server managed by RecluseEdit.
/// </summary>
public enum DevServerState
{
    Stopped,
    Starting,
    Running,
    Error
}

/// <summary>
/// Represents a command option/script available to run a project preview server.
/// </summary>
public sealed class PreviewScriptOption
{
    public string Name { get; init; } = string.Empty;
    public string Command { get; init; } = string.Empty;
    public string Arguments { get; init; } = string.Empty;
    public string DisplayLabel => string.IsNullOrWhiteSpace(Arguments) ? Name : $"{Name} ({Command} {Arguments})";

    public override string ToString() => Name;
}

/// <summary>
/// Describes how a project folder should be served/built and mapped to routes for Live Preview.
/// </summary>
public sealed class ProjectPreviewProfile
{
    public ProjectFrameworkKind Framework { get; set; } = ProjectFrameworkKind.StaticWeb;
    public string DisplayName { get; set; } = "Static Web Project";
    public string Icon { get; set; } = "🌐";
    public string BadgeColor { get; set; } = "#007ACC";
    public string ProjectRoot { get; set; } = string.Empty;
    public string Command { get; set; } = string.Empty;
    public string Arguments { get; set; } = string.Empty;
    public string PackageManager { get; set; } = "built-in";
    public int DefaultPort { get; set; } = 5173;
    public bool UsesBuiltInHttpServer { get; set; }
    public bool SupportsHotReloadKey { get; set; }
    public string HotReloadKey { get; set; } = "r";
    public List<PreviewScriptOption> AvailableScripts { get; } = [];
    public List<string> DiscoveredRoutes { get; } = [];
}

/// <summary>
/// Represents a single tab inside the inbuilt Chromium developer browser.
/// </summary>
public sealed class BrowserTabModel : INotifyPropertyChanged
{
    private string _title = "New Tab";
    private string _url = "about:blank";
    private bool _isLoading;
    private bool _isActive;
    private bool _canGoBack;
    private bool _canGoForward;
    private string _icon = "🌐";
    private bool _isPinnedToProject;

    public Guid Id { get; } = Guid.NewGuid();

    public string Title
    {
        get => _title;
        set { if (_title != value) { _title = value; OnPropertyChanged(); } }
    }

    public string Url
    {
        get => _url;
        set { if (_url != value) { _url = value; OnPropertyChanged(); } }
    }

    public bool IsLoading
    {
        get => _isLoading;
        set { if (_isLoading != value) { _isLoading = value; OnPropertyChanged(); } }
    }

    public bool IsActive
    {
        get => _isActive;
        set { if (_isActive != value) { _isActive = value; OnPropertyChanged(); } }
    }

    public bool CanGoBack
    {
        get => _canGoBack;
        set { if (_canGoBack != value) { _canGoBack = value; OnPropertyChanged(); } }
    }

    public bool CanGoForward
    {
        get => _canGoForward;
        set { if (_canGoForward != value) { _canGoForward = value; OnPropertyChanged(); } }
    }

    public string Icon
    {
        get => _icon;
        set { if (_icon != value) { _icon = value; OnPropertyChanged(); } }
    }

    public bool IsPinnedToProject
    {
        get => _isPinnedToProject;
        set { if (_isPinnedToProject != value) { _isPinnedToProject = value; OnPropertyChanged(); } }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
