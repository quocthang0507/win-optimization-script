using WinOptimizationApp.Models;
using WinOptimizationApp.Services;
using WinOptimizationApp.Views;

namespace WinOptimizationApp;

public sealed class MainWindow : Window
{
    private readonly IpcClient _ipcClient = new();
    private readonly Dictionary<string, NavigationViewItem> _navItems = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, NavigationViewItem> _navParents = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, double> _pageScrollOffsets = new(StringComparer.OrdinalIgnoreCase);
    private readonly ScrollViewer _scrollViewer;
    private readonly TextBlock _statusText;
    private readonly ProgressBar _statusProgress;
    private readonly InfoBar _notificationBar;
    private readonly DispatcherTimer _notificationTimer;
    private readonly StackPanel _activityFlyoutContent;
    private readonly TextBlock _activityCountBadge;
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly Task _runnerConnectionTask;
    private bool _updateCheckStarted;
    private bool _isClosing;
    private bool _isHidden;
    private bool _suppressNavigationSelectionChanged;
    private MiniToolbarWindow? _widgetWindow;
    private AppWindow? _appWindow;

    private readonly Dictionary<string, BasePage> _pages = new(StringComparer.OrdinalIgnoreCase);
    private string _currentPageTag = "dashboard";
    private int _scrollRestoreVersion;

    internal PathService Paths { get; } = new();
    internal AppSettingsService SettingsService { get; } = new();
    internal CommandRunner Commands { get; } = new();
    internal MaintenanceCatalog Catalog { get; } = new();
    internal AppSettings Settings { get; }
    internal ReportService Reports { get; }
    internal CleanupService Cleanup { get; }
    internal SystemStatusService Status { get; }
    internal WingetService Winget { get; }
    internal GitHubUpdateService Updates { get; } = new();
    internal StartupService Startup { get; } = new();
    internal LocalizationService Localization { get; }
    internal MaintenanceExecutionService Execution { get; }
    internal DiskAnalysisService DiskAnalysis { get; } = new();
    internal DuplicateFileFinderService DuplicateFinder { get; } = new();
    internal BootTimeAnalyzerService BootAnalyzer { get; }
    internal StorageCleanupService StorageCleanup { get; }
    internal PerformanceMonitoringService PerformanceMonitoring { get; } = new();
    internal RegistryCleanerService RegistryCleaner { get; }
    internal NetworkOptimizationService NetworkOptimizer { get; }
    internal UninstallerService Uninstaller { get; }
    internal Winapp2Service Winapp2 { get; } = new();
    internal TweakService Tweaks { get; }
    internal TweakSnapshotService TweakSnapshots { get; }
    internal Winapp2CleanupService Winapp2Cleanup { get; }
    internal OneClickMaintenanceService OneClickMaintenance { get; }
    internal ScheduledMaintenanceService ScheduledMaintenance { get; }
    internal RestorePointService RestorePoint { get; }
    internal SystemMaintenanceService SystemMaintenance { get; }
    internal StorageSenseService StorageSense { get; }
    internal PowerManagementService PowerManagement { get; }
    internal SetupConfigurationService SetupConfiguration { get; }
    internal ContextMenuService ContextMenus { get; } = new();
    internal BrowserCookieService BrowserCookies { get; } = new();
    internal OperationService Operations { get; } = new();
    internal AppSessionState SessionState { get; } = new();
    internal NavigationView Navigation_Internal { get; }
    internal static ElementTheme CurrentElementTheme { get; private set; } = ElementTheme.Default;
    internal IpcClient IpcClient => _ipcClient;
    internal IntPtr WindowHandle => WinRT.Interop.WindowNative.GetWindowHandle(this);

    public MainWindow(AppSettings? initialSettings = null)
    {
        Settings = initialSettings ?? SettingsService.Load();
        Localization = new LocalizationService(Settings.Language);
        Reports = new ReportService(Paths);
        Cleanup = new CleanupService(Commands);
        Status = new SystemStatusService(Commands, Reports);
        Winget = new WingetService(Commands);
        RestorePoint = new RestorePointService(Commands);
        SystemMaintenance = new SystemMaintenanceService(Commands);
        Execution = new MaintenanceExecutionService(Cleanup, Commands, Paths, Reports, RestorePoint);
        StorageCleanup = new StorageCleanupService(Reports);
        RegistryCleaner = new RegistryCleanerService(Commands);
        NetworkOptimizer = new NetworkOptimizationService(Commands);
        Uninstaller = new UninstallerService(Commands);
        BootAnalyzer = new BootTimeAnalyzerService(Commands);
        Tweaks = new TweakService(Commands);
        TweakSnapshots = new TweakSnapshotService(Paths);
        Winapp2Cleanup = new Winapp2CleanupService(Reports);
        OneClickMaintenance = new OneClickMaintenanceService(Cleanup, Execution, Catalog);
        ScheduledMaintenance = new ScheduledMaintenanceService(Commands);
        StorageSense = new StorageSenseService(Commands);
        PowerManagement = new PowerManagementService(Commands);
        SetupConfiguration = new SetupConfigurationService(Tweaks, Catalog);

        _notificationBar = new InfoBar
        {
            IsOpen = false,
            IsClosable = true,
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Right,
            MaxWidth = 440,
            Margin = new Thickness(0, 16, 24, 0)
        };
        Canvas.SetZIndex(_notificationBar, 100);
        _notificationTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(4.5)
        };
        _notificationTimer.Tick += (_, _) =>
        {
            _notificationTimer.Stop();
            _notificationBar.IsOpen = false;
        };

        _activityFlyoutContent = new StackPanel { Spacing = 8, MinWidth = 300, MaxWidth = 360 };
        _activityCountBadge = new TextBlock
        {
            Text = "0",
            FontSize = 11,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };

        _statusProgress = new ProgressBar
        {
            IsIndeterminate = true,
            Width = 140,
            Height = 6,
            CornerRadius = new CornerRadius(3),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        var initialStatus = T("common.ready");
        if (SystemStatusService.IsAdministrator())
        {
            initialStatus += T("common.adminBadge");
        }

        _statusText = new TextBlock
        {
            Text = initialStatus,
            Foreground = new SolidColorBrush(Colors.MediumSeaGreen),
            Opacity = 0.9,
            Margin = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center
        };

        Operations.ActiveOperationsChanged += OnOperationsChanged;
        Operations.OperationProgressChanged += OnOperationProgressChanged;

        _runnerConnectionTask = Task.CompletedTask;
        var runnerPipeName = GetRunnerPipeName();
        if (runnerPipeName != null)
        {
            _runnerConnectionTask = Task.Run(async () =>
            {
                try
                {
                    var connected = await _ipcClient.ConnectAsync(runnerPipeName, 2000);
                    if (connected)
                    {
                        Cleanup.Client = _ipcClient;
                        Status.Client = _ipcClient;
                        Winget.Client = _ipcClient;
                        Execution.Client = _ipcClient;
                        Startup.Client = _ipcClient;
                        RegistryCleaner.Client = _ipcClient;
                        NetworkOptimizer.Client = _ipcClient;
                        Uninstaller.Client = _ipcClient;
                        Tweaks.Client = _ipcClient;

                        DispatcherQueue.TryEnqueue(() =>
                        {
                            var statusText = T("common.ready");
                            if (SystemStatusService.IsAdministrator())
                            {
                                statusText += Settings.Language == AppLanguage.Vietnamese ? " (Quyền Admin)" : " (Admin)";
                            }
                            _statusText.Text = statusText;
                        });
                    }
                }
                catch
                {
                    // Fallback
                }
            });
        }

        Title = T("app.title");

        try
        {
            var hwnd = WindowNative.GetWindowHandle(this);
            var windowId = Win32Interop.GetWindowIdFromWindow(hwnd);
            var appWindow = AppWindow.GetFromWindowId(windowId);
            _appWindow = appWindow;
            if (Settings.WindowWidth >= 900 && Settings.WindowHeight >= 600)
            {
                appWindow.Resize(new Windows.Graphics.SizeInt32(Settings.WindowWidth, Settings.WindowHeight));
            }
            var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "icon.ico");
            if (File.Exists(iconPath))
            {
                appWindow.SetIcon(iconPath);
            }
        }
        catch
        {
            // Icon loading is best-effort.
        }

