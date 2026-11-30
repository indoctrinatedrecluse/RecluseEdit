using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Threading;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using RecluseEdit.Core.Models;
using RecluseEdit.Core.Services;
using RecluseEdit.Core.Services.Licensing;
using RecluseEdit.Sdk;
using RecluseEdit.Sdk.Models;
using RecluseEdit.Sdk.Providers;
using RecluseEdit.UI.Dialogs;
using RecluseEdit.UI.Views;

namespace RecluseEdit;

/// <summary>
/// Interaction logic for MainWindow.xaml
/// </summary>
public partial class MainWindow : Window
{
    public static readonly RoutedUICommand NewFileCommand = new("New File", "NewFile", typeof(MainWindow));
    public static readonly RoutedUICommand OpenFileCommand = new("Open File", "OpenFile", typeof(MainWindow));
    public static readonly RoutedUICommand OpenFolderCommand = new("Open Folder", "OpenFolder", typeof(MainWindow));
    public static readonly RoutedUICommand SaveFileCommand = new("Save File", "SaveFile", typeof(MainWindow));
    public static readonly RoutedUICommand SaveAsFileCommand = new("Save As File", "SaveAsFile", typeof(MainWindow));
    public static readonly RoutedUICommand CloseFileCommand = new("Close File", "CloseFile", typeof(MainWindow));
    public static readonly RoutedUICommand ToggleSidebarCommand = new("Toggle Sidebar", "ToggleSidebar", typeof(MainWindow));
    public static readonly RoutedUICommand ToggleAiChatCommand = new("Toggle AI Chat", "ToggleAiChat", typeof(MainWindow));
    public static readonly RoutedUICommand ToggleTerminalCommand = new("Toggle Terminal", "ToggleTerminal", typeof(MainWindow));
    public static readonly RoutedUICommand FindCommand = new("Find", "Find", typeof(MainWindow));
    public static readonly RoutedUICommand ReplaceCommand = new("Replace", "Replace", typeof(MainWindow));
    public static readonly RoutedUICommand CommandPaletteCommand = new("Command Palette", "CommandPalette", typeof(MainWindow));
    public static readonly RoutedUICommand QuickOpenCommand = new("Quick Open", "QuickOpen", typeof(MainWindow));
    public static readonly RoutedUICommand GoToLineCommand = new("Go to Line", "GoToLine", typeof(MainWindow));
    public static readonly RoutedUICommand ExplorerCommand = new("Explorer", "Explorer", typeof(MainWindow));
    public static readonly RoutedUICommand SourceControlCommand = new("Source Control", "SourceControl", typeof(MainWindow));
    public static readonly RoutedUICommand NewProjectCommand = new("New Project", "NewProject", typeof(MainWindow));
    public static readonly RoutedUICommand FormatDocumentCommand = new("Format Document", "FormatDocument", typeof(MainWindow));
    public static readonly RoutedUICommand ToggleLivePreviewCommand = new("Toggle Live Preview", "ToggleLivePreview", typeof(MainWindow));
    public static readonly RoutedUICommand SelectThemeCommand = new("Select Color Theme", "SelectTheme", typeof(MainWindow));
    public static readonly RoutedUICommand AiCodeReviewCommand = new("AI Code Review", "AiCodeReview", typeof(MainWindow));
    public static readonly RoutedUICommand AiInlinePromptCommand = new("AI Inline Generation", "AiInlinePrompt", typeof(MainWindow));
    public static readonly RoutedUICommand GoToSymbolCommand = new("Go to Symbol", "GoToSymbol", typeof(MainWindow));
    public static readonly RoutedUICommand CheckForUpdatesCommand = new("Check for Updates", "CheckForUpdates", typeof(MainWindow));
    public static readonly RoutedUICommand ToggleZenModeCommand = new("Toggle Zen Mode", "ToggleZenMode", typeof(MainWindow));

    private readonly SyntaxManager _syntaxManager;
    private readonly AutocompleteManager _autocompleteManager;
    private readonly ToolchainManager _toolchainManager;
    private readonly ExtensionManager _extensionManager;
    private readonly DocumentManager _documentManager;
    private readonly WorkspaceManager _workspaceManager;
    private readonly CommandRegistry _commandRegistry;
    private readonly ThemeManager _themeManager = new();
    private readonly DocumentFormattingService _formattingService = new();
    private readonly DiagnosticService _diagnosticService = new();
    private readonly ProjectScaffoldingService _scaffoldingService = new();
    private readonly UpdateService _updateService = new();
    private UpdateCheckResult? _latestUpdateCheckResult;
    private readonly LicenseService _licenseService = new();
    private readonly FileWatcherService _fileWatcherService;
    private (DocumentModel Doc, string DiskContent)? _pendingConflict;
    private bool _formatOnSave = false;
    private bool _isLivePreviewOpen = false;
    private bool _isChordCtrlK = false;
    private DateTime _lastChordCtrlKTime = DateTime.MinValue;
    private bool _extensionsInitialized = false;
    private GridLength _lastPreviewWidth = new(1, GridUnitType.Star);
    private readonly DispatcherTimer _diagnosticsDebounceTimer;
    private CancellationTokenSource? _diagnosticsCts;

    private readonly List<ISidePanelProvider> _registeredSidePanels = [];
    private readonly Dictionary<string, FrameworkElement> _sidePanelViews = [];
    private string? _activeSidePanelId;

    private GridLength _lastSidebarWidth = new(240);
    private GridLength _lastRightPaneWidth = new(380);
    private GridLength _lastBottomPaneHeight = new(220);

    public MainWindow()
    {
        InitializeComponent();

        _syntaxManager = new SyntaxManager();
        _autocompleteManager = new AutocompleteManager();
        _toolchainManager = new ToolchainManager();
        _workspaceManager = new WorkspaceManager();
        _documentManager = new DocumentManager(_syntaxManager);
        _fileWatcherService = new FileWatcherService(() => _documentManager.Documents);
        _fileWatcherService.FileReloaded += OnFileReloadedFromDisk;
        _fileWatcherService.FileConflictDetected += OnFileConflictDetected;
        _fileWatcherService.FileDeletedOnDisk += OnFileDeletedOnDisk;
        var workspaceContext = new WorkspaceContext(_workspaceManager, _documentManager, () => EditorHost.UnderlyingEditor.SelectedText);
        workspaceContext.OnOpenTerminal = (title, exe, args, workDir) =>
        {
            Dispatcher.Invoke(() =>
            {
                ToggleTerminal(true);
                var shell = new RecluseEdit.Core.Models.ShellInfo
                {
                    Id = Guid.NewGuid().ToString("N"),
                    DisplayName = title ?? "Terminal",
                    ExecutablePath = exe ?? "cmd.exe",
                    Arguments = args ?? string.Empty,
                    Icon = "🌐",
                    IsAvailable = true
                };
                TerminalPane.CreateTerminal(shell);
            });
        };
        _extensionManager = new ExtensionManager(
            _syntaxManager, _autocompleteManager, _toolchainManager, workspaceContext, _themeManager,
            allExtensionsUnlocked: () => _licenseService.CurrentLicense.AllExtensionsUnlocked,
            isPaidLicense: () => _licenseService.CurrentLicense.Tier != LicenseTier.Trial);
        _commandRegistry = new CommandRegistry();

        EditorHost.SyntaxManager = _syntaxManager;
        EditorHost.AutocompleteManager = _autocompleteManager;
        CommandPalette.CommandRegistry = _commandRegistry;
        CommandPalette.Closed += () => EditorHost.Focus();

        // Command bindings
        CommandBindings.Add(new CommandBinding(NewFileCommand, (_, _) => CreateNewFile()));
        CommandBindings.Add(new CommandBinding(NewProjectCommand, (_, _) => OpenNewProjectDialog()));
        CommandBindings.Add(new CommandBinding(OpenFileCommand, (_, _) => OpenFileDialog()));
        CommandBindings.Add(new CommandBinding(OpenFolderCommand, (_, _) => OpenFolderDialog()));
        CommandBindings.Add(new CommandBinding(SaveFileCommand, (_, _) => SaveActiveFile()));
        CommandBindings.Add(new CommandBinding(SaveAsFileCommand, (_, _) => SaveActiveFileAs()));
        CommandBindings.Add(new CommandBinding(CloseFileCommand, (_, _) => CloseActiveFile()));
        CommandBindings.Add(new CommandBinding(ToggleSidebarCommand, (_, _) => ToggleSidebar()));
        CommandBindings.Add(new CommandBinding(ToggleAiChatCommand, (_, _) => ToggleRightPane()));
        CommandBindings.Add(new CommandBinding(ToggleTerminalCommand, (_, _) => ToggleTerminal()));
        CommandBindings.Add(new CommandBinding(FindCommand, (_, _) => EditorHost.OpenFind()));
        CommandBindings.Add(new CommandBinding(ReplaceCommand, (_, _) => EditorHost.OpenReplace()));
        CommandBindings.Add(new CommandBinding(CommandPaletteCommand, (_, _) => OpenCommandPalette(">")));
        CommandBindings.Add(new CommandBinding(QuickOpenCommand, (_, _) => OpenCommandPalette("")));
        CommandBindings.Add(new CommandBinding(GoToLineCommand, (_, _) => OpenGoToLine()));
        CommandBindings.Add(new CommandBinding(ExplorerCommand, (_, _) => SwitchSidebarView(true)));
        CommandBindings.Add(new CommandBinding(SourceControlCommand, (_, _) => SwitchSidebarView(false)));
        CommandBindings.Add(new CommandBinding(FormatDocumentCommand, (_, _) => FormatActiveDocument()));
        CommandBindings.Add(new CommandBinding(ToggleLivePreviewCommand, (_, _) => ToggleLivePreview()));
        CommandBindings.Add(new CommandBinding(SelectThemeCommand, (_, _) => OpenThemePickerDialog()));
        CommandBindings.Add(new CommandBinding(AiCodeReviewCommand, (_, _) => PerformAiCodeReview()));
        CommandBindings.Add(new CommandBinding(AiInlinePromptCommand, (_, _) => OpenAiInlinePrompt()));
        CommandBindings.Add(new CommandBinding(GoToSymbolCommand, (_, _) => OpenCommandPalette("@")));
        CommandBindings.Add(new CommandBinding(CheckForUpdatesCommand, (_, _) => OnCheckForUpdatesClick(this, new RoutedEventArgs())));
        CommandBindings.Add(new CommandBinding(ToggleZenModeCommand, (_, _) => ToggleZenMode()));

        PreviewKeyDown += OnWindowPreviewKeyDown;
        _themeManager.ThemeChanged += OnThemeChanged;

        SourceControlPane.FileSelected += OnSourceControlFileSelected;

        InitializeCommandPalette();

        TerminalPane.ClosePaneRequested += () => ToggleTerminal(false);
        LivePreviewPane.ConsoleMessageReceived += (log) => Dispatcher.Invoke(() => WebConsolePane.AddLog(log));
        LivePreviewPane.CloseRequested += () => ToggleLivePreview(false);
        LivePreviewPane.SetWorkspaceContext(_workspaceManager.RootPath, ResolveOpenBuffer);
        WebConsolePane.EvaluateJavaScriptCallback = script => LivePreviewPane.EvaluateJavaScriptAsync(script);

        _diagnosticsDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        _diagnosticsDebounceTimer.Tick += (_, _) =>
        {
            _diagnosticsDebounceTimer.Stop();
            _ = UpdateDiagnosticsAsync();
        };

        EditorHost.MarkdownPreviewRequested += () => ToggleLivePreview(true);
        EditorHost.FormatDocumentRequested += () => FormatActiveDocument();
        EditorHost.AiCodeReviewRequested += () => PerformAiCodeReview();

        ProblemsPane.ProblemNavigated += (diag) => NavigateToProblem(diag);
        ProblemsPane.RefreshRequested += () => _ = UpdateDiagnosticsAsync();

        EditorHost.UnderlyingEditor.TextChanged += (_, _) =>
        {
            if (_isLivePreviewOpen) UpdateLivePreview();
            ScheduleDiagnosticsUpdate();
        };

        // Document events
        _documentManager.ActiveDocumentChanged += OnActiveDocumentChanged;
        _documentManager.DocumentClosed += OnDocumentClosed;

        // Workspace events
        _workspaceManager.WorkspaceChanged += OnWorkspaceChanged;

        TabItemsControl.ItemsSource = _documentManager.Documents;
        CmbLanguage.ItemsSource = _syntaxManager.SupportedLanguages;

        // Initialize extensions, side panels, AI providers, and status bar contributions
        _extensionManager.SidePanelRegistered += OnSidePanelRegistered;
        _extensionManager.SidePanelRequested += panelId => Dispatcher.Invoke(() => ActivateSidePanelById(panelId));
        foreach (var panel in _extensionManager.RegisteredSidePanels)
        {
            OnSidePanelRegistered(panel);
        }

        _extensionManager.StatusBarItemRegistered += OnStatusBarItemRegistered;
        foreach (var item in _extensionManager.RegisteredStatusBarItems)
        {
            OnStatusBarItemRegistered(item);
        }

        _extensionManager.AiProviderRegistered += provider =>
        {
            Dispatcher.Invoke(() =>
            {
                if (EditorHost.InlineAiPromptBar.ActiveProvider == null)
                {
                    EditorHost.InlineAiPromptBar.ActiveProvider = provider;
                }
            });
        };

        // ── License & Extension initialization ────────────────────────────────
        // License must be fully initialized before extensions load, so the
        // extension gate delegate (allExtensionsUnlocked) reads the correct
        // license state instead of the default Unlicensed placeholder.
        _licenseService.LicenseChanged += OnLicenseChanged;

        async Task InitializeLicenseAndExtensionsAsync()
        {
            await _licenseService.InitializeAsync();
            _extensionManager.ExtensionsChanged += UpdateExtensionsStatus;
            await _extensionManager.InitializeAsync();
            _toolchainManager.ToolchainStatusChanged += UpdateExtensionsStatus;
            UpdateExtensionsStatus();
            _extensionsInitialized = true;
        }

        _ = InitializeLicenseAndExtensionsAsync();

        // Immediately populate toolchain state from persistent cache if available (<2ms)
        var cachedToolchains = _toolchainManager.CacheService.LoadCache();
        if (cachedToolchains != null)
        {
            _ = _toolchainManager.InitializeWithCacheAsync(forceRefresh: false);
        }

        Loaded += OnWindowLoaded;

        // Create default initial document
        CreateNewFile();

        // Load persisted theme preference
        _themeManager.LoadPersistedTheme();
    }

    private void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        // Defer toolchain checks to background thread after UI is fully responsive
        _ = Task.Run(async () =>
        {
            await Task.Delay(1500);
            await _toolchainManager.InitializeWithCacheAsync();
        });

        // Defer non-intrusive update check in background
        _ = Task.Run(async () =>
        {
            await Task.Delay(3000);
            await CheckForUpdatesInBackgroundAsync();
        });
    }

    private void UpdateExtensionsStatus()
    {
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
        {
            var extCount = _extensionManager.LoadedExtensions.Count;
            if (_toolchainManager.HasIssues)
            {
                StatusExtensions.Text = $"Extensions: {extCount} (⚠️ Toolchains)";
                StatusExtensions.ToolTip = "One or more compiler/toolchain prerequisites require attention. Click to inspect.";
            }
            else
            {
                StatusExtensions.Text = $"Extensions: {extCount}";
                StatusExtensions.ToolTip = "Click to manage extensions and compilers";
            }
        });
    }

    #region Workspace Explorer Handling

    private void OpenFolderDialog()
    {
        var dlg = new OpenFolderDialog
        {
            Title = "Select Workspace Folder"
        };

        if (dlg.ShowDialog(this) == true)
        {
            _workspaceManager.OpenWorkspace(dlg.FolderName);
            StatusMessage.Text = $"Opened workspace: {Path.GetFileName(dlg.FolderName)}";
        }
    }

    private void OnWorkspaceChanged()
    {
        if (_workspaceManager.HasWorkspace && _workspaceManager.RootItem != null)
        {
            TxtWorkspaceName.Text = Path.GetFileName(_workspaceManager.RootPath)?.ToUpperInvariant() ?? "EXPLORER";
            WorkspaceTreeView.ItemsSource = _workspaceManager.RootItem.Children;
            TerminalPane.SetWorkingDirectory(_workspaceManager.RootPath);

            SourceControlPane.WorkspacePath = _workspaceManager.RootPath;
            EditorHost.WorkspacePath = _workspaceManager.RootPath;
            LivePreviewPane.SetWorkspaceContext(_workspaceManager.RootPath, ResolveOpenBuffer);
            TxtTitleBarSearch.Text = $"{Path.GetFileName(_workspaceManager.RootPath)} — Search files or commands";
            _ = EditorHost.RefreshGitDiffAsync();

            // Ensure sidebar is visible
            if (ColSidebar.Width.Value == 0)
            {
                ToggleSidebar();
            }
        }
        else
        {
            TxtWorkspaceName.Text = "EXPLORER";
            WorkspaceTreeView.ItemsSource = null;
            SourceControlPane.WorkspacePath = null;
            EditorHost.WorkspacePath = null;
            LivePreviewPane.SetWorkspaceContext(null, ResolveOpenBuffer);
            TxtTitleBarSearch.Text = "RecluseEdit — Search files or commands";
            _ = EditorHost.RefreshGitDiffAsync();
        }
    }

    private void OnRefreshWorkspaceClick(object sender, RoutedEventArgs e)
    {
        _workspaceManager.RefreshWorkspace();
        StatusMessage.Text = "Workspace refreshed";
    }

    private void OnWorkspaceTreeDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (WorkspaceTreeView.SelectedItem is FileSystemItem item && !item.IsDirectory)
        {
            try
            {
                var doc = _documentManager.OpenDocument(item.FullPath);
                StatusMessage.Text = $"Opened {doc.FileName}";
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Failed to open file:\n{ex.Message}", "RecluseEdit", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    private void OnWorkspaceItemSelectionChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        // Highlight status or file preview if needed
    }

    private void ToggleSidebar()
    {
        if (ColSidebar.Width.Value > 0)
        {
            _lastSidebarWidth = ColSidebar.Width;
            ColSidebar.MinWidth = 0;
            ColSidebar.Width = new GridLength(0);
            Splitter.Visibility = Visibility.Collapsed;
            MenuSidebar.IsChecked = false;
        }
        else
        {
            ColSidebar.MinWidth = 140;
            ColSidebar.Width = _lastSidebarWidth.Value > 50 ? _lastSidebarWidth : new GridLength(240);
            Splitter.Visibility = Visibility.Visible;
            MenuSidebar.IsChecked = true;
        }
    }

    private void OnToggleSidebarClick(object sender, RoutedEventArgs e) => ToggleSidebar();

    private void OnActivityExplorerClick(object sender, RoutedEventArgs e) => SwitchSidebarView(true);
    private void OnActivitySourceControlClick(object sender, RoutedEventArgs e) => SwitchSidebarView(false);
    private void OnMenuExplorerClick(object sender, RoutedEventArgs e) => SwitchSidebarView(true);
    private void OnMenuSourceControlClick(object sender, RoutedEventArgs e) => SwitchSidebarView(false);

    public void SwitchSidebarView(bool showExplorer)
    {
        if (ColSidebar.Width.Value <= 10)
        {
            ColSidebar.MinWidth = 140;
            ColSidebar.Width = _lastSidebarWidth.Value > 50 ? _lastSidebarWidth : new GridLength(240);
            Splitter.Visibility = Visibility.Visible;
            MenuSidebar.IsChecked = true;
        }

        if (showExplorer)
        {
            ViewExplorer.Visibility = Visibility.Visible;
            SourceControlPane.Visibility = Visibility.Collapsed;
            BtnActivityExplorer.Tag = "Active";
            BtnActivitySourceControl.Tag = null;
            BtnActivityExplorer.Background = (Brush)FindResource("BgSecondary");
            BtnActivitySourceControl.Background = Brushes.Transparent;
        }
        else
        {
            ViewExplorer.Visibility = Visibility.Collapsed;
            SourceControlPane.Visibility = Visibility.Visible;
            BtnActivityExplorer.Background = Brushes.Transparent;
            BtnActivityExplorer.Tag = null;
            BtnActivitySourceControl.Tag = "Active";
            BtnActivitySourceControl.Background = (Brush)FindResource("BgSecondary");
            SourceControlPane.WorkspacePath = _workspaceManager.RootPath;
        }
    }

    private void OnSourceControlFileSelected(string relativePath)
    {
        if (string.IsNullOrEmpty(_workspaceManager.RootPath)) return;
        string fullPath = Path.Combine(_workspaceManager.RootPath, relativePath);
        if (File.Exists(fullPath))
        {
            try
            {
                var doc = _documentManager.OpenDocument(fullPath);
                StatusMessage.Text = $"Opened {doc.FileName}";
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Failed to open file:\n{ex.Message}", "RecluseEdit", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    public void ToggleRightPane()
    {
        if (ColRightPane.Width.Value > 0)
        {
            _lastRightPaneWidth = ColRightPane.Width;
            ColRightPane.MinWidth = 0;
            ColRightPane.Width = new GridLength(0);
            RightSplitter.Visibility = Visibility.Collapsed;
            RightPaneBorder.Visibility = Visibility.Collapsed;
            MenuRightPane.IsChecked = false;
            BtnToggleAiChat.IsChecked = false;
        }
        else
        {
            ColRightPane.MinWidth = 260;
            ColRightPane.Width = _lastRightPaneWidth.Value > 100 ? _lastRightPaneWidth : new GridLength(380);
            RightSplitter.Visibility = Visibility.Visible;
            RightPaneBorder.Visibility = Visibility.Visible;
            MenuRightPane.IsChecked = true;
            BtnToggleAiChat.IsChecked = true;
        }
    }

    private void OnToggleAiChatClick(object sender, RoutedEventArgs e) => ToggleRightPane();

    private void OnCloseRightPaneClick(object sender, RoutedEventArgs e)
    {
        if (ColRightPane.Width.Value > 0)
        {
            ToggleRightPane();
        }
    }

    public void ToggleTerminal(bool? forceState = null)
    {
        var shouldOpen = forceState ?? (RowTerminalPane.Height.Value == 0 || TerminalPane.Visibility == Visibility.Collapsed);

        if (!shouldOpen)
        {
            _lastBottomPaneHeight = RowTerminalPane.Height.Value > 50 ? RowTerminalPane.Height : _lastBottomPaneHeight;
            RowTerminalPane.MinHeight = 0;
            RowTerminalPane.Height = new GridLength(0);
            RowTerminalSplitter.Height = new GridLength(0);
            TerminalSplitter.Visibility = Visibility.Collapsed;
            TerminalPane.Visibility = Visibility.Collapsed;
            MenuTerminal.IsChecked = false;
            BtnToggleTerminal.IsChecked = false;
        }
        else
        {
            RowTerminalPane.MinHeight = 100;
            RowTerminalPane.Height = _lastBottomPaneHeight.Value > 80 ? _lastBottomPaneHeight : new GridLength(220);
            RowTerminalSplitter.Height = GridLength.Auto;
            TerminalSplitter.Visibility = Visibility.Visible;
            TerminalPane.Visibility = Visibility.Visible;
            MenuTerminal.IsChecked = true;
            BtnToggleTerminal.IsChecked = true;

            if (TerminalPane.TerminalCount == 0)
            {
                TerminalPane.CreateTerminal();
            }
            TerminalPane.FocusInput();
        }
    }

    private void OnToggleTerminalClick(object sender, RoutedEventArgs e) => ToggleTerminal();
    private void OnToolbarTerminalClick(object sender, RoutedEventArgs e) => ToggleTerminal();

    #region Zen Mode Handling

    private bool _isZenMode = false;
    private GridLength _zenSavedColActivityBar;
    private GridLength _zenSavedColSidebar;
    private GridLength _zenSavedColSplitter;
    private GridLength _zenSavedColRightSplitter;
    private GridLength _zenSavedColRightPane;
    private GridLength _zenSavedRowTerminalPane;
    private Visibility _zenSavedMenuVisibility;
    private Visibility _zenSavedToolbarVisibility;
    private Visibility _zenSavedStatusBarVisibility;

    public void ToggleZenMode()
    {
        if (_isZenMode)
        {
            ExitZenMode();
        }
        else
        {
            EnterZenMode();
        }
    }

    private void EnterZenMode()
    {
        _isZenMode = true;

        // Save current layout states
        _zenSavedColActivityBar = ColActivityBar.Width;
        _zenSavedColSidebar = ColSidebar.Width;
        _zenSavedColSplitter = ColSplitter.Width;
        _zenSavedColRightSplitter = ColRightSplitter.Width;
        _zenSavedColRightPane = ColRightPane.Width;
        _zenSavedRowTerminalPane = RowTerminalPane.Height;
        _zenSavedMenuVisibility = MainMenu.Visibility;
        _zenSavedToolbarVisibility = MainToolbar.Visibility;
        _zenSavedStatusBarVisibility = MainStatusBar.Visibility;

        // Collapse all distractions
        ColActivityBar.Width = new GridLength(0);
        ColSidebar.Width = new GridLength(0);
        ColSidebar.MinWidth = 0;
        ColSplitter.Width = new GridLength(0);
        Splitter.Visibility = Visibility.Collapsed;

        ColRightPane.Width = new GridLength(0);
        ColRightPane.MinWidth = 0;
        ColRightSplitter.Width = new GridLength(0);
        RightSplitter.Visibility = Visibility.Collapsed;
        RightPaneBorder.Visibility = Visibility.Collapsed;

        RowTerminalPane.Height = new GridLength(0);
        RowTerminalPane.MinHeight = 0;
        TerminalSplitter.Visibility = Visibility.Collapsed;
        TerminalPane.Visibility = Visibility.Collapsed;

        MainMenu.Visibility = Visibility.Collapsed;
        MainToolbar.Visibility = Visibility.Collapsed;
        MainStatusBar.Visibility = Visibility.Collapsed;

        ZenModeExitBanner.Visibility = Visibility.Visible;
        EditorHost.Margin = new Thickness(80, 0, 80, 0);

        StatusMessage.Text = "Zen Mode activated (press Esc to exit)";
    }

    public void ExitZenMode()
    {
        if (!_isZenMode) return;
        _isZenMode = false;

        ColActivityBar.Width = _zenSavedColActivityBar;
        ColSidebar.MinWidth = 140;
        ColSidebar.Width = _zenSavedColSidebar;
        ColSplitter.Width = _zenSavedColSplitter;
        Splitter.Visibility = _zenSavedColSidebar.Value > 0 ? Visibility.Visible : Visibility.Collapsed;

        ColRightPane.MinWidth = 260;
        ColRightPane.Width = _zenSavedColRightPane;
        ColRightSplitter.Width = _zenSavedColRightSplitter;
        RightSplitter.Visibility = _zenSavedColRightPane.Value > 0 ? Visibility.Visible : Visibility.Collapsed;
        RightPaneBorder.Visibility = _zenSavedColRightPane.Value > 0 ? Visibility.Visible : Visibility.Collapsed;

        RowTerminalPane.MinHeight = _zenSavedRowTerminalPane.Value > 0 ? 100 : 0;
        RowTerminalPane.Height = _zenSavedRowTerminalPane;
        TerminalSplitter.Visibility = _zenSavedRowTerminalPane.Value > 0 ? Visibility.Visible : Visibility.Collapsed;
        TerminalPane.Visibility = _zenSavedRowTerminalPane.Value > 0 ? Visibility.Visible : Visibility.Collapsed;

        MainMenu.Visibility = _zenSavedMenuVisibility;
        MainToolbar.Visibility = _zenSavedToolbarVisibility;
        MainStatusBar.Visibility = _zenSavedStatusBarVisibility;

        ZenModeExitBanner.Visibility = Visibility.Collapsed;
        EditorHost.Margin = new Thickness(0);

        StatusMessage.Text = "Exited Zen Mode";
    }

    private void OnToggleZenModeClick(object sender, RoutedEventArgs e) => ToggleZenMode();
    private void OnExitZenModeClick(object sender, RoutedEventArgs e) => ExitZenMode();

    #endregion

    private void OnSidePanelRegistered(ISidePanelProvider panel)
    {
        Dispatcher.Invoke(() =>
        {
            if (_registeredSidePanels.Any(p => p.Id == panel.Id)) return;
            _registeredSidePanels.Add(panel);

            var tabBtn = new Button
            {
                Style = (Style)FindResource("ToolbarButtonStyle"),
                Content = $"{panel.Icon ?? "⚡"} {panel.Title}",
                Padding = new Thickness(8, 3, 8, 3),
                Margin = new Thickness(2, 0, 2, 0),
                Tag = panel
            };
            tabBtn.Click += (s, e) => ActivateSidePanel(panel);
            RightPaneTabs.Children.Add(tabBtn);

            if (_registeredSidePanels.Count == 1 || _activeSidePanelId == null)
            {
                ActivateSidePanel(panel);
            }
        });
    }

    private void ActivateSidePanel(ISidePanelProvider panel)
    {
        _activeSidePanelId = panel.Id;
        if (!_sidePanelViews.TryGetValue(panel.Id, out var view))
        {
            view = panel.CreateView(_extensionManager.WorkspaceContext);
            _sidePanelViews[panel.Id] = view;
        }
        RightPaneHost.Content = view;

        foreach (var child in RightPaneTabs.Children)
        {
            if (child is Button btn && btn.Tag is ISidePanelProvider p)
            {
                btn.Background = p.Id == panel.Id ? (Brush)FindResource("BgSecondary") : Brushes.Transparent;
            }
        }

        if (ColRightPane.Width.Value < 100)
        {
            ColRightPane.MinWidth = 260;
            ColRightPane.Width = _lastRightPaneWidth.Value > 100 ? _lastRightPaneWidth : new GridLength(380);
            RightSplitter.Visibility = Visibility.Visible;
            RightPaneBorder.Visibility = Visibility.Visible;
            MenuRightPane.IsChecked = true;
            BtnToggleAiChat.IsChecked = true;
        }
    }

    public void ActivateSidePanelById(string panelId)
    {
        var panel = _registeredSidePanels.FirstOrDefault(p => p.Id == panelId);
        if (panel != null)
        {
            ActivateSidePanel(panel);
        }
    }

    private readonly Dictionary<string, FrameworkElement> _statusBarUiElements = [];

    private void OnStatusBarItemRegistered(IStatusBarItem item)
    {
        Dispatcher.Invoke(() =>
        {
            if (_statusBarUiElements.ContainsKey(item.Id))
                return;

            var container = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 0, 4, 0),
                Cursor = item.OnClick != null ? Cursors.Hand : Cursors.Arrow,
                Visibility = item.IsVisible ? Visibility.Visible : Visibility.Collapsed,
                ToolTip = item.Tooltip
            };

            var sep = new TextBlock
            {
                Text = "|",
                Opacity = 0.5,
                Margin = new Thickness(0, 0, 8, 0),
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center
            };

            var textBlock = new TextBlock
            {
                Text = item.Text,
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center
            };

            if (item.Alignment == StatusBarAlignment.Right)
            {
                container.Children.Add(textBlock);
                container.Children.Add(sep);
            }
            else
            {
                container.Children.Add(sep);
                container.Children.Add(textBlock);
            }

            if (item.OnClick != null)
            {
                container.MouseLeftButtonDown += (_, _) => item.OnClick?.Invoke();
            }

            void UpdateUi()
            {
                Dispatcher.Invoke(() =>
                {
                    textBlock.Text = item.Text;
                    container.ToolTip = item.Tooltip;
                    container.Visibility = item.IsVisible ? Visibility.Visible : Visibility.Collapsed;
                    container.Cursor = item.OnClick != null ? Cursors.Hand : Cursors.Arrow;
                });
            }

            item.Changed += (_, _) => UpdateUi();

            _statusBarUiElements[item.Id] = container;

            var parent = item.Alignment == StatusBarAlignment.Left ? LeftStatusBarContributions : RightStatusBarContributions;
            parent.Children.Add(container);
        });
    }

    #endregion

    #region Document Lifecycle Actions

    private void CreateNewFile()
    {
        var doc = _documentManager.CreateNewDocument();
        StatusMessage.Text = $"Created {doc.FileName}";
    }

    private void OpenFileDialog()
    {
        var dlg = new OpenFileDialog
        {
            Filter = "All Supported Files (*.html;*.css;*.js;*.ts;*.vue;*.svelte;*.astro;*.sql;*.http;*.rest;*.rs;*.toml;*.json;*.xml;*.xaml;*.cs;*.md;*.dart;*.php;*.rb;*.erb;*.py;*.jinja;*.blade.php;*.go;*.graphql;*.lua;*.ps1;*.sh;*.txt)|*.html;*.htm;*.xhtml;*.css;*.scss;*.less;*.js;*.mjs;*.cjs;*.ts;*.mts;*.cts;*.jsx;*.tsx;*.vue;*.svelte;*.astro;*.sql;*.http;*.rest;*.rs;*.toml;*.json;*.jsonc;*.xml;*.xaml;*.svg;*.config;*.csproj;*.props;*.targets;*.axaml;*.cs;*.md;*.markdown;*.dart;*.php;*.phtml;*.rb;*.rake;*.gemspec;*.ru;Gemfile;Rakefile;*.erb;*.html.erb;*.py;*.pyw;*.pyi;*.pyd;*.jinja;*.jinja2;*.j2;*.html.jinja;*.djhtml;*.blade.php;artisan;*.go;*.mod;*.work;go.mod;go.work;go.sum;*.gotmpl;*.gohtml;*.graphql;*.gql;*.lua;*.ps1;*.psm1;*.sh;*.bash;*.txt;*.log|" +
                     "Frontend Components (*.vue;*.svelte;*.astro;*.jsx;*.tsx)|*.vue;*.svelte;*.astro;*.jsx;*.tsx|" +
                     "Database & REST API (*.sql;*.http;*.rest;*.graphql)|*.sql;*.http;*.rest;*.graphql;*.gql|" +
                     "Rust & Systems (*.rs;*.toml;*.lua;*.ps1;*.sh)|*.rs;*.toml;*.lua;*.ps1;*.psm1;*.sh;*.bash|" +
                     "Go Source & Modules (*.go;*.mod;*.work;go.mod)|*.go;*.mod;*.work;go.mod;go.work;go.sum;*.gotmpl;*.gohtml|" +
                     "Laravel Blade Templates (*.blade.php)|*.blade.php|" +
                     "Python & Web Templates (*.py;*.pyw;*.jinja;*.jinja2)|*.py;*.pyw;*.pyi;*.pyd;*.jinja;*.jinja2;*.j2;*.html.jinja;*.djhtml|" +
                     "Web & Script Files (*.html;*.css;*.js;*.ts;*.jsx;*.tsx;*.json)|*.html;*.htm;*.xhtml;*.css;*.scss;*.less;*.js;*.mjs;*.cjs;*.ts;*.mts;*.cts;*.jsx;*.tsx;*.json;*.jsonc|" +
                     "React & GraphQL (*.jsx;*.tsx;*.graphql;*.gql)|*.jsx;*.tsx;*.graphql;*.gql|" +
                     "Angular Templates & Code (*.component.html;*.component.ts)|*.component.html;*.component.ts;*.service.ts;*.directive.ts;*.pipe.ts;*.guard.ts|" +
                     "Flutter & Dart (*.dart)|*.dart|" +
                     "PHP Scripts (*.php;*.phtml)|*.php;*.phtml;*.php3;*.php4;*.php5;*.php8|" +
                     "Ruby & Rails (*.rb;*.rake;*.erb)|*.rb;*.rake;*.gemspec;*.ru;Gemfile;Rakefile;*.erb;*.html.erb|" +
                     "C# & XAML (*.cs;*.xaml;*.xml)|*.cs;*.xaml;*.xml;*.csproj;*.props;*.targets;*.axaml;*.config|" +
                     "Markdown & Documents (*.md;*.txt)|*.md;*.markdown;*.txt;*.log|" +
                     "All Files (*.*)|*.*",
            Multiselect = true
        };

        if (dlg.ShowDialog(this) == true)
        {
            foreach (var file in dlg.FileNames)
            {
                try
                {
                    var doc = _documentManager.OpenDocument(file);
                    StatusMessage.Text = $"Opened {doc.FileName}";
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, $"Failed to open '{file}':\n{ex.Message}", "RecluseEdit", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
        }
    }

    private bool SaveActiveFile()
    {
        var doc = _documentManager.ActiveDocument;
        if (doc == null) return false;

        if (_formatOnSave)
        {
            FormatActiveDocument();
        }

        if (string.IsNullOrEmpty(doc.FilePath))
        {
            return SaveActiveFileAs();
        }

        try
        {
            _documentManager.SaveDocument(doc);
            StatusMessage.Text = $"Saved {doc.FileName}";
            if (_isLivePreviewOpen) LivePreviewPane.NotifyBufferChanged(doc.FilePath, isSave: true);
            _ = EditorHost.RefreshGitDiffAsync();
            _ = SourceControlPane.RefreshAsync();
            return true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Failed to save '{doc.FileName}':\n{ex.Message}", "RecluseEdit", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
    }

    private bool SaveActiveFileAs()
    {
        var doc = _documentManager.ActiveDocument;
        if (doc == null) return false;

        if (_formatOnSave)
        {
            FormatActiveDocument();
        }

        var dlg = new SaveFileDialog
        {
            FileName = doc.FileName.Replace(" *", ""),
            Filter = "Vue Components (*.vue)|*.vue|" +
                     "Svelte Components (*.svelte)|*.svelte|" +
                     "Astro Components (*.astro)|*.astro|" +
                     "SQL Files (*.sql)|*.sql|" +
                     "HTTP / REST Files (*.http;*.rest)|*.http;*.rest|" +
                     "Rust Source Files (*.rs)|*.rs|" +
                     "TOML / Cargo Files (*.toml)|*.toml|" +
                     "Lua Scripts (*.lua)|*.lua|" +
                     "PowerShell Scripts (*.ps1)|*.ps1|" +
                     "Bash / Shell Scripts (*.sh)|*.sh|" +
                     "Go Source Files (*.go)|*.go|" +
                     "Go Module Files (go.mod;go.work)|*.mod;*.work;go.mod;go.work|" +
                     "Laravel Blade Templates (*.blade.php)|*.blade.php|" +
                     "Python Files (*.py)|*.py|" +
                     "Jinja Templates (*.jinja;*.jinja2)|*.jinja;*.jinja2;*.j2;*.html.jinja;*.djhtml|" +
                     "HTML Files (*.html)|*.html|" +
                     "JavaScript Files (*.js)|*.js|" +
                     "TypeScript Files (*.ts)|*.ts|" +
                     "React JSX Files (*.jsx)|*.jsx|" +
                     "React TSX Files (*.tsx)|*.tsx|" +
                     "CSS Files (*.css)|*.css|" +
                     "SCSS Files (*.scss)|*.scss|" +
                     "JSON Files (*.json)|*.json|" +
                     "XML / XAML Files (*.xml;*.xaml)|*.xml;*.xaml|" +
                     "Markdown Files (*.md)|*.md|" +
                     "Dart Files (*.dart)|*.dart|" +
                     "PHP Files (*.php)|*.php|" +
                     "Ruby Files (*.rb)|*.rb|" +
                     "ERB Templates (*.erb)|*.erb|" +
                     "GraphQL Files (*.graphql)|*.graphql|" +
                     "C# Source Files (*.cs)|*.cs|" +
                     "Plain Text Files (*.txt)|*.txt|" +
                     "All Files (*.*)|*.*"
        };

        if (dlg.ShowDialog(this) == true)
        {
            try
            {
                _documentManager.SaveDocument(doc, dlg.FileName);
                StatusMessage.Text = $"Saved as {doc.FileName}";
                if (_isLivePreviewOpen) LivePreviewPane.NotifyBufferChanged(doc.FilePath, isSave: true);
                _ = EditorHost.RefreshGitDiffAsync();
                _ = SourceControlPane.RefreshAsync();
                return true;
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Failed to save file:\n{ex.Message}", "RecluseEdit", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        return false;
    }

    private void SaveAllFiles()
    {
        var savedCount = 0;
        foreach (var doc in _documentManager.Documents.Where(d => d.IsDirty).ToList())
        {
            if (string.IsNullOrEmpty(doc.FilePath))
            {
                _documentManager.ActiveDocument = doc;
                if (SaveActiveFileAs()) savedCount++;
            }
            else
            {
                _documentManager.SaveDocument(doc);
                savedCount++;
            }
        }

        StatusMessage.Text = savedCount > 0 ? $"Saved {savedCount} document(s)" : "All documents up to date";
        if (_isLivePreviewOpen && savedCount > 0) LivePreviewPane.NotifyBufferChanged(_documentManager.ActiveDocument?.FilePath, isSave: true);
        _ = EditorHost.RefreshGitDiffAsync();
        _ = SourceControlPane.RefreshAsync();
    }

    private void CloseActiveFile()
    {
        if (_documentManager.ActiveDocument != null)
        {
            CloseDocumentWithPrompt(_documentManager.ActiveDocument);
        }
    }

    private bool CloseDocumentWithPrompt(DocumentModel document)
    {
        return _documentManager.CloseDocument(document, doc =>
        {
            var res = MessageBox.Show(this,
                $"Do you want to save changes to '{doc.FileName}'?",
                "RecluseEdit",
                MessageBoxButton.YesNoCancel,
                MessageBoxImage.Question);

            return res switch
            {
                MessageBoxResult.Yes => true,
                MessageBoxResult.No => false,
                _ => null
            };
        });
    }

    #endregion

    #region Tab Context Menu & Middle Click

    private void OnTabMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.MiddleButton == MouseButtonState.Pressed && sender is FrameworkElement { DataContext: DocumentModel doc })
        {
            CloseDocumentWithPrompt(doc);
            e.Handled = true;
        }
    }

    private DocumentModel? GetTabDocument(object sender)
    {
        if (sender is MenuItem { DataContext: DocumentModel doc }) return doc;
        if (sender is MenuItem mi && mi.Parent is ContextMenu cm && cm.PlacementTarget is FrameworkElement fe && fe.DataContext is DocumentModel targetDoc)
        {
            return targetDoc;
        }
        return _documentManager.ActiveDocument;
    }

    private void OnMenuCloseTabClick(object sender, RoutedEventArgs e)
    {
        var doc = GetTabDocument(sender);
        if (doc != null) CloseDocumentWithPrompt(doc);
    }

    private void OnMenuCloseOtherTabsClick(object sender, RoutedEventArgs e)
    {
        var doc = GetTabDocument(sender);
        if (doc != null)
        {
            _documentManager.CloseOtherDocuments(doc, d =>
            {
                var res = MessageBox.Show(this, $"Do you want to save changes to '{d.FileName}'?", "RecluseEdit", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
                return res switch { MessageBoxResult.Yes => true, MessageBoxResult.No => false, _ => null };
            });
        }
    }

    private void OnMenuCloseRightTabsClick(object sender, RoutedEventArgs e)
    {
        var doc = GetTabDocument(sender);
        if (doc != null)
        {
            _documentManager.CloseDocumentsToTheRight(doc, d =>
            {
                var res = MessageBox.Show(this, $"Do you want to save changes to '{d.FileName}'?", "RecluseEdit", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
                return res switch { MessageBoxResult.Yes => true, MessageBoxResult.No => false, _ => null };
            });
        }
    }

    private void OnMenuCopyFullPathClick(object sender, RoutedEventArgs e)
    {
        var doc = GetTabDocument(sender);
        if (!string.IsNullOrEmpty(doc?.FilePath))
        {
            Clipboard.SetText(doc.FilePath);
            StatusMessage.Text = "Copied full path to clipboard";
        }
    }

    private void OnMenuRevealInExplorerClick(object sender, RoutedEventArgs e)
    {
        var doc = GetTabDocument(sender);
        if (!string.IsNullOrEmpty(doc?.FilePath) && File.Exists(doc.FilePath))
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{doc.FilePath}\"",
                UseShellExecute = true
            });
        }
    }

    private void OnCloseAllTabsClick(object sender, RoutedEventArgs e)
    {
        _documentManager.CloseAllDocuments(doc =>
        {
            var res = MessageBox.Show(this, $"Do you want to save changes to '{doc.FileName}'?", "RecluseEdit", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            return res switch { MessageBoxResult.Yes => true, MessageBoxResult.No => false, _ => null };
        });
    }

    #endregion

    #region Tab & Active Document Handling

    private void OnActiveDocumentChanged(DocumentModel? document)
    {
        if (document != null)
        {
            EmptyStateOverlay.Visibility = Visibility.Collapsed;
            EditorHost.Visibility = Visibility.Visible;
            EditorHost.DocumentModel = document;

            LargeFileBanner.Visibility = document.IsLargeFile ? Visibility.Visible : Visibility.Collapsed;
            FileConflictBanner.Visibility = (_pendingConflict?.Doc == document) ? Visibility.Visible : Visibility.Collapsed;

            document.PropertyChanged += OnActiveDocumentPropertyChanged;
            UpdateDocumentStatusUI(document);

            CmbLanguage.SelectedItem = document.Language;
            Title = $"{document.FileName} - RecluseEdit";

            if (_isLivePreviewOpen) UpdateLivePreview();
            UpdateMarkdownPreviewButton();
            ScheduleDiagnosticsUpdate();
            _fileWatcherService.SyncWatchedFiles();
        }
        else
        {
            EditorHost.DocumentModel = null;
            EditorHost.Visibility = Visibility.Collapsed;
            EmptyStateOverlay.Visibility = Visibility.Visible;
            LargeFileBanner.Visibility = Visibility.Collapsed;
            FileConflictBanner.Visibility = Visibility.Collapsed;
            UpdateMarkdownPreviewButton();

            StatusCaret.Text = "--";
            StatusLength.Text = "No open files";
            StatusSpaces.Text = "--";
            StatusEol.Text = "--";
            StatusLanguage.Text = "--";
            StatusScope.Text = string.Empty;
            StatusScope.Visibility = Visibility.Collapsed;
            Title = "RecluseEdit";

            ProblemsPane.ClearProblems();
            _fileWatcherService.SyncWatchedFiles();
        }
    }

    private void OnActiveDocumentPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is DocumentModel doc && doc == _documentManager.ActiveDocument)
        {
            UpdateDocumentStatusUI(doc);
            if (e.PropertyName == nameof(DocumentModel.Language) || e.PropertyName == nameof(DocumentModel.FilePath))
            {
                UpdateMarkdownPreviewButton();
            }
        }
    }

    private void OnDocumentClosed(DocumentModel document)
    {
        document.PropertyChanged -= OnActiveDocumentPropertyChanged;
        if (_pendingConflict?.Doc == document)
        {
            _pendingConflict = null;
            FileConflictBanner.Visibility = Visibility.Collapsed;
        }
        _fileWatcherService.SyncWatchedFiles();
    }

    private void UpdateDocumentStatusUI(DocumentModel doc)
    {
        StatusCaret.Text = $"Ln {doc.CaretLine}, Col {doc.CaretColumn}";
        StatusLength.Text = $"Length: {doc.Document.TextLength}";
        StatusSpaces.Text = doc.Indentation.ToString();
        StatusEol.Text = doc.LineEnding == DocumentLineEnding.Crlf ? "CRLF" : "LF";
        StatusLanguage.Text = doc.Language.DisplayName;
        StatusEncoding.Text = doc.EncodingName;
        StatusScope.Text = !string.IsNullOrEmpty(doc.CurrentScope) ? $"📍 {doc.CurrentScope}" : string.Empty;
        StatusScope.Visibility = !string.IsNullOrEmpty(doc.CurrentScope) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnTabClicked(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: DocumentModel doc })
        {
            _documentManager.ActiveDocument = doc;
        }
    }

    private void OnCloseTabButtonClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: DocumentModel doc })
        {
            CloseDocumentWithPrompt(doc);
        }
    }

    private void OnLanguageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_documentManager.ActiveDocument != null && CmbLanguage.SelectedItem is LanguageDefinition lang)
        {
            _documentManager.ActiveDocument.Language = lang;
            EditorHost.UpdateSyntaxHighlighting();
            StatusLanguage.Text = lang.DisplayName;
        }
    }

    #endregion

    #region File Watcher & Conflict Handling

    private void OnFileReloadedFromDisk(DocumentModel doc)
    {
        Dispatcher.Invoke(() =>
        {
            if (_pendingConflict?.Doc == doc)
            {
                FileConflictBanner.Visibility = Visibility.Collapsed;
                _pendingConflict = null;
            }

            StatusMessage.Text = $"Reloaded '{doc.FileName}' from disk";
            if (doc == _documentManager.ActiveDocument)
            {
                UpdateDocumentStatusUI(doc);
                if (_isLivePreviewOpen) UpdateLivePreview();
                ScheduleDiagnosticsUpdate();
            }
        });
    }

    private void OnFileConflictDetected(DocumentModel doc, string diskContent)
    {
        Dispatcher.Invoke(() =>
        {
            _pendingConflict = (doc, diskContent);
            if (doc == _documentManager.ActiveDocument)
            {
                TxtConflictMessage.Text = $"'{doc.FileName}' has unsaved changes and was modified externally on disk.";
                FileConflictBanner.Visibility = Visibility.Visible;
            }
            StatusMessage.Text = $"⚠️ External modification conflict: {doc.FileName}";
        });
    }

    private void OnFileDeletedOnDisk(DocumentModel doc)
    {
        Dispatcher.Invoke(() =>
        {
            doc.IsDirty = true;
            StatusMessage.Text = $"⚠️ '{doc.FileName}' was deleted on disk";
        });
    }

    private void OnReloadDiskContentClick(object sender, RoutedEventArgs e)
    {
        if (_pendingConflict != null)
        {
            var (doc, diskContent) = _pendingConflict.Value;
            doc.Document.Text = diskContent;
            doc.IsDirty = false;
            FileConflictBanner.Visibility = Visibility.Collapsed;
            _pendingConflict = null;
            StatusMessage.Text = $"Reloaded '{doc.FileName}' from disk";
            if (_isLivePreviewOpen) UpdateLivePreview();
            ScheduleDiagnosticsUpdate();
        }
    }

    private void OnKeepLocalChangesClick(object sender, RoutedEventArgs e)
    {
        FileConflictBanner.Visibility = Visibility.Collapsed;
        _pendingConflict = null;
        StatusMessage.Text = "Kept local unsaved changes";
    }

    private void OnDismissConflictClick(object sender, RoutedEventArgs e)
    {
        FileConflictBanner.Visibility = Visibility.Collapsed;
        _pendingConflict = null;
    }

    private void OnDismissLargeFileBannerClick(object sender, RoutedEventArgs e)
    {
        LargeFileBanner.Visibility = Visibility.Collapsed;
    }

    #endregion

    #region Indentation and EOL Pickers

    private void OnStatusSpacesClick(object sender, MouseButtonEventArgs e)
    {
        var doc = _documentManager.ActiveDocument;
        if (doc == null) return;

        var menu = new ContextMenu();

        var m2 = new MenuItem { Header = "Indent Using Spaces (2 Spaces)" };
        m2.Click += (_, _) =>
        {
            doc.Indentation = new IndentationInfo(UseTabs: false, IndentSize: 2);
            IndentationDetector.Apply(EditorHost.UnderlyingEditor, doc.Indentation);
            UpdateDocumentStatusUI(doc);
        };
        menu.Items.Add(m2);

        var m4 = new MenuItem { Header = "Indent Using Spaces (4 Spaces)" };
        m4.Click += (_, _) =>
        {
            doc.Indentation = new IndentationInfo(UseTabs: false, IndentSize: 4);
            IndentationDetector.Apply(EditorHost.UnderlyingEditor, doc.Indentation);
            UpdateDocumentStatusUI(doc);
        };
        menu.Items.Add(m4);

        var mTab = new MenuItem { Header = "Indent Using Tabs (Tab Size: 4)" };
        mTab.Click += (_, _) =>
        {
            doc.Indentation = new IndentationInfo(UseTabs: true, IndentSize: 4);
            IndentationDetector.Apply(EditorHost.UnderlyingEditor, doc.Indentation);
            UpdateDocumentStatusUI(doc);
        };
        menu.Items.Add(mTab);

        menu.Items.Add(new Separator());

        var mConvSpaces = new MenuItem { Header = "Convert Indentation to Spaces" };
        mConvSpaces.Click += (_, _) =>
        {
            IndentationDetector.ConvertTabsToSpaces(EditorHost.UnderlyingEditor, doc.Indentation.IndentSize);
            StatusMessage.Text = "Converted tabs to spaces";
        };
        menu.Items.Add(mConvSpaces);

        var mConvTabs = new MenuItem { Header = "Convert Indentation to Tabs" };
        mConvTabs.Click += (_, _) =>
        {
            IndentationDetector.ConvertSpacesToTabs(EditorHost.UnderlyingEditor, doc.Indentation.IndentSize);
            StatusMessage.Text = "Converted spaces to tabs";
        };
        menu.Items.Add(mConvTabs);

        menu.PlacementTarget = StatusSpaces;
        menu.IsOpen = true;
    }

    private void OnStatusEolClick(object sender, MouseButtonEventArgs e)
    {
        var doc = _documentManager.ActiveDocument;
        if (doc == null) return;

        var target = doc.LineEnding == DocumentLineEnding.Crlf ? DocumentLineEnding.Lf : DocumentLineEnding.Crlf;
        LineEndingDetector.ConvertLineEndings(EditorHost.UnderlyingEditor, target);
        doc.LineEnding = target;
        StatusEol.Text = target == DocumentLineEnding.Crlf ? "CRLF" : "LF";
        StatusMessage.Text = $"Converted line endings to {StatusEol.Text}";
    }

    #endregion

    #region Menu & Toolbar Handlers

    private void OnNewFileClick(object sender, RoutedEventArgs e) => CreateNewFile();
    private void OnOpenFileClick(object sender, RoutedEventArgs e) => OpenFileDialog();
    private void OnOpenFolderClick(object sender, RoutedEventArgs e) => OpenFolderDialog();
    private void OnSaveFileClick(object sender, RoutedEventArgs e) => SaveActiveFile();
    private void OnSaveAsFileClick(object sender, RoutedEventArgs e) => SaveActiveFileAs();
    private void OnSaveAllClick(object sender, RoutedEventArgs e) => SaveAllFiles();
    private void OnCloseTabClick(object sender, RoutedEventArgs e) => CloseActiveFile();
    private void OnExitClick(object sender, RoutedEventArgs e) => Close();

    private void OnUndoClick(object sender, RoutedEventArgs e) => EditorHost.UnderlyingEditor.Undo();
    private void OnRedoClick(object sender, RoutedEventArgs e) => EditorHost.UnderlyingEditor.Redo();
    private void OnCutClick(object sender, RoutedEventArgs e) => EditorHost.UnderlyingEditor.Cut();
    private void OnCopyClick(object sender, RoutedEventArgs e) => EditorHost.UnderlyingEditor.Copy();
    private void OnPasteClick(object sender, RoutedEventArgs e) => EditorHost.UnderlyingEditor.Paste();
    private void OnSelectAllClick(object sender, RoutedEventArgs e) => EditorHost.UnderlyingEditor.SelectAll();
    private void OnFindClick(object sender, RoutedEventArgs e) => EditorHost.OpenFind();
    private void OnReplaceClick(object sender, RoutedEventArgs e) => EditorHost.OpenReplace();

    public void PerformAiCodeReview()
    {
        var code = EditorHost.UnderlyingEditor.SelectedText;
        if (string.IsNullOrWhiteSpace(code))
        {
            code = EditorHost.UnderlyingEditor.Text;
        }

        if (string.IsNullOrWhiteSpace(code))
        {
            StatusMessage.Text = "No active code to review.";
            return;
        }

        var fileName = EditorHost.DocumentModel?.FileName ?? "ActiveDocument";
        var panelId = _sidePanelViews.Keys.FirstOrDefault(k => k == "aichat.panel" || k == "deepseek.chat")
            ?? _registeredSidePanels.FirstOrDefault(p => p.Id == "aichat.panel" || p.Id == "deepseek.chat")?.Id
            ?? _sidePanelViews.FirstOrDefault(kvp => kvp.Value is IAiChatView).Key
            ?? "aichat.panel";
        ActivateSidePanelById(panelId);

        if (_sidePanelViews.TryGetValue(panelId, out var view) && view is IAiChatView chatView)
        {
            chatView.StartCodeReview(code, fileName);
            StatusMessage.Text = $"Starting AI Code Review for {fileName}...";
        }
    }

    public void OpenAiInlinePrompt()
    {
        if (EditorHost.InlineAiPromptBar.ActiveProvider == null && _extensionManager.RegisteredAiProviders.Count > 0)
        {
            EditorHost.InlineAiPromptBar.ActiveProvider = _extensionManager.RegisteredAiProviders[0];
        }
        EditorHost.OpenInlineAi();
    }

    private void OnAiCodeReviewClick(object sender, RoutedEventArgs e) => PerformAiCodeReview();
    private void OnAiInlinePromptClick(object sender, RoutedEventArgs e) => OpenAiInlinePrompt();

    private void OnToggleWordWrapClick(object sender, RoutedEventArgs e)
    {
        var wrap = MenuWordWrap.IsChecked;
        BtnWordWrap.IsChecked = wrap;
        EditorHost.ToggleWordWrap(wrap);
    }

    private void OnToolbarWordWrapClick(object sender, RoutedEventArgs e)
    {
        var wrap = BtnWordWrap.IsChecked == true;
        MenuWordWrap.IsChecked = wrap;
        EditorHost.ToggleWordWrap(wrap);
    }

    private void OnToggleLineNumbersClick(object sender, RoutedEventArgs e)
    {
        var show = MenuLineNumbers.IsChecked;
        BtnLineNumbers.IsChecked = show;
        EditorHost.ToggleLineNumbers(show);
    }

    private void OnToolbarLineNumbersClick(object sender, RoutedEventArgs e)
    {
        var show = BtnLineNumbers.IsChecked == true;
        MenuLineNumbers.IsChecked = show;
        EditorHost.ToggleLineNumbers(show);
    }

    private void OnManageExtensionsClick(object sender, RoutedEventArgs e)
    {
        var win = new ExtensionManagerWindow(_extensionManager, _toolchainManager)
        {
            Owner = this
        };
        win.ShowDialog();
        UpdateExtensionsStatus();
    }

    private void OnOpenExtensionsFolderClick(object sender, RoutedEventArgs e)
    {
        var extDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Extensions");
        if (!Directory.Exists(extDir))
        {
            Directory.CreateDirectory(extDir);
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = extDir,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Unable to open folder:\n{ex.Message}", "RecluseEdit", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OnAboutClick(object sender, RoutedEventArgs e)
    {
        var version = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "6.3.0";
        MessageBox.Show(this,
            $"RecluseEdit v{version}\n\n" +
            "A fast, modern code editor optimized for web applications.\n\n" +
            "Key Features:\n" +
            "• Multi-Model AI Hub & Code Review (Ctrl+Alt+A, Ctrl+Shift+R, Ctrl+I)\n" +
            "• Extensible Theme System & SDK API with 9 Creative Themes (Ctrl+K, Ctrl+T)\n" +
            "• Inbuilt Multi-Tab Chromium Browser & Project-Aware Live Render Engine (Ctrl+Shift+V)\n" +
            "• Document Formatting & Linting Pipeline (Shift+Alt+F)\n" +
            "• Project Scaffolding Wizard (Ctrl+Shift+N)\n" +
            "• Integrated Web Developer Console & Problems Dock\n" +
            "• Frontend Frameworks Pack (Vue 3 SFC, Svelte 5 Runes, Astro, Solid, Next, Remix)\n" +
            "• Node Backend & Microservices Pack (NestJS, Fastify, Koa, Socket.io)\n" +
            "• Git Diff Gutter Margin & Source Control Panel (Ctrl+Shift+G)\n" +
            "• Database & SQL Explorer Pack with SQLite runner & CSV export\n" +
            "• REST Client & API Workbench with response formatter & metrics\n" +
            "• Universal Command Palette (Ctrl+Shift+P, F1, Ctrl+P, Ctrl+G)\n" +
            "• Multi-Cursor & Multiline Column Editing (Ctrl+Alt+Up/Down, Alt+Drag)\n" +
            "• Developer Line Manipulation (Ctrl+/, Alt+Up/Down, Shift+Alt+Down, Ctrl+Shift+K)\n" +
            "• Integrated Multi-Shell Terminal (Ctrl+`)\n" +
            "• Web Workspace Explorer (Ctrl+B)\n" +
            "• Dual Autocomplete: Ghost-text (Tab) + IntelliSense popup (Ctrl+Space)\n" +
            "• Built-in Find & Replace (Ctrl+F, Ctrl+H)\n" +
            "• Auto-closing pairs & HTML tags\n" +
            "• Tab context menu & middle-click close\n" +
            "• Code folding & bracket matching\n" +
            "• Pluggable Extension System\n\n" +
            "Made with love by indoctrinatedrecluse\n" +
            "Built with .NET 10 WPF & Visual Studio 2026 Enterprise.",
            "About RecluseEdit",
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }

    private async Task CheckForUpdatesInBackgroundAsync()
    {
        try
        {
            var result = await _updateService.CheckForUpdatesAsync(isManual: false);
            _latestUpdateCheckResult = result;
            if (result.IsUpdateAvailable)
            {
                _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
                {
                    StatusUpdateContainer.Visibility = Visibility.Visible;
                    StatusUpdateAvailable.Text = $"🔄 Update Available (v{result.LatestVersion})";
                    StatusUpdateAvailable.ToolTip = $"RecluseEdit v{result.LatestVersion} is available. Click to review and install.";
                });
            }
        }
        catch
        {
            // Ignore background check exceptions
        }
    }

    private void OnCheckForUpdatesClick(object sender, RoutedEventArgs e)
    {
        var preloaded = ReferenceEquals(sender, StatusUpdateAvailable) ? _latestUpdateCheckResult : null;
        var dlg = new UpdateDialog(_updateService, preloaded)
        {
            Owner = this
        };
        dlg.ShowDialog();
    }

    public void OpenCommandPalette(string mode = ">")
    {
        CommandPalette.Show(mode);
    }

    public void OpenGoToLine()
    {
        var doc = _documentManager.ActiveDocument;
        int currentLine = doc?.CaretLine ?? 1;
        int maxLines = doc?.Document.LineCount ?? 1;

        var dlg = new GoToLineDialog(currentLine, maxLines) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            EditorHost.GoToLine(dlg.LineNumber, dlg.ColumnNumber);
        }
    }

    public void ShowKeyboardShortcuts()
    {
        var win = new KeyboardShortcutsWindow { Owner = this };
        win.ShowDialog();
    }

    private void OnCommandPaletteClick(object sender, RoutedEventArgs e) => OpenCommandPalette(">");
    private void OnGoToLineClick(object sender, RoutedEventArgs e) => OpenGoToLine();
    private void OnGoToSymbolClick(object sender, RoutedEventArgs e) => OpenCommandPalette("@");
    private void OnStatusScopeClick(object sender, MouseButtonEventArgs e) => OpenCommandPalette("@");
    private void OnKeyboardShortcutsClick(object sender, RoutedEventArgs e) => ShowKeyboardShortcuts();

    private void OnToggleCommentClick(object sender, RoutedEventArgs e) => EditorHost.ToggleLineComment();
    private void OnMoveLineUpClick(object sender, RoutedEventArgs e) => EditorHost.MoveLinesUp();
    private void OnMoveLineDownClick(object sender, RoutedEventArgs e) => EditorHost.MoveLinesDown();
    private void OnDuplicateLineDownClick(object sender, RoutedEventArgs e) => EditorHost.DuplicateLinesDown();
    private void OnDuplicateLineUpClick(object sender, RoutedEventArgs e) => EditorHost.DuplicateLinesUp();
    private void OnDeleteLineClick(object sender, RoutedEventArgs e) => EditorHost.DeleteLines();
    private void OnJoinLinesClick(object sender, RoutedEventArgs e) => EditorHost.JoinLines();
    private void OnTransformUppercaseClick(object sender, RoutedEventArgs e) => EditorHost.TransformToUppercase();
    private void OnTransformLowercaseClick(object sender, RoutedEventArgs e) => EditorHost.TransformToLowercase();
    private void OnSortLinesClick(object sender, RoutedEventArgs e) => EditorHost.SortLines();
    private void OnTrimTrailingWhitespaceClick(object sender, RoutedEventArgs e) => EditorHost.TrimTrailingWhitespace();

    #region Theme Management

    public void OpenThemePickerDialog()
    {
        var dlg = new ThemePickerDialog(_themeManager)
        {
            Owner = this
        };

        if (dlg.ShowDialog() == true && dlg.SelectedTheme != null)
        {
            _themeManager.ApplyTheme(dlg.SelectedTheme);
        }
        else
        {
            _themeManager.RollbackPreview();
        }
    }

    private void OnSelectThemeClick(object sender, RoutedEventArgs e)
    {
        OpenThemePickerDialog();
    }

    private void OnSelectThemeClick(object sender, MouseButtonEventArgs e)
    {
        OpenThemePickerDialog();
    }

    private void OnThemeChanged(IThemeDefinition theme)
    {
        Dispatcher.Invoke(() =>
        {
            StatusTheme.Text = $"Theme: {theme.DisplayName}";
            EditorHost.ApplyTheme(theme.Colors);
            LivePreviewPane.UpdateTheme(theme.Colors);
        });
    }

    private void OnMenuThemesSubmenuOpened(object sender, RoutedEventArgs e)
    {
        PopulateThemesMenu();
    }

    private void PopulateThemesMenu()
    {
        MenuThemes.Items.Clear();

        var pickerItem = new MenuItem
        {
            Header = "Color _Theme Picker...",
            InputGestureText = "Ctrl+K, Ctrl+T"
        };
        pickerItem.Click += OnSelectThemeClick;
        MenuThemes.Items.Add(pickerItem);

        var sep = new Separator();
        sep.SetResourceReference(Separator.BackgroundProperty, "BorderDark");
        MenuThemes.Items.Add(sep);

        foreach (var theme in _themeManager.RegisteredThemes)
        {
            var item = new MenuItem
            {
                Header = theme.DisplayName,
                IsCheckable = true,
                IsChecked = _themeManager.ActiveTheme.Id == theme.Id,
                Tag = theme.Id
            };
            item.Click += (_, _) => _themeManager.ApplyTheme(theme);
            MenuThemes.Items.Add(item);
        }
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_isZenMode && e.Key == Key.Escape)
        {
            e.Handled = true;
            ExitZenMode();
            return;
        }

        // Support VS Code style chord: Ctrl+K, then T for Theme Picker, or S for Shortcuts
        if (e.Key == Key.K && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            _isChordCtrlK = true;
            _lastChordCtrlKTime = DateTime.UtcNow;
            return;
        }

        if (_isChordCtrlK)
        {
            _isChordCtrlK = false;
            if (DateTime.UtcNow - _lastChordCtrlKTime > TimeSpan.FromSeconds(2.5)) return;
            if (e.Key == Key.Z)
            {
                e.Handled = true;
                ToggleZenMode();
                return;
            }
            if (e.Key == Key.O)
            {
                e.Handled = true;
                OpenFolderDialog();
                return;
            }
            if (e.Key == Key.T)
            {
                e.Handled = true;
                OpenThemePickerDialog();
                return;
            }
            if (e.Key == Key.S)
            {
                e.Handled = true;
                ShowKeyboardShortcuts();
                return;
            }
            if (e.Key is Key.D0 or Key.NumPad0)
            {
                e.Handled = true;
                EditorHost.FoldAll();
                StatusMessage.Text = "Folded all code blocks";
                return;
            }
            if (e.Key == Key.J)
            {
                e.Handled = true;
                EditorHost.UnfoldAll();
                StatusMessage.Text = "Unfolded all code blocks";
                return;
            }
        }
    }

    #endregion

    #region Live Preview, Formatting, Diagnostics & Project Scaffolding

    public void OpenNewProjectDialog()
    {
        var parentDir = _workspaceManager.HasWorkspace ? _workspaceManager.RootPath : null;
        var dlg = new NewProjectDialog(_scaffoldingService, parentDir) { Owner = this };
        if (dlg.ShowDialog() == true && !string.IsNullOrEmpty(dlg.CreatedProjectPath))
        {
            _workspaceManager.OpenWorkspace(dlg.CreatedProjectPath);
            StatusMessage.Text = $"Opened workspace: {Path.GetFileName(dlg.CreatedProjectPath)}";
            if (!string.IsNullOrEmpty(dlg.EntrypointFile) && File.Exists(dlg.EntrypointFile))
            {
                _documentManager.OpenDocument(dlg.EntrypointFile);
            }
            ToggleLivePreview(true);
        }
    }

    private void OnNewProjectClick(object sender, RoutedEventArgs e) => OpenNewProjectDialog();

    public void FormatActiveDocument()
    {
        var doc = _documentManager.ActiveDocument;
        if (doc == null) return;

        var text = EditorHost.UnderlyingEditor.Text;
        if (string.IsNullOrEmpty(text)) return;

        var formatted = _formattingService.FormatDocument(text, doc.Language.Id, doc.FilePath ?? string.Empty);
        if (formatted != text)
        {
            var caret = EditorHost.UnderlyingEditor.CaretOffset;
            EditorHost.UnderlyingEditor.Document.Text = formatted;
            EditorHost.UnderlyingEditor.CaretOffset = Math.Min(caret, EditorHost.UnderlyingEditor.Document.TextLength);
            StatusMessage.Text = $"Formatted {doc.FileName}";
        }
    }

    private void OnFormatDocumentClick(object sender, RoutedEventArgs e) => FormatActiveDocument();

    private void OnToggleFormatOnSaveClick(object sender, RoutedEventArgs e)
    {
        _formatOnSave = MenuFormatOnSave.IsChecked;
        StatusMessage.Text = $"Format on Save: {(_formatOnSave ? "Enabled" : "Disabled")}";
    }

    public void ToggleLivePreview(bool? explicitState = null)
    {
        _isLivePreviewOpen = explicitState ?? !_isLivePreviewOpen;
        MenuLivePreview.IsChecked = _isLivePreviewOpen;
        BtnLivePreview.IsChecked = _isLivePreviewOpen;
        BtnActivityBrowser.Tag = _isLivePreviewOpen ? "Active" : null;
        UpdateMarkdownPreviewButton();

        if (_isLivePreviewOpen)
        {
            ColPreviewSplitter.Width = GridLength.Auto;
            PreviewSplitter.Visibility = Visibility.Visible;
            LivePreviewPane.Visibility = Visibility.Visible;
            ColPreviewPane.Width = _lastPreviewWidth.Value > 50 ? _lastPreviewWidth : new GridLength(1, GridUnitType.Star);
            UpdateLivePreview();
        }
        else
        {
            if (ColPreviewPane.Width.Value > 50) _lastPreviewWidth = ColPreviewPane.Width;
            ColPreviewPane.Width = new GridLength(0);
            PreviewSplitter.Visibility = Visibility.Collapsed;
            LivePreviewPane.Visibility = Visibility.Collapsed;
        }
    }

    private void OnToggleLivePreviewClick(object sender, RoutedEventArgs e) => ToggleLivePreview();

    private void OnMarkdownPreviewButtonClick(object sender, RoutedEventArgs e) => ToggleLivePreview();

    private void UpdateMarkdownPreviewButton()
    {
        var doc = _documentManager.ActiveDocument;
        if (doc == null)
        {
            BtnMarkdownPreview.Visibility = Visibility.Collapsed;
            return;
        }

        var ext = Path.GetExtension(doc.FilePath)?.ToLowerInvariant() ?? "";
        bool isMarkdown = doc.Language.Id == "markdown" || ext is ".md" or ".markdown";

        BtnMarkdownPreview.Visibility = isMarkdown ? Visibility.Visible : Visibility.Collapsed;
        if (isMarkdown)
        {
            BtnMarkdownPreview.Content = _isLivePreviewOpen ? "📖 Close Preview" : "📖 Markdown Preview";
            BtnMarkdownPreview.ToolTip = _isLivePreviewOpen 
                ? "Close Live Markdown Preview Split Pane (Ctrl+Shift+V)" 
                : "Open Live Markdown Preview in Split Pane (Ctrl+Shift+V)";
        }
    }

    private void UpdateLivePreview()
    {
        if (!_isLivePreviewOpen) return;
        var doc = _documentManager.ActiveDocument;
        if (doc == null) return;

        var ext = Path.GetExtension(doc.FilePath)?.ToLowerInvariant() ?? "";
        bool isMarkdown = doc.Language.Id == "markdown" || ext is ".md" or ".markdown";
        LivePreviewPane.PreviewFileOrProject(EditorHost.UnderlyingEditor.Text, doc.FilePath, isMarkdown, _workspaceManager.RootPath);
    }

    private string? ResolveOpenBuffer(string filePath)
    {
        if (string.IsNullOrEmpty(filePath)) return null;
        try
        {
            var full = Path.GetFullPath(filePath);
            var openDoc = _documentManager.Documents.FirstOrDefault(d =>
                !string.IsNullOrEmpty(d.FilePath) &&
                string.Equals(Path.GetFullPath(d.FilePath), full, StringComparison.OrdinalIgnoreCase));

            if (openDoc == null) return null;
            if (openDoc == _documentManager.ActiveDocument)
            {
                return Dispatcher.Invoke(() => EditorHost.UnderlyingEditor.Text);
            }
            return openDoc.Document.Text;
        }
        catch
        {
            return null;
        }
    }

    private void ScheduleDiagnosticsUpdate()
    {
        _diagnosticsDebounceTimer.Stop();
        _diagnosticsDebounceTimer.Start();
    }

    private async Task UpdateDiagnosticsAsync()
    {
        _diagnosticsCts?.Cancel();
        _diagnosticsCts?.Dispose();
        _diagnosticsCts = new CancellationTokenSource();
        var token = _diagnosticsCts.Token;

        var doc = _documentManager.ActiveDocument;
        if (doc == null)
        {
            ProblemsPane.ClearProblems();
            EditorHost.ClearDiagnostics();
            return;
        }

        var text = EditorHost.UnderlyingEditor.Text;
        var langId = doc.Language.Id;
        var filePath = doc.FilePath ?? string.Empty;

        try
        {
            var items = await Task.Run(() => _diagnosticService.AnalyzeDocument(text, langId, filePath), token);
            if (token.IsCancellationRequested || _documentManager.ActiveDocument != doc)
                return;

            ProblemsPane.SetProblems(items);
            EditorHost.SetDiagnostics(items);
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer edit
        }
    }

    private void UpdateDiagnostics()
    {
        var doc = _documentManager.ActiveDocument;
        if (doc == null)
        {
            ProblemsPane.ClearProblems();
            EditorHost.ClearDiagnostics();
            return;
        }

        var items = _diagnosticService.AnalyzeDocument(EditorHost.UnderlyingEditor.Text, doc.Language.Id, doc.FilePath ?? string.Empty);
        ProblemsPane.SetProblems(items);
        EditorHost.SetDiagnostics(items);
    }

    private void NavigateToProblem(DiagnosticItem diag)
    {
        try
        {
            if (!string.IsNullOrEmpty(diag.FilePath) && File.Exists(diag.FilePath) &&
                _documentManager.ActiveDocument?.FilePath != diag.FilePath)
            {
                _documentManager.OpenDocument(diag.FilePath);
            }

            if (diag.LineNumber > 0 && diag.LineNumber <= EditorHost.UnderlyingEditor.Document.LineCount)
            {
                var line = EditorHost.UnderlyingEditor.Document.GetLineByNumber(diag.LineNumber);
                int offset = line.Offset + Math.Min(Math.Max(0, diag.ColumnNumber - 1), line.Length);
                EditorHost.UnderlyingEditor.CaretOffset = offset;
                EditorHost.UnderlyingEditor.ScrollTo(diag.LineNumber, diag.ColumnNumber);
                EditorHost.Focus();
            }
        }
        catch
        {
            // Ignore bounds failure
        }
    }

    private void OnBottomTabChanged(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton rb && rb.Tag is string tag)
        {
            TerminalPane.Visibility = tag == "Terminal" ? Visibility.Visible : Visibility.Collapsed;
            WebConsolePane.Visibility = tag == "Console" ? Visibility.Visible : Visibility.Collapsed;
            ProblemsPane.Visibility = tag == "Problems" ? Visibility.Visible : Visibility.Collapsed;

            if (RowTerminalPane.Height.Value < 50)
            {
                ToggleTerminal(true);
            }
        }
    }

    private void OnCloseBottomDockClick(object sender, RoutedEventArgs e)
    {
        ToggleTerminal(false);
    }

    private void OnMenuWebConsoleClick(object sender, RoutedEventArgs e)
    {
        TabBottomConsole.IsChecked = true;
        OnBottomTabChanged(TabBottomConsole, new RoutedEventArgs());
    }

    private void OnMenuProblemsClick(object sender, RoutedEventArgs e)
    {
        TabBottomProblems.IsChecked = true;
        OnBottomTabChanged(TabBottomProblems, new RoutedEventArgs());
    }

    #endregion

    private void InitializeCommandPalette()
    {
        _commandRegistry.LineJumpHandler = (line, col) => EditorHost.GoToLine(line, col);

        _commandRegistry.FileProvider = () =>
        {
            var items = new List<CommandItem>();
            foreach (var doc in _documentManager.Documents)
            {
                items.Add(new CommandItem
                {
                    Id = $"tab.{doc.FilePath}",
                    Title = doc.FileName,
                    Category = "Open Tabs",
                    Description = doc.FilePath,
                    Icon = "📑",
                    Action = () => _documentManager.ActiveDocument = doc
                });
            }

            if (_workspaceManager.HasWorkspace && !string.IsNullOrEmpty(_workspaceManager.RootPath) && Directory.Exists(_workspaceManager.RootPath))
            {
                try
                {
                    var files = Directory.EnumerateFiles(_workspaceManager.RootPath, "*.*", SearchOption.AllDirectories)
                        .Where(f => !f.Contains("\\.git\\") && !f.Contains("\\bin\\") && !f.Contains("\\obj\\"))
                        .Take(150);

                    foreach (var f in files)
                    {
                        var rel = Path.GetRelativePath(_workspaceManager.RootPath, f);
                        items.Add(new CommandItem
                        {
                            Id = $"file.{f}",
                            Title = Path.GetFileName(f),
                            Category = "Workspace",
                            Description = rel,
                            Icon = "📄",
                            Action = () => _documentManager.OpenDocument(f)
                        });
                    }
                }
                catch { }
            }

            return items;
        };

        _commandRegistry.SymbolProvider = (filter) =>
        {
            var doc = _documentManager.ActiveDocument;
            if (doc == null || doc.Document == null) return [];

            var symbols = DocumentSymbolService.ExtractSymbols(doc.Document, doc.FilePath ?? string.Empty);
            var items = new List<CommandItem>();
            foreach (var sym in symbols)
            {
                items.Add(new CommandItem
                {
                    Id = $"sym.{sym.LineNumber}.{sym.ColumnNumber}",
                    Title = sym.Name,
                    Category = sym.Kind.ToString(),
                    Description = !string.IsNullOrEmpty(sym.ContainerName) ? $"{sym.ContainerName} (Line {sym.LineNumber})" : $"Line {sym.LineNumber}",
                    Icon = sym.DisplayIcon,
                    Action = () => EditorHost.GoToLine(sym.LineNumber, sym.ColumnNumber)
                });
            }
            return items;
        };

        _commandRegistry.RegisterRange(
        [
            // Go to Symbol
            new() { Id = "nav.goToSymbol", Title = "Go to Symbol in File...", Category = "Go", InputGestureText = "Ctrl+Shift+O", Icon = "🔣", Action = () => OpenCommandPalette("@") },
            // File
            new() { Id = "file.new", Title = "New File", Category = "File", InputGestureText = "Ctrl+N", Icon = "📄", Action = () => CreateNewFile() },
            new() { Id = "file.newProject", Title = "New Project from Template...", Category = "File", InputGestureText = "Ctrl+Shift+N", Icon = "🛠️", Action = () => OpenNewProjectDialog() },
            new() { Id = "file.open", Title = "Open File...", Category = "File", InputGestureText = "Ctrl+O", Icon = "📂", Action = () => OpenFileDialog() },
            new() { Id = "file.openFolder", Title = "Open Folder / Workspace...", Category = "File", InputGestureText = "Ctrl+K, Ctrl+O", Icon = "📁", Action = () => OpenFolderDialog() },
            new() { Id = "file.save", Title = "Save Active File", Category = "File", InputGestureText = "Ctrl+S", Icon = "💾", Action = () => SaveActiveFile() },
            new() { Id = "file.saveAs", Title = "Save As...", Category = "File", InputGestureText = "Ctrl+Shift+S", Icon = "💾", Action = () => SaveActiveFileAs() },
            new() { Id = "file.saveAll", Title = "Save All Files", Category = "File", Icon = "💾", Action = () => SaveAllFiles() },
            new() { Id = "file.close", Title = "Close Active Tab", Category = "File", InputGestureText = "Ctrl+W", Icon = "✖️", Action = () => CloseActiveFile() },
            new() { Id = "file.closeAll", Title = "Close All Tabs", Category = "File", Icon = "✖️", Action = () => OnCloseAllTabsClick(this, new RoutedEventArgs()) },
            new() { Id = "file.exit", Title = "Exit Application", Category = "File", Icon = "🚪", Action = () => Close() },

            // Edit & Lines
            new() { Id = "edit.format", Title = "Format Document", Category = "Edit", InputGestureText = "Shift+Alt+F", Icon = "✨", Action = () => FormatActiveDocument() },
            new() { Id = "edit.undo", Title = "Undo", Category = "Edit", InputGestureText = "Ctrl+Z", Icon = "↩️", Action = () => EditorHost.UnderlyingEditor.Undo() },
            new() { Id = "edit.redo", Title = "Redo", Category = "Edit", InputGestureText = "Ctrl+Y", Icon = "↪️", Action = () => EditorHost.UnderlyingEditor.Redo() },
            new() { Id = "edit.cut", Title = "Cut", Category = "Edit", InputGestureText = "Ctrl+X", Icon = "✂️", Action = () => EditorHost.UnderlyingEditor.Cut() },
            new() { Id = "edit.copy", Title = "Copy", Category = "Edit", InputGestureText = "Ctrl+C", Icon = "📋", Action = () => EditorHost.UnderlyingEditor.Copy() },
            new() { Id = "edit.paste", Title = "Paste", Category = "Edit", InputGestureText = "Ctrl+V", Icon = "📋", Action = () => EditorHost.UnderlyingEditor.Paste() },
            new() { Id = "edit.selectAll", Title = "Select All", Category = "Edit", InputGestureText = "Ctrl+A", Icon = "🔲", Action = () => EditorHost.UnderlyingEditor.SelectAll() },
            new() { Id = "edit.find", Title = "Find in Document", Category = "Edit", InputGestureText = "Ctrl+F", Icon = "🔍", Action = () => EditorHost.OpenFind() },
            new() { Id = "edit.replace", Title = "Replace in Document", Category = "Edit", InputGestureText = "Ctrl+H", Icon = "🔄", Action = () => EditorHost.OpenReplace() },
            new() { Id = "edit.gotoLine", Title = "Go to Line...", Category = "Edit", InputGestureText = "Ctrl+G", Icon = "📍", Action = OpenGoToLine },
            new() { Id = "ai.codeReview", Title = "AI Code Review", Category = "AI & Tools", InputGestureText = "Ctrl+Shift+R", Icon = "🔍", Action = PerformAiCodeReview },
            new() { Id = "ai.inlineGenerate", Title = "AI Inline Generation...", Category = "AI & Tools", InputGestureText = "Ctrl+I", Icon = "✨", Action = OpenAiInlinePrompt },

            // Line Operations
            new() { Id = "line.comment", Title = "Toggle Line Comment", Category = "Line Operations", InputGestureText = "Ctrl+/", Icon = "💬", Action = () => EditorHost.ToggleLineComment() },
            new() { Id = "line.moveUp", Title = "Move Line Up", Category = "Line Operations", InputGestureText = "Alt+Up", Icon = "⬆️", Action = () => EditorHost.MoveLinesUp() },
            new() { Id = "line.moveDown", Title = "Move Line Down", Category = "Line Operations", InputGestureText = "Alt+Down", Icon = "⬇️", Action = () => EditorHost.MoveLinesDown() },
            new() { Id = "line.duplicateDown", Title = "Duplicate Line Down", Category = "Line Operations", InputGestureText = "Shift+Alt+Down", Icon = "📑", Action = () => EditorHost.DuplicateLinesDown() },
            new() { Id = "line.duplicateUp", Title = "Duplicate Line Up", Category = "Line Operations", InputGestureText = "Shift+Alt+Up", Icon = "📑", Action = () => EditorHost.DuplicateLinesUp() },
            new() { Id = "line.delete", Title = "Delete Line(s)", Category = "Line Operations", InputGestureText = "Ctrl+Shift+K", Icon = "🗑️", Action = () => EditorHost.DeleteLines() },
            new() { Id = "line.join", Title = "Join Next Line", Category = "Line Operations", InputGestureText = "Ctrl+J", Icon = "🔗", Action = () => EditorHost.JoinLines() },
            new() { Id = "line.uppercase", Title = "Transform to UPPERCASE", Category = "Line Operations", InputGestureText = "Ctrl+Shift+U", Icon = "🔠", Action = () => EditorHost.TransformToUppercase() },
            new() { Id = "line.lowercase", Title = "Transform to lowercase", Category = "Line Operations", InputGestureText = "Ctrl+U", Icon = "🔡", Action = () => EditorHost.TransformToLowercase() },
            new() { Id = "line.sort", Title = "Sort Lines Alphabetically", Category = "Line Operations", Icon = "📶", Action = () => EditorHost.SortLines() },
            new() { Id = "line.trim", Title = "Trim Trailing Whitespace", Category = "Line Operations", Icon = "✂️", Action = () => EditorHost.TrimTrailingWhitespace() },

            // Code Folding
            new() { Id = "fold.foldAll", Title = "Fold All", Category = "Code Folding", InputGestureText = "Ctrl+K, Ctrl+0", Icon = "📁", Action = () => EditorHost.FoldAll() },
            new() { Id = "fold.unfoldAll", Title = "Unfold All", Category = "Code Folding", InputGestureText = "Ctrl+K, Ctrl+J", Icon = "📂", Action = () => EditorHost.UnfoldAll() },
            new() { Id = "fold.toggle", Title = "Toggle Fold", Category = "Code Folding", InputGestureText = "Ctrl+M", Icon = "↕️", Action = () => EditorHost.ToggleFoldAtCaret() },
            new() { Id = "fold.foldCurrent", Title = "Fold Current Block", Category = "Code Folding", InputGestureText = "Ctrl+Shift+[", Icon = "⤴️", Action = () => EditorHost.FoldCurrent() },
            new() { Id = "fold.unfoldCurrent", Title = "Unfold Current Block", Category = "Code Folding", InputGestureText = "Ctrl+Shift+]", Icon = "⤵️", Action = () => EditorHost.UnfoldCurrent() },

            // Multi-Cursor & Selection
            new() { Id = "selection.addNextOccurrence", Title = "Add Next Occurrence", Category = "Selection", InputGestureText = "Ctrl+D", Icon = "🎯", Action = () => EditorHost.AddNextOccurrence() },
            new() { Id = "selection.selectAllOccurrences", Title = "Select All Occurrences", Category = "Selection", InputGestureText = "Ctrl+Shift+L", Icon = "✨", Action = () => EditorHost.SelectAllOccurrences() },
            new() { Id = "selection.expand", Title = "Expand Selection", Category = "Selection", InputGestureText = "Shift+Alt+Right", Icon = "🔲", Action = () => EditorHost.ExpandSelection() },
            new() { Id = "selection.shrink", Title = "Shrink Selection", Category = "Selection", InputGestureText = "Shift+Alt+Left", Icon = "▫️", Action = () => EditorHost.ShrinkSelection() },

            // View & UI
            new() { Id = "view.commandPalette", Title = "Command Palette", Category = "View", InputGestureText = "Ctrl+Shift+P", Icon = "🚀", Action = () => OpenCommandPalette(">") },
            new() { Id = "view.quickOpen", Title = "Quick Open File", Category = "View", InputGestureText = "Ctrl+P", Icon = "📁", Action = () => OpenCommandPalette("") },
            new() { Id = "view.toggleLivePreview", Title = "Toggle Live Web & Markdown Preview", Category = "View", InputGestureText = "Ctrl+Shift+V", Icon = "🌐", Action = () => ToggleLivePreview() },
            new() { Id = "view.showConsole", Title = "Show Web Developer Console", Category = "View", Icon = "🌐", Action = () => OnMenuWebConsoleClick(this, new RoutedEventArgs()) },
            new() { Id = "view.showProblems", Title = "Show Problems Dock", Category = "View", Icon = "⚠️", Action = () => OnMenuProblemsClick(this, new RoutedEventArgs()) },
            new() { Id = "view.toggleSidebar", Title = "Toggle Workspace Explorer Sidebar", Category = "View", InputGestureText = "Ctrl+B", Icon = "☰", Action = () => ToggleSidebar() },
            new() { Id = "view.toggleAi", Title = "Toggle DeepSeek AI Chat Panel", Category = "View", InputGestureText = "Ctrl+Alt+A", Icon = "🤖", Action = () => ToggleRightPane() },
            new() { Id = "view.toggleTerminal", Title = "Toggle Integrated Terminal", Category = "View", InputGestureText = "Ctrl+`", Icon = "💻", Action = () => ToggleTerminal() },
            new() { Id = "view.toggleWrap", Title = "Toggle Word Wrap", Category = "View", Icon = "↩️", Action = () => { EditorHost.ToggleWordWrap(!EditorHost.UnderlyingEditor.WordWrap); BtnWordWrap.IsChecked = EditorHost.UnderlyingEditor.WordWrap; MenuWordWrap.IsChecked = EditorHost.UnderlyingEditor.WordWrap; } },
            new() { Id = "view.toggleLineNumbers", Title = "Toggle Line Numbers", Category = "View", Icon = "🔢", Action = () => { EditorHost.ToggleLineNumbers(!EditorHost.UnderlyingEditor.ShowLineNumbers); BtnLineNumbers.IsChecked = EditorHost.UnderlyingEditor.ShowLineNumbers; MenuLineNumbers.IsChecked = EditorHost.UnderlyingEditor.ShowLineNumbers; } },
            new() { Id = "view.zenMode", Title = "Toggle Zen Mode", Category = "View", InputGestureText = "Ctrl+K, Z", Icon = "🧘", Action = ToggleZenMode },

            // Themes & Preferences
            new() { Id = "preferences.colorTheme", Title = "Preferences: Color Theme", Category = "Preferences", InputGestureText = "Ctrl+K, Ctrl+T", Icon = "🎨", Action = () => OpenThemePickerDialog() },
            new() { Id = "view.selectTheme", Title = "Select Color Theme...", Category = "View", InputGestureText = "Ctrl+K, Ctrl+T", Icon = "🎨", Action = () => OpenThemePickerDialog() },

            // Extensions & Help
            new() { Id = "ext.manage", Title = "Manage Extensions & Toolchains...", Category = "Extensions", Icon = "🧩", Action = () => OnManageExtensionsClick(this, new RoutedEventArgs()) },
            new() { Id = "ext.openFolder", Title = "Open Extensions Folder", Category = "Extensions", Icon = "📁", Action = () => OnOpenExtensionsFolderClick(this, new RoutedEventArgs()) },
            new() { Id = "help.shortcuts", Title = "Keyboard Shortcuts Reference", Category = "Help", InputGestureText = "Ctrl+K, Ctrl+S", Icon = "⌨️", Action = ShowKeyboardShortcuts },
            new() { Id = "help.checkUpdates", Title = "Check for Updates...", Category = "Help", Icon = "🔄", Action = () => OnCheckForUpdatesClick(this, new RoutedEventArgs()) },
            new() { Id = "help.license", Title = "License Management...", Category = "Help", Icon = "🔑", Action = OpenLicenseDialog },
            new() { Id = "help.about", Title = "About RecluseEdit", Category = "Help", Icon = "ℹ️", Action = () => OnAboutClick(this, new RoutedEventArgs()) }
        ]);
    }

    // ─── Licensing ────────────────────────────────────────────────────────────

    private void OnLicenseChanged(LicenseInfo info)
    {
        Dispatcher?.Invoke(() => UpdateLicenseUI(info));

        // Reload extensions to apply new license gating. When a license is
        // activated (trial → paid), premium extensions load immediately.
        // When reverted (paid → trial), they unload immediately.
        if (_extensionsInitialized)
        {
            _ = Dispatcher!.InvokeAsync(async () =>
            {
                await _extensionManager.ReloadExtensionsAsync();
            });
        }
    }

    private void UpdateLicenseUI(LicenseInfo info)
    {
        // Update title bar
        var suffix = info.Tier switch
        {
            LicenseTier.Admin     => " [ADM]",
            LicenseTier.Developer => " [DEV]",
            LicenseTier.User      => " [USER]",
            LicenseTier.Trial     => " [Trial]",
            _                     => string.Empty
        };
        Title = $"RecluseEdit - Web Application Editor{suffix}";

        // Update badge element if it exists in the XAML (by name)
        if (FindName("BadgeLicenseTitleBar") is System.Windows.Controls.Border badge)
        {
            badge.Background = new SolidColorBrush(
                (Color)ColorConverter.ConvertFromString(info.BadgeColor));
            badge.Visibility = Visibility.Visible;
            if (badge.Child is TextBlock lbl)
                lbl.Text = $"{info.BadgeIcon} {info.BadgeLabel}";
        }

        // Update Help > License menu header
        if (FindName("MenuLicense") is MenuItem menuItem)
        {
            menuItem.Header = $"🔑 License ({info.DisplayTierName})…";
        }
    }

    private void OpenLicenseDialog()
    {
        var dlg = new LicenseDialog(_licenseService) { Owner = this };
        dlg.ShowDialog();
    }

    private void OnMenuLicenseClick(object sender, RoutedEventArgs e) => OpenLicenseDialog();

    private void OnBadgeLicenseClicked(object sender, System.Windows.Input.MouseButtonEventArgs e) => OpenLicenseDialog();

    private void OnWindowMinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnWindowMaximizeRestoreClick(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void OnWindowCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnSearchPillClick(object sender, MouseButtonEventArgs e) => OpenCommandPalette("");

    private void OnTabStripMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is ScrollViewer sv)
        {
            sv.ScrollToHorizontalOffset(sv.HorizontalOffset - e.Delta);
            e.Handled = true;
        }
    }

    private void OnTabStripDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2 && e.OriginalSource is Grid or Border or ScrollViewer)
        {
            CreateNewFile();
        }
    }

    private void OnActivityBrowserClick(object sender, RoutedEventArgs e) => ToggleLivePreview();

    private void OnActivityTerminalClick(object sender, RoutedEventArgs e) => ToggleTerminal();

    // ─────────────────────────────────────────────────────────────────────────

    protected override void OnClosing(CancelEventArgs e)
    {
        var dirtyDocs = _documentManager.Documents.Where(d => d.IsDirty).ToList();
        if (dirtyDocs.Count > 0)
        {
            var res = MessageBox.Show(this,
                $"You have {dirtyDocs.Count} unsaved document(s). Do you want to review and save them before exiting?",
                "RecluseEdit",
                MessageBoxButton.YesNoCancel,
                MessageBoxImage.Warning);

            if (res == MessageBoxResult.Cancel)
            {
                e.Cancel = true;
                return;
            }

            if (res == MessageBoxResult.Yes)
            {
                SaveAllFiles();
            }
        }

        _diagnosticsDebounceTimer.Stop();
        _diagnosticsCts?.Cancel();
        _diagnosticsCts?.Dispose();
        LivePreviewPane.Shutdown();
        TerminalPane.CloseAllTerminals();
        _fileWatcherService?.Dispose();
        _licenseService?.Dispose();
        base.OnClosing(e);
    }

    #endregion
}