        _scrollViewer = new ScrollViewer
        {
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };

        Navigation_Internal = new NavigationView
        {
            PaneTitle = T("app.paneTitle"),
            IsBackButtonVisible = NavigationViewBackButtonVisible.Collapsed,
            IsSettingsVisible = false,
            IsPaneOpen = Settings.IsNavigationPaneOpen,
            PaneDisplayMode = NavigationViewPaneDisplayMode.Auto,
            CompactPaneLength = 48,
            OpenPaneLength = 240,
            Content = _scrollViewer
        };
        ApplyTheme(Settings.Theme ?? AppTheme.System);
        ApplyWinUiStyle(Settings.WinUiStyle ?? AppWinUiStyle.Default);

        AddNavItem("dashboard", "nav.dashboard", Symbol.Home);
        AddNavSeparator();

        var cleanupGroup = AddNavGroup("cleanup_group", "nav.group.cleanup", Symbol.Delete);
        AddNavChildItem(cleanupGroup, "cleanup", "nav.cleanup", Symbol.Delete);
        AddNavChildItem(cleanupGroup, "storage", "nav.storage", Symbol.View);

        var optimizeGroup = AddNavGroup("optimize_group", "nav.group.optimize", Symbol.Setting);
        AddNavChildItem(optimizeGroup, "optimize", "nav.optimize", Symbol.Setting);
        AddNavChildItem(optimizeGroup, "startup", "nav.startup", Symbol.List);

        var appsGroup = AddNavGroup("apps_group", "nav.group.apps", Symbol.AllApps);
        AddNavChildItem(appsGroup, "updates", "nav.updates", Symbol.Download);
        AddNavChildItem(appsGroup, "software", "nav.software", Symbol.Shop);
        AddNavChildItem(appsGroup, "uninstaller", "nav.uninstaller", Symbol.Delete);
        AddNavChildItem(appsGroup, "bloatware", "nav.bloatware", Symbol.AllApps);

        var toolsGroup = AddNavGroup("tools_group", "nav.group.tools", Symbol.Repair);
        AddNavChildItem(toolsGroup, "repair", "nav.repair", Symbol.Refresh);
        AddNavChildItem(toolsGroup, "toolbox", "nav.toolbox", Symbol.Repair);

        AddNavSeparator();
        AddNavItem("history", "nav.history", Symbol.Document);
        AddNavItem("settings", "nav.settings", Symbol.Setting, isFooter: true);

        Navigation_Internal.SelectionChanged += async (sender, args) =>
        {
            if (_suppressNavigationSelectionChanged)
            {
                return;
            }

            if (args.SelectedItem is NavigationViewItem item && item.Tag is string tag)
            {
                var targetTag = tag switch
                {
                    "cleanup_group" => "cleanup",
                    "optimize_group" => "optimize",
                    "apps_group" => "updates",
                    "tools_group" => "repair",
                    _ => tag
                };

                if (targetTag != tag && _navItems.TryGetValue(targetTag, out var childItem))
                {
                    item.IsExpanded = true;
                    _suppressNavigationSelectionChanged = true;
                    Navigation_Internal.SelectedItem = childItem;
                    _suppressNavigationSelectionChanged = false;
                }

                try
                {
                    await NavigateAsync(targetTag);
                }
                catch (Exception ex)
                {
                    SetStatus($"Error: {ex.Message}");
                }
            }
        };

        var rootGrid = new Grid
        {
            RequestedTheme = CurrentElementTheme,
            Background = AppBackgroundBrush(CurrentElementTheme)
        };
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var paletteAccelerator = new Microsoft.UI.Xaml.Input.KeyboardAccelerator
        {
            Key = Windows.System.VirtualKey.K,
            Modifiers = Windows.System.VirtualKeyModifiers.Control
        };
        paletteAccelerator.Invoked += async (s, e) =>
        {
            e.Handled = true;
            await CommandPaletteDialog.ShowAsync(this);
        };
        rootGrid.KeyboardAccelerators.Add(paletteAccelerator);

        Grid.SetRow(Navigation_Internal, 0);
        rootGrid.Children.Add(Navigation_Internal);

        Grid.SetRow(_notificationBar, 0);
        rootGrid.Children.Add(_notificationBar);

        var paletteButton = new Button
        {
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Children =
                {
                    new FontIcon { Glyph = "\uE721", FontSize = 12 },
                    new TextBlock { Text = "Ctrl + K", FontSize = 12, Opacity = 0.8 }
                }
            },
            Padding = new Thickness(10, 4, 10, 4),
            CornerRadius = new CornerRadius(4),
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Color.FromArgb(40, 128, 128, 128))
        };
        ToolTipService.SetToolTip(paletteButton, Translate("commandPalette.title"));
        paletteButton.Click += async (_, _) => await CommandPaletteDialog.ShowAsync(this);

        var activityFlyout = new Flyout
        {
            Content = new ScrollViewer
            {
                MaxHeight = 360,
                Content = _activityFlyoutContent
            }
        };
        activityFlyout.Opening += (_, _) =>
        {
            if (activityFlyout.Content is FrameworkElement flyoutRoot)
            {
                flyoutRoot.RequestedTheme = Navigation_Internal.ActualTheme;
            }
            RefreshActivityFlyout();
        };

        var activityButton = new Button
        {
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                Children =
                {
                    new FontIcon { Glyph = "\uE9D9", FontSize = 12 },
                    _activityCountBadge
                }
            },
            Padding = new Thickness(8, 3, 8, 3),
            CornerRadius = new CornerRadius(4),
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Color.FromArgb(40, 128, 128, 128)),
            Flyout = activityFlyout
        };
        ToolTipService.SetToolTip(activityButton, T("activity.title"));

        var statusBar = new Border
        {
            Padding = new Thickness(24, 4, 28, 8),
            Child = new Grid
            {
                Children =
                {
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Left,
                        Children = { paletteButton }
                    },
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 12,
                        Children = { _statusProgress, _statusText, activityButton }
                    }
                }
            }
        };
        Grid.SetRow(statusBar, 1);
        rootGrid.Children.Add(statusBar);

        Content = rootGrid;

        Closed += (s, e) =>
        {
            PersistWindowState();
            if (!_isClosing && _widgetWindow != null && Settings.WidgetEnabled)
            {
                // Widget is running — hide the main window instead of exiting.
                _isHidden = true;
                if (_scrollViewer.Content is BasePage activePage)
                {
                    activePage.OnNavigatedFrom();
                }
                try
                {
                    var hwnd = WindowNative.GetWindowHandle(this);
                    ShowWindow(hwnd, SW_HIDE);
                }
                catch
                {
                    // Best effort hide.
                }
                return;
            }

            _isClosing = true;
            if (_scrollViewer.Content is BasePage closingPage)
            {
                closingPage.OnNavigatedFrom();
            }
            _shutdownCts.Cancel();
            ToggleWidget(false);
            _ipcClient.Disconnect();
            Operations.Dispose();
            Application.Current.Exit();
        };
    }

    private void PersistWindowState()
    {
        if (_appWindow is not null && _appWindow.Size.Width >= 900 && _appWindow.Size.Height >= 600)
        {
            Settings.WindowWidth = _appWindow.Size.Width;
            Settings.WindowHeight = _appWindow.Size.Height;
        }

        Settings.IsNavigationPaneOpen = Navigation_Internal.IsPaneOpen;
        SettingsService.Save(Settings);
    }

    internal async Task CompleteStartupAsync(Action<string>? reportStartupStatus = null)
    {
        SetStatus(T("common.loading"));
        reportStartupStatus?.Invoke(T("splash.connectingServices"));
        var retentionDays = Settings.ReportRetentionDays;
        _ = Task.Run(() =>
        {
            Reports.PruneReports(retentionDays);
            TweakSnapshots.PruneSnapshots(retentionDays);
        });
        await _runnerConnectionTask;

        reportStartupStatus?.Invoke(T("splash.loadingOverview"));
        await RunStartupStageAsync(
            TimeSpan.FromSeconds(8),
            () =>
            {
                SessionState.SystemOverview = null;
                SessionState.SystemOverviewError ??= T("splash.stageTimedOut");
                SessionState.NetworkAdapters = [];
                SessionState.NetworkAdaptersError ??= T("splash.stageTimedOut");
            },
            RefreshSystemOverviewStateAsync,
            RefreshNetworkAdaptersStateAsync);

        reportStartupStatus?.Invoke(T("splash.loadingStartupApps"));
        await RunStartupStageAsync(
            TimeSpan.FromSeconds(20),
            () =>
            {
                SessionState.StartupError ??= T("splash.stageTimedOut");
                SessionState.UpdatesError ??= T("splash.stageTimedOut");
                SessionState.AppxError ??= T("splash.stageTimedOut");
            },
            RefreshStartupStateAsync,
            RefreshUpdatesStateAsync,
            RefreshAppxStateAsync);

        reportStartupStatus?.Invoke(T("splash.loadingMachineSettings"));
        await RunStartupStageAsync(
            TimeSpan.FromSeconds(12),
            () =>
            {
                SessionState.TweakStatesLoaded = true;
                SessionState.TweakStatesRevision++;
                SessionState.Winapp2Error ??= T("splash.stageTimedOut");
                SessionState.Winapp2Loaded = true;
                SessionState.Winapp2Revision++;
            },
            RefreshTweakStatesAsync,
            RefreshWinapp2StateAsync);

        reportStartupStatus?.Invoke(T("splash.preparingDashboard"));
        await RunStartupStageAsync(
            TimeSpan.FromSeconds(10),
            () =>
            {
                SessionState.HealthMetrics = null;
                SessionState.HealthMetricsError ??= T("splash.stageTimedOut");
                SessionState.DashboardRevision++;
            },
            RefreshHealthMetricsStateAsync);

        if (_navItems.TryGetValue("dashboard", out var dashboardItem))
        {
            _suppressNavigationSelectionChanged = true;
            Navigation_Internal.SelectedItem = dashboardItem;
            _suppressNavigationSelectionChanged = false;
        }

        await NavigateAsync("dashboard");
        SetStatus(T("common.ready"));

        if (Settings.WidgetEnabled)
        {
            DispatcherQueue.TryEnqueue(() => ToggleWidget(true));
        }

        _ = RunDeferredUpdateCheckAsync();
        _ = RunSmartAutopilotCheckAsync();
    }

    private async Task RunSmartAutopilotCheckAsync()
    {
        try
        {
            await Task.Delay(2500, _shutdownCts.Token);
            if (_isClosing)
            {
                return;
            }

            var freeBytes = ScheduledMaintenanceService.GetSystemDriveFreeSpaceBytes();
            if (!ScheduledMaintenanceService.ShouldTriggerLowDiskAutopilot(Settings, freeBytes))
            {
                return;
            }

            var tempTask = Catalog.GetById("cleanup.temp");
            var result = await Operations.RunAsync(
                T("settings.autopilot"),
                OperationCategory.Cleanup,
                async (reporter, token) =>
                {
                    reporter.Report(T("autopilot.runningTempCleanup"));
                    return await Cleanup.RunAsync(tempTask, Settings.ProtectedPaths, token);
                },
                canCancel: true,
                isExclusive: false,
                callerToken: _shutdownCts.Token);

            await SaveOperationReportAsync(result);
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_isClosing)
                {
                    ShowNotification(
                        T("settings.autopilot"),
                        F("autopilot.completedToast", Formatters.FormatBytes(result.FreedBytes)),
                        InfoBarSeverity.Success);
                }
            });
        }
        catch
        {
            // Background autopilot is non-intrusive.
        }
    }

    private async Task RunStartupStageAsync(
        TimeSpan timeout,
        Action markTimedOut,
        params Func<CancellationToken, Task>[] operations)
    {
        using var stageCancellation = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token);
        var stageTask = Task.WhenAll(operations.Select(operation => operation(stageCancellation.Token)));
        try
        {
            await stageTask.WaitAsync(timeout, _shutdownCts.Token);
        }
        catch (TimeoutException)
        {
            markTimedOut();
            stageCancellation.Cancel();
            _ = stageTask.ContinueWith(
                completed => _ = completed.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    internal async Task RefreshDashboardStateAsync(CancellationToken cancellationToken = default)
    {
        await Task.WhenAll(
            RefreshSystemOverviewStateAsync(cancellationToken),
            RefreshStartupStateAsync(cancellationToken),
            RefreshUpdatesStateAsync(cancellationToken));
        await RefreshHealthMetricsStateAsync(cancellationToken);
    }

    internal async Task RefreshSystemOverviewStateAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            SessionState.SystemOverview = await Status.GetAsync(cancellationToken);
            SessionState.SystemOverviewError = null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            SessionState.SystemOverview = null;
            SessionState.SystemOverviewError = ex.Message;
        }
    }

    internal async Task RefreshStartupStateAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            SessionState.StartupEntries = (await Startup.ScanAsync(cancellationToken)).ToArray();
            SessionState.StartupError = null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            SessionState.StartupEntries = [];
            SessionState.StartupError = ex.Message;
        }
        finally
        {
            SessionState.StartupLoaded = true;
            SessionState.StartupRevision++;
            SynchronizeCachedHealthDependencies();
        }
    }

    internal async Task RefreshUpdatesStateAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            SessionState.UpdatePackages = (await Winget.ScanAsync(cancellationToken)).ToArray();
            SessionState.UpdatesError = null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            SessionState.UpdatePackages = [];
            SessionState.UpdatesError = ex.Message;
        }
        finally
        {
            SessionState.UpdatesLoaded = true;
            SessionState.UpdatesRevision++;
            SynchronizeCachedHealthDependencies();
        }
    }

    internal async Task RefreshAppxStateAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            SessionState.AppxPackages = (await Uninstaller.ScanAppxPackagesAsync(cancellationToken)).ToArray();
            SessionState.AppxError = null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            SessionState.AppxPackages = [];
            SessionState.AppxError = ex.Message;
        }
        finally
        {
            SessionState.AppxLoaded = true;
            SessionState.AppxRevision++;
        }
    }

    internal async Task RefreshTweakStatesAsync(CancellationToken cancellationToken = default)
    {
        var states = new Dictionary<string, TweakStateResponse>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var state in await Tweaks.CheckAllTweakStatesAsync(cancellationToken))
            {
                states[state.Id] = state;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            foreach (var tweak in Tweaks.GetAllTweaks())
            {
                states[tweak.Id] = new TweakStateResponse { Id = tweak.Id, Error = ex.Message };
            }
        }

        SessionState.TweakStates = states;
        SessionState.TweakStatesLoaded = true;
        SessionState.TweakStatesRevision++;
    }

    internal void SetCachedTweakState(TweakStateResponse state)
    {
        var states = SessionState.TweakStates.ToDictionary(
            pair => pair.Key,
            pair => pair.Value,
            StringComparer.OrdinalIgnoreCase);
        states[state.Id] = state;
        SessionState.TweakStates = states;
        SessionState.TweakStatesLoaded = true;
        SessionState.TweakStatesRevision++;
    }

    internal async Task RefreshNetworkAdaptersStateAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            SessionState.NetworkAdapters = (await NetworkOptimizer.GetAdaptersAsync(cancellationToken)).ToArray();
            SessionState.NetworkAdaptersError = null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            SessionState.NetworkAdapters = [];
            SessionState.NetworkAdaptersError = ex.Message;
        }
        finally
        {
            SessionState.NetworkAdaptersLoaded = true;
            SessionState.NetworkAdaptersRevision++;
        }
    }

    internal async Task RefreshWinapp2StateAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            SessionState.Winapp2Entries = (await Winapp2
                .GetDetectedEntriesAsync(Settings.CustomWinapp2DatabasePath)
                .WaitAsync(cancellationToken)).ToArray();
            SessionState.Winapp2Error = null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            SessionState.Winapp2Entries = [];
            SessionState.Winapp2Error = ex.Message;
        }
        finally
        {
            SessionState.Winapp2Loaded = true;
            SessionState.Winapp2Revision++;
        }
    }

    internal async Task RefreshHealthMetricsStateAsync(CancellationToken cancellationToken)
    {
        var dependencyErrors = new List<string>();
        if (!string.IsNullOrWhiteSpace(SessionState.UpdatesError))
        {
            dependencyErrors.Add($"updates: {SessionState.UpdatesError}");
        }
        if (!string.IsNullOrWhiteSpace(SessionState.StartupError))
        {
            dependencyErrors.Add($"startup: {SessionState.StartupError}");
        }

        try
        {
            SessionState.HealthMetrics = await HealthCheckScanService.ScanAsync(
                Cleanup,
                Catalog,
                Winget,
                Startup,
                cancellationToken,
                SessionState.UpdatePackages,
                SessionState.StartupEntries,
                dependencyErrors,
                Settings.ProtectedPaths);
            SessionState.HealthMetricsError = null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            SessionState.HealthMetrics = null;
            SessionState.HealthMetricsError = ex.Message;
        }
        finally
        {
            SessionState.DashboardRevision++;
        }
    }

    private void SynchronizeCachedHealthDependencies()
    {
        if (SessionState.HealthMetrics is not { } metrics)
        {
            return;
        }

        var errors = metrics.Errors
            .Where(error => !error.StartsWith("updates:", StringComparison.OrdinalIgnoreCase)
                && !error.StartsWith("startup:", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (!string.IsNullOrWhiteSpace(SessionState.UpdatesError))
        {
            errors.Add($"updates: {SessionState.UpdatesError}");
        }
        if (!string.IsNullOrWhiteSpace(SessionState.StartupError))
        {
            errors.Add($"startup: {SessionState.StartupError}");
        }

        SessionState.HealthMetrics = metrics with
        {
            AvailableUpdates = SessionState.UpdatePackages.Count,
            HighImpactStartupItems = SessionState.StartupEntries.Count(
                entry => entry.Enabled && entry.Impact == StartupImpactLevel.High),
            Errors = errors
        };
        SessionState.DashboardRevision++;
    }

    private async Task RunDeferredUpdateCheckAsync()
    {
        try
        {
            await Task.Delay(1800, _shutdownCts.Token);
            if (_isClosing)
            {
                return;
            }

            DispatcherQueue.TryEnqueue(async () =>
            {
                if (!_isClosing)
                {
                    await CheckForUpdatesOnceAsync(_shutdownCts.Token);
                }
            });
        }
        catch (OperationCanceledException)
        {
            // Closing the main window cancels deferred startup work.
        }
        catch
        {
            // Background startup work should never block the main window.
        }
    }

    private async Task CheckForUpdatesOnceAsync(CancellationToken cancellationToken = default)
    {
        if (_updateCheckStarted || _isClosing)
        {
            return;
        }

        _updateCheckStarted = true;
        try
        {
            SetStatus(T("update.checking"));
            var update = await Updates.CheckLatestReleaseAsync(cancellationToken);
            if (_isClosing || cancellationToken.IsCancellationRequested)
            {
                return;
            }

            if (update is null)
            {
                SetStatus(T("common.ready"));
                return;
            }

            if (!update.IsUpdateAvailable)
            {
                SetStatus(T("update.latest"));
                return;
            }

            SetStatus(F("update.availableStatus", update.TagName));
            if (!_isClosing)
            {
                await ShowUpdateDialogAsync(update);
            }
            SetStatus(T("common.ready"));
        }
        catch (OperationCanceledException)
        {
            // App is shutting down.
        }
        catch
        {
            if (!_isClosing)
            {
                SetStatus(T("common.ready"));
            }
        }
    }

    private async Task ShowUpdateDialogAsync(AppUpdateInfo update)
    {
        var panel = new StackPanel { Spacing = 8, MaxWidth = 680 };
        panel.Children.Add(new TextBlock
        {
            Text = F("update.availableBody", update.LatestVersion, update.CurrentVersion),
            TextWrapping = TextWrapping.Wrap
        });
        if (!string.IsNullOrWhiteSpace(update.AssetName))
        {
            panel.Children.Add(new TextBlock
            {
                Text = update.AssetName,
                Opacity = 0.72,
                TextWrapping = TextWrapping.Wrap
            });
        }

        var dialog = new ContentDialog
        {
            Title = F("update.availableTitle", update.TagName),
            Content = panel,
            PrimaryButtonText = string.IsNullOrWhiteSpace(update.AssetUrl) ? T("update.openRelease") : T("update.download"),
            SecondaryButtonText = string.IsNullOrWhiteSpace(update.AssetUrl) ? string.Empty : T("update.openRelease"),
            CloseButtonText = T("common.close"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Navigation_Internal.XamlRoot
        };

        var result = await ShowThemedDialogAsync(dialog);
        if (result == ContentDialogResult.Primary)
        {
            OpenUrl(string.IsNullOrWhiteSpace(update.AssetUrl) ? update.ReleaseUrl : update.AssetUrl);
        }
        else if (result == ContentDialogResult.Secondary)
        {
            OpenUrl(update.ReleaseUrl);
        }
    }

    internal async Task NavigateToTagAsync(string tag)
    {
        if (_navItems.TryGetValue(tag, out var item))
        {
            if (_navParents.TryGetValue(tag, out var parent))
            {
                parent.IsExpanded = true;
            }

            if (!ReferenceEquals(Navigation_Internal.SelectedItem, item))
            {
                Navigation_Internal.SelectedItem = item;
            }
            else
            {
                await NavigateAsync(tag);
            }
        }
        else
        {
            await NavigateAsync(tag);
        }
    }

    internal async Task NavigateAsync(string tag)
    {
        CaptureCurrentPageScrollPosition();

        if (_scrollViewer.Content is BasePage activePage)
        {
            activePage.OnNavigatedFrom();
        }

        _currentPageTag = tag;
        var scrollRestoreVersion = ++_scrollRestoreVersion;
        _scrollViewer.Content = null;
        SetStatus(T("common.loading"));

        if (!_pages.TryGetValue(tag, out var page))
        {
            page = tag switch
            {
                "dashboard" => new DashboardPage(this),
                "cleanup" => new MaintenancePage(this, T("nav.cleanup"), "Cleanup", includePrivacy: true),
                "bloatware" => new BloatwarePage(this),
                "storage" => new StoragePage(this),
                "startup" => new StartupPage(this),
                "updates" => new UpdatesPage(this),
                "software" => new SoftwareInstallerPage(this),
                "uninstaller" => new UninstallerPage(this),
                "toolbox" => new ToolboxPage(this),
                "optimize" => new OptimizePage(this),
                "repair" => new MaintenancePage(this, T("nav.repair"), "Repair", includeOptimization: true),
                "history" => new HistoryPage(this),
                "settings" => new SettingsPage(this),
                _ => null
            };

            if (page != null)
            {
                _pages[tag] = page;
            }
        }

        if (page != null)
        {
            _scrollViewer.Content = page;
            try
            {
                await page.OnNavigatedToAsync();
            }
            catch (Exception ex)
            {
                SetStatus($"Navigation error: {ex.Message}");
            }

            RestorePageScrollPosition(tag, scrollRestoreVersion);
        }

        SetStatus(T("common.ready"));
    }

    private void CaptureCurrentPageScrollPosition()
    {
        if (_scrollViewer.Content is not null && !string.IsNullOrWhiteSpace(_currentPageTag))
        {
            _pageScrollOffsets[_currentPageTag] = Math.Max(0, _scrollViewer.VerticalOffset);
        }
    }

    private void RestorePageScrollPosition(string tag, int restoreVersion)
    {
        var targetOffset = _pageScrollOffsets.TryGetValue(tag, out var savedOffset)
            ? Math.Max(0, savedOffset)
            : 0;

        void ApplyScrollPosition()
        {
            if (restoreVersion != _scrollRestoreVersion ||
                !_currentPageTag.Equals(tag, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _scrollViewer.UpdateLayout();
            _scrollViewer.ChangeView(null, targetOffset, null, disableAnimation: true);
        }

        ApplyScrollPosition();
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, ApplyScrollPosition);
    }

    internal async Task ChangeLanguageAsync(AppLanguage language)
    {
        Localization.CurrentLanguage = language;
        Settings.Language = language;
        var saved = SettingsService.Save(Settings);
        if (_ipcClient.IsConnected)
        {
            try
            {
                var payload = System.Text.Json.JsonSerializer.Serialize(new SettingsPayload { Language = language.ToString() });
                await _ipcClient.SendRequestAsync("SaveSettings", payload);
            }
            catch { }
        }
        RefreshShellText();
        _pages.Clear();
        await NavigateAsync("settings");
        SetStatus(saved ? T("settings.saved") : F("settings.saveFailed", SettingsService.SettingsPath));
    }

    internal string Translate(string key)
    {
        return T(key);
    }

    internal string FormatTranslation(string key, params object[] args)
    {
        return F(key, args);
    }

    internal string TaskLabel_Internal(MaintenanceTask task)
    {
        return TaskLabel(task);
    }

    internal string TaskDescription_Internal(MaintenanceTask task)
    {
        return TaskDescription(task);
    }

    internal string TaskImpact_Internal(MaintenanceTask task)
    {
        return TaskImpact(task);
    }

    internal async Task ShowDialogAsync_Internal(string title, object content, string closeText)
    {
        await ShowDialogAsync(title, content, closeText);
    }

    internal async Task ShowRunResultAsync_Internal(TaskRunResult result)
    {
        await ShowRunResultAsync(result);
    }

    internal void SetStatusText(string text)
    {
        SetStatus(text);
    }

    internal void SetStatusText(string text, bool isBusy)
    {
        SetStatus(text, isBusy);
    }

    internal Task<ContentDialogResult> ShowThemedDialogAsync(ContentDialog dialog)
    {
        dialog.XamlRoot = Navigation_Internal.XamlRoot;
        dialog.RequestedTheme = Navigation_Internal.ActualTheme;
        return dialog.ShowAsync().AsTask();
    }

    internal async Task SaveOperationReportAsync(TaskRunResult result)
    {
        try
        {
            await Reports.SaveAsync(result, _shutdownCts.Token);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            Debug.WriteLine($"Operation report could not be saved: {ex.Message}");
        }
    }

    internal async Task PreviewTaskAsync(MaintenanceTask task)
    {
        SetStatus(F("status.scanningTask", TaskLabel(task)));
        var preview = await Cleanup.PreviewAsync(task, Settings.ProtectedPaths);
        var panel = new StackPanel { Spacing = 8, MaxWidth = 720 };
        panel.Children.Add(new TextBlock { Text = preview.Summary, FontSize = 18, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });

        var detailsPanel = new StackPanel { Spacing = 6 };
        var hasDetails = false;

        foreach (var warning in Localization.PreviewWarnings(preview))
        {
            detailsPanel.Children.Add(new TextBlock { Text = warning, Foreground = new SolidColorBrush(Colors.DarkOrange), TextWrapping = TextWrapping.Wrap });
            hasDetails = true;
        }

        foreach (var command in preview.PlannedCommands)
        {
            detailsPanel.Children.Add(new TextBlock { Text = command, FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Cascadia Mono"), TextWrapping = TextWrapping.Wrap });
            hasDetails = true;
        }

        foreach (var target in preview.Targets.Take(100))
        {
            detailsPanel.Children.Add(new TextBlock
            {
                Text = F("preview.targetLine", target.Name, Formatters.FormatBytes(target.Bytes), target.FileCount, target.Status),
                TextWrapping = TextWrapping.Wrap,
                Opacity = target.Exists ? 0.9 : 0.55
            });
            hasDetails = true;
        }

        if (preview.Targets.Count > 100)
        {
            detailsPanel.Children.Add(new TextBlock { Text = F("preview.moreTargets", preview.Targets.Count - 100), Opacity = 0.65 });
            hasDetails = true;
        }

        if (hasDetails)
        {
            var scrollViewer = new ScrollViewer
            {
                Content = detailsPanel,
                MaxHeight = 320,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Margin = new Thickness(0, 8, 0, 0)
            };
            panel.Children.Add(scrollViewer);
        }

        SetStatus(T("common.ready"));
        await ShowDialogAsync(F("preview.title", TaskLabel(task)), panel, T("common.close"));
    }

    public static void ElevateApplication()
    {
        if (SystemStatusService.IsAdministrator())
        {
            return;
        }

        if (AppRestartService.ScheduleRestartAsAdministrator())
        {
            Application.Current.Exit();
        }
    }

    private static string? GetRunnerPipeName()
    {
        var args = Environment.GetCommandLineArgs();
        var shouldConnect = args.Any(arg => arg.Equals(AppProcessLauncher.ConnectRunnerArgument, StringComparison.OrdinalIgnoreCase)) &&
                            !args.Any(arg => arg.Equals(AppProcessLauncher.StandaloneArgument, StringComparison.OrdinalIgnoreCase));
        return shouldConnect ? AppProcessLauncher.GetRunnerPipeName(args) : null;
    }

    internal async Task RunTaskAsync(MaintenanceTask task)
    {
        if (task.RequiresAdmin && !SystemStatusService.IsAdministrator())
        {
            var dialog = new ContentDialog
            {
                Title = T("admin.title"),
                Content = new TextBlock
                {
                    Text = F("admin.message", TaskLabel(task)),
                    TextWrapping = TextWrapping.Wrap
                },
                PrimaryButtonText = T("admin.elevateButton"),
                CloseButtonText = T("common.close"),
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = Navigation_Internal.XamlRoot
            };

            var dialogResult = await ShowThemedDialogAsync(dialog);
            if (dialogResult == ContentDialogResult.Primary)
            {
                ElevateApplication();
            }
            return;
        }

        if (task.RequiresConfirmation || task.RiskLevel == RiskLevel.High)
        {
            var confirmed = await ConfirmAsync(task);
            if (!confirmed)
            {
                return;
            }
        }

        SetStatus(F("status.runningTask", TaskLabel(task)));
        var result = await Execution.RunAsync(task, Settings.ProtectedPaths);
        SetStatus(T("common.ready"));
        await ShowRunResultAsync(result);
    }

    private async Task<bool> ConfirmAsync(MaintenanceTask task)
    {
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock { Text = TaskDescription(task), TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(new TextBlock { Text = F("confirm.risk", Localization.RiskName(task.RiskLevel)), Foreground = RiskBrush(task.RiskLevel) });
        panel.Children.Add(new TextBlock { Text = TaskImpact(task), TextWrapping = TextWrapping.Wrap, Opacity = 0.75 });
        if (task.CanRollback)
        {
            panel.Children.Add(new TextBlock { Text = T("confirm.restorePoint"), TextWrapping = TextWrapping.Wrap });
        }

        var dialog = new ContentDialog
        {
            Title = F("confirm.runQuestion", TaskLabel(task)),
            Content = panel,
            PrimaryButtonText = T("common.run"),
            CloseButtonText = T("common.cancel"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = Navigation_Internal.XamlRoot
        };

        return await ShowThemedDialogAsync(dialog) == ContentDialogResult.Primary;
    }

    private async Task ShowRunResultAsync(TaskRunResult result)
    {
        var panel = new StackPanel { Spacing = 8, MaxWidth = 720 };
        panel.Children.Add(new TextBlock { Text = result.Success ? T("run.completed") : T("run.completedWarnings"), FontSize = 18, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        panel.Children.Add(new TextBlock { Text = F("run.summary", Formatters.FormatBytes(result.FreedBytes), result.FilesRemoved, result.FilesSkipped), TextWrapping = TextWrapping.Wrap });

        var logPanel = new StackPanel { Spacing = 6 };
        var hasDetails = false;

        foreach (var message in result.Messages.Where(message => !string.IsNullOrWhiteSpace(message)).Take(100))
        {
            logPanel.Children.Add(new TextBox 
            { 
                Text = message, 
                TextWrapping = TextWrapping.Wrap, 
                IsReadOnly = true,
                BorderThickness = new Thickness(0),
                Background = new SolidColorBrush(Colors.Transparent),
                Opacity = 0.8 
            });
            hasDetails = true;
        }

        foreach (var error in result.Errors.Where(error => !string.IsNullOrWhiteSpace(error)).Take(100))
        {
            logPanel.Children.Add(new TextBox 
            { 
                Text = error, 
                TextWrapping = TextWrapping.Wrap, 
                IsReadOnly = true,
                BorderThickness = new Thickness(0),
                Background = new SolidColorBrush(Colors.Transparent),
                Foreground = new SolidColorBrush(Colors.IndianRed) 
            });
            hasDetails = true;
        }

        if (hasDetails)
        {
            var scrollViewer = new ScrollViewer
            {
                Content = logPanel,
                MaxHeight = 320,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Margin = new Thickness(0, 8, 0, 0)
            };
            panel.Children.Add(scrollViewer);
        }

        await ShowDialogAsync(LocalizeTaskLabel(result.TaskId, result.TaskLabel), panel, T("common.close"));
    }

    internal async Task ScanWingetAsync(StackPanel resultPanel)
    {
        SetStatus(T("updates.scanning"));
        resultPanel.Children.Clear();
        try
        {
            await RefreshUpdatesStateAsync();
            if (!string.IsNullOrWhiteSpace(SessionState.UpdatesError))
            {
                throw new InvalidOperationException(SessionState.UpdatesError);
            }

            var packages = SessionState.UpdatePackages;
            resultPanel.Children.Add(SectionTitle(F("updates.packageUpdates", packages.Count)));
            foreach (var package in packages)
            {
                resultPanel.Children.Add(PackageRow(package));
            }
        }
        catch (Exception ex)
        {
            resultPanel.Children.Add(new TextBlock
            {
                Text = F("updates.scanFailed", ex.Message),
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(Colors.IndianRed)
            });
        }
        finally
        {
            SetStatus(T("common.ready"));
        }
    }

    private Border PackageRow(WingetPackage package)
    {
        return Card_Helper(package.Name, $"{package.Id}\n{package.InstalledVersion} -> {package.AvailableVersion} / {package.Source}", T("common.open"), (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo { FileName = $"https://winget.run/pkg/{package.Id}", UseShellExecute = true }); } catch { }
        });
    }

    private static Border Card_Helper(string title, string body, string buttonText, RoutedEventHandler action)
    {
        var border = new Border
        {
            Padding = new Thickness(14),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Colors.LightGray),
            Background = new SolidColorBrush(Color.FromArgb(18, 128, 128, 128))
        };

        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var text = new StackPanel { Spacing = 4 };
        text.Children.Add(new TextBlock { Text = title, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        text.Children.Add(new TextBlock { Text = body, TextWrapping = TextWrapping.Wrap, Opacity = 0.7 });
        grid.Children.Add(text);

        var button = new Button { Content = buttonText, MinWidth = 86 };
        button.Click += action;
        Grid.SetColumn(button, 1);
        grid.Children.Add(button);

        border.Child = grid;
        return border;
    }

    private static TextBlock SectionTitle(string text)
    {
        return new TextBlock { Text = text, FontSize = 18, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 8, 0, 0) };
    }

    private async Task ShowDialogAsync(string title, object content, string closeText)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = content,
            CloseButtonText = closeText,
            XamlRoot = Navigation_Internal.XamlRoot
        };

        await ShowThemedDialogAsync(dialog);
    }

    private void SetStatus(string text, bool? isBusyOverride = null)
    {
        var displayText = text;
        if (text == T("common.ready"))
        {
            var isAdmin = SystemStatusService.IsAdministrator();
            if (isAdmin)
            {
                displayText += T("common.adminBadge");
            }
        }

        _statusText.Text = displayText;
        var brush = GetStatusBrush(text);
        _statusText.Foreground = brush;

        var isBusy = isBusyOverride ?? (Operations.HasActiveOperations || StatusStateService.InferIsBusy(text));

        _statusProgress.Visibility = isBusy ? Visibility.Visible : Visibility.Collapsed;
        _statusProgress.Foreground = brush;
    }

    internal void ShowNotification(string title, string message, InfoBarSeverity severity = InfoBarSeverity.Informational)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            _notificationBar.Title = title;
            _notificationBar.Message = message;
            _notificationBar.Severity = severity;
            _notificationBar.IsOpen = true;
            _notificationTimer.Stop();
            _notificationTimer.Start();
        });
    }

    private void RefreshActivityFlyout()
    {
        _activityFlyoutContent.Children.Clear();
        _activityFlyoutContent.Children.Add(new TextBlock
        {
            Text = T("activity.title"),
            FontSize = 15,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        });

        var active = Operations.ActiveOperations;
        if (active.Count > 0)
        {
            _activityFlyoutContent.Children.Add(new TextBlock
            {
                Text = T("activity.activeSection"),
                FontSize = 12,
                Opacity = 0.72,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
            });

            foreach (var op in active)
            {
                var row = new Grid { ColumnSpacing = 8 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var textStack = new StackPanel { Spacing = 2 };
                textStack.Children.Add(new TextBlock
                {
                    Text = op.Title,
                    FontSize = 13,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
                if (!string.IsNullOrWhiteSpace(op.CurrentStep))
                {
                    textStack.Children.Add(new TextBlock
                    {
                        Text = op.CurrentStep,
                        FontSize = 11,
                        Opacity = 0.75,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    });
                }
                Grid.SetColumn(textStack, 0);
                row.Children.Add(textStack);

                if (op.CanCancel)
                {
                    var cancelBtn = new Button
                    {
                        Content = T("common.cancel"),
                        Padding = new Thickness(8, 3, 8, 3),
                        FontSize = 11
                    };
                    var capturedOp = op;
                    cancelBtn.Click += (_, _) => capturedOp.Cancel();
                    Grid.SetColumn(cancelBtn, 1);
                    row.Children.Add(cancelBtn);
                }

                _activityFlyoutContent.Children.Add(row);
            }
        }

        var recent = Operations.RecentOperations.Take(8).ToList();
        if (recent.Count > 0)
        {
            _activityFlyoutContent.Children.Add(new TextBlock
            {
                Text = T("activity.recentSection"),
                FontSize = 12,
                Opacity = 0.72,
                Margin = new Thickness(0, 4, 0, 0),
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
            });

            foreach (var rec in recent)
            {
                var statusColor = rec.State switch
                {
                    OperationState.Succeeded => Colors.MediumSeaGreen,
                    OperationState.Canceled => Colors.DarkOrange,
                    OperationState.Failed => Colors.IndianRed,
                    _ => Colors.Gray
                };

                var itemRow = new Grid { ColumnSpacing = 8 };
                itemRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                itemRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                itemRow.Children.Add(new TextBlock
                {
                    Text = rec.Title,
                    FontSize = 12,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center
                });

                var badge = new TextBlock
                {
                    Text = $"{rec.State} ({rec.Elapsed.TotalSeconds:0.0}s)",
                    FontSize = 11,
                    Foreground = new SolidColorBrush(statusColor),
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(badge, 1);
                itemRow.Children.Add(badge);

                _activityFlyoutContent.Children.Add(itemRow);
            }
        }

        if (active.Count == 0 && recent.Count == 0)
        {
            _activityFlyoutContent.Children.Add(new TextBlock
            {
                Text = T("activity.empty"),
                FontSize = 12,
                Opacity = 0.65
            });
        }
    }

    private void OnOperationsChanged()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            _activityCountBadge.Text = Operations.ActiveOperations.Count.ToString();
            RefreshActivityFlyout();
            if (Operations.HasActiveOperations)
            {
                var currentOp = Operations.ActiveOperations.LastOrDefault();
                if (currentOp != null)
                {
                    UpdateStatusBarFromOperation(currentOp);
                }
            }
            else
            {
                _statusProgress.Visibility = Visibility.Collapsed;
                _statusProgress.IsIndeterminate = true;
                _statusProgress.Value = 0;
            }
        });
    }

    private void OnOperationProgressChanged(OperationHandle op)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (op.IsActive)
            {
                UpdateStatusBarFromOperation(op);
            }
        });
    }

    private void UpdateStatusBarFromOperation(OperationHandle op)
    {
        _statusProgress.Visibility = Visibility.Visible;
        if (op.ProgressPercent.HasValue)
        {
            _statusProgress.IsIndeterminate = false;
            _statusProgress.Value = op.ProgressPercent.Value;
        }
        else
        {
            _statusProgress.IsIndeterminate = true;
        }

        var text = string.IsNullOrWhiteSpace(op.CurrentStep) ? op.Title : $"{op.Title}: {op.CurrentStep}";
        _statusText.Text = text;
        var brush = GetStatusBrush(text);
        _statusText.Foreground = brush;
        _statusProgress.Foreground = brush;
    }

    private SolidColorBrush GetStatusBrush(string text)
    {
        var state = StatusStateService.GetVisualState(text);
        return state switch
        {
            StatusVisualState.Ready or StatusVisualState.Success => new SolidColorBrush(Colors.MediumSeaGreen),
            StatusVisualState.Warning => new SolidColorBrush(Colors.DarkOrange),
            StatusVisualState.Busy => new SolidColorBrush(Colors.DeepSkyBlue),
            _ => new SolidColorBrush(Colors.Gray)
        };
    }

    private static SolidColorBrush RiskBrush(RiskLevel risk)
    {
        return risk switch
        {
            RiskLevel.Safe => new SolidColorBrush(Colors.SeaGreen),
            RiskLevel.Medium => new SolidColorBrush(Colors.DarkOrange),
            RiskLevel.High => new SolidColorBrush(Colors.IndianRed),
            _ => new SolidColorBrush(Colors.Gray)
        };
    }

    private string T(string key)
    {
        return Localization.Get(key);
    }

    private string F(string key, params object[] args)
    {
        return Localization.Format(key, args);
    }

    private string TaskLabel(MaintenanceTask task)
    {
        return Localization.TaskLabel(task.Id, task.Label);
    }

    private string TaskDescription(MaintenanceTask task)
    {
        return Localization.TaskDescription(task.Id, task.Description);
    }

    private string TaskImpact(MaintenanceTask task)
    {
        return Localization.TaskImpact(task.Id, task.EstimatedImpact);
    }

    private string LocalizeTaskLabel(string taskId, string fallback)
    {
        var key = $"task.{taskId}.label";
        var value = Localization.Get(key);
        return value == key ? fallback : value;
    }

    private void RefreshShellText()
    {
        Title = T("app.title");
        Navigation_Internal.PaneTitle = T("app.paneTitle");
        SetStatus(T("common.ready"));

        foreach (var pair in _navItems)
        {
            pair.Value.Content = T(GetNavKey(pair.Key));
        }
    }

    internal async Task ApplyThemeAsync_Internal(AppTheme theme)
    {
        ApplyTheme(theme);
        _pages.Clear();
        await NavigateAsync(_currentPageTag ?? "settings");
    }

    internal void ApplyWinUiStyle_Internal(AppWinUiStyle style)
    {
        ApplyWinUiStyle(style);
    }

    private void ApplyTheme(AppTheme theme)
    {
        var elementTheme = theme switch
        {
            AppTheme.Light => ElementTheme.Light,
            AppTheme.Dark => ElementTheme.Dark,
            _ => ElementTheme.Default
        };
        CurrentElementTheme = elementTheme;
        Navigation_Internal.RequestedTheme = elementTheme;
        _activityFlyoutContent.RequestedTheme = elementTheme;
        if (Content is FrameworkElement fe)
        {
            fe.RequestedTheme = elementTheme;
        }
        if (Content is Grid rootGrid)
        {
            rootGrid.Background = AppBackgroundBrush(elementTheme);
        }
        if (_widgetWindow != null && _widgetWindow.Content is FrameworkElement widgetFe)
        {
            widgetFe.RequestedTheme = elementTheme;
        }
    }

    private void ApplyWinUiStyle(AppWinUiStyle style)
    {
        SystemBackdrop = style switch
        {
            AppWinUiStyle.Mica => new MicaBackdrop(),
            AppWinUiStyle.Acrylic => new DesktopAcrylicBackdrop(),
            AppWinUiStyle.Solid => null,
            _ => new MicaBackdrop()
        };
    }

    private static SolidColorBrush AppBackgroundBrush(ElementTheme theme)
    {
        var resolvedTheme = theme == ElementTheme.Default
            ? Application.Current.RequestedTheme == ApplicationTheme.Dark ? ElementTheme.Dark : ElementTheme.Light
            : theme;

        return resolvedTheme == ElementTheme.Dark
            ? new SolidColorBrush(Color.FromArgb(255, 18, 22, 29))
            : new SolidColorBrush(Color.FromArgb(255, 244, 247, 251));
    }

    private static string GetNavKey(string tag)
    {
        return tag switch
        {
            "dashboard" => "nav.dashboard",
            "cleanup_group" => "nav.group.cleanup",
            "cleanup" => "nav.cleanup",
            "bloatware" => "nav.bloatware",
            "storage" => "nav.storage",
            "optimize_group" => "nav.group.optimize",
            "startup" => "nav.startup",
            "apps_group" => "nav.group.apps",
            "updates" => "nav.updates",
            "software" => "nav.software",
            "uninstaller" => "nav.uninstaller",
            "optimize" => "nav.optimize",
            "tools_group" => "nav.group.tools",
            "repair" => "nav.repair",
            "toolbox" => "nav.toolbox",
            "history" => "nav.history",
            "settings" => "nav.settings",
            _ => tag
        };
    }

    private NavigationViewItem AddNavGroup(string groupTag, string localizationKey, Symbol symbol)
    {
        var groupItem = new NavigationViewItem
        {
            Content = T(localizationKey),
            Tag = groupTag,
            Icon = new SymbolIcon(symbol),
            SelectsOnInvoked = false
        };
        _navItems[groupTag] = groupItem;
        Navigation_Internal.MenuItems.Add(groupItem);
        return groupItem;
    }

    private void AddNavChildItem(NavigationViewItem parent, string tag, string localizationKey, Symbol symbol)
    {
        var childItem = new NavigationViewItem
        {
            Content = T(localizationKey),
            Tag = tag,
            Icon = new SymbolIcon(symbol)
        };
        _navItems[tag] = childItem;
        _navParents[tag] = parent;
        parent.MenuItems.Add(childItem);
    }

    private void AddNavItem(string tag, string localizationKey, Symbol symbol, bool isFooter = false)
    {
        var item = new NavigationViewItem
        {
            Content = T(localizationKey),
            Tag = tag,
            Icon = new SymbolIcon(symbol)
        };
        _navItems[tag] = item;
        if (isFooter)
        {
            Navigation_Internal.FooterMenuItems.Add(item);
        }
        else
        {
            Navigation_Internal.MenuItems.Add(item);
        }
    }

    private void AddNavSeparator()
    {
        Navigation_Internal.MenuItems.Add(new NavigationViewItemSeparator());
    }

    internal static void OpenFolder_Internal(string path)
    {
        OpenFolder(path);
    }

    internal static void OpenFile_Internal(string path)
    {
        OpenFile(path);
    }

    internal static void OpenContainingFolder_Internal(string command)
    {
        OpenContainingFolder(command);
    }

    private static void OpenFolder(string path)
    {
        Directory.CreateDirectory(path);
        Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
    }

    private static void OpenFile(string path)
    {
        if (File.Exists(path))
        {
            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
        }
    }

    private static void OpenContainingFolder(string command)
    {
        var path = command.Trim('"');
        if (!File.Exists(path))
        {
            return;
        }

        var dirPath = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(dirPath))
        {
            return;
        }

        Process.Start(new ProcessStartInfo { FileName = dirPath, UseShellExecute = true });
    }

    private static void OpenUrl(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
        {
            Process.Start(new ProcessStartInfo { FileName = uri.AbsoluteUri, UseShellExecute = true });
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    private const int SW_RESTORE = 9;
    private const int SW_HIDE = 0;
    private const int SW_SHOW = 5;

    public void BringToForeground()
    {
        Activate();
        try
        {
            var hwnd = WindowNative.GetWindowHandle(this);
            ShowWindow(hwnd, SW_RESTORE);
            SetForegroundWindow(hwnd);
        }
        catch
        {
            // Best effort
        }
    }

    internal void ToggleWidget(bool enable)
    {
        if (enable)
        {
            if (_widgetWindow == null)
            {
                _widgetWindow = new MiniToolbarWindow(this);
                _widgetWindow.Closed += (s, e) =>
                {
                    _widgetWindow = null;
                    if (!_isClosing && Settings.WidgetEnabled)
                    {
                        Settings.WidgetEnabled = false;
                        SettingsService.Save(Settings);
                    }

                    // If the main window is hidden and widget is closed, exit the app.
                    if (_isHidden)
                    {
                        ExitApp();
                    }
                };
                _widgetWindow.Activate();
            }
        }
        else
        {
            _widgetWindow?.Close();
            _widgetWindow = null;
        }
    }

    internal void ShowMainWindow()
    {
        _isHidden = false;
        try
        {
            var hwnd = WindowNative.GetWindowHandle(this);
            ShowWindow(hwnd, SW_SHOW);
            ShowWindow(hwnd, SW_RESTORE);
            SetForegroundWindow(hwnd);
        }
        catch
        {
            // Best effort restore.
        }
        Activate();
        if (_scrollViewer.Content is BasePage currentPage)
        {
            _ = currentPage.OnNavigatedToAsync();
        }
    }

    internal void ExitApp()
    {
        _isClosing = true;
        _isHidden = false;
        _shutdownCts.Cancel();
        ToggleWidget(false);
        _ipcClient.Disconnect();
        Operations.Dispose();
        try
        {
            Close();
        }
        catch
        {
            // Window may already be closed.
        }
        Application.Current.Exit();
    }
}
