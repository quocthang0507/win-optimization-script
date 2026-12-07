using WinOptimizationApp.Models;
using WinOptimizationApp.Services;

namespace WinOptimizationApp.Views;

public sealed partial class MaintenancePage : BasePage
{
    private readonly bool _includeWinapp2;
    private readonly bool _includeOneClick;
    private readonly Dictionary<string, CheckBox> _oneClickSelections = new(StringComparer.OrdinalIgnoreCase);
    private Button? _oneClickRunButton;
    private Button? _oneClickStopButton;
    private ProgressBar? _oneClickProgress;
    private TextBlock? _oneClickStatus;
    private CancellationTokenSource? _oneClickCancellation;
    private bool _oneClickRunning;
    private readonly OneClickOperationState _oneClickState = new();
    private TextBlock? _oneClickSelectionSummary;
    private UIElement? _winapp2Panel;
    private int _appliedWinapp2Revision = -1;

    public MaintenancePage(
        MainWindow mainWindow,
        string title,
        string group,
        bool includePrivacy = false,
        bool includeOptimization = false) : base(mainWindow)
    {
        _includeWinapp2 = includePrivacy;
        _includeOneClick = group.Equals("Cleanup", StringComparison.OrdinalIgnoreCase);
        AddHeader(title, T("taskPage.subtitle"));

        var groups = new List<string> { group };
        if (includePrivacy)
        {
            groups.Add("Privacy");
        }

        if (includeOptimization)
        {
            groups.Add("Optimization");
        }

        if (!SystemStatusService.IsAdministrator())
        {
            var hasAdminTasks = groups.Any(g => MainWindow.Catalog.ByGroup(g).Any(t => t.RequiresAdmin));
            if (hasAdminTasks)
            {
                MainContent.Children.Add(CreateAdminWarningBanner());
            }
        }

        if (_includeOneClick)
        {
            MainContent.Children.Add(OneClickPanel());
            MainContent.Children.Add(StorageSensePanel());
        }

        if (includePrivacy)
        {
            MainContent.Children.Add(PrivacyCleanerPanel());
            MainContent.Children.Add(CookieKeepListPanel());
        }

        foreach (var groupName in groups)
        {
            MainContent.Children.Add(SectionTitle(MainWindow.Localization.GroupName(groupName)));
            foreach (var task in MainWindow.Catalog.ByGroup(groupName))
            {
                AddTaskRow(task);
            }
        }
    }

    public override async Task OnNavigatedToAsync()
    {
        if (!_includeWinapp2)
        {
            return;
        }

        if (!MainWindow.SessionState.Winapp2Loaded)
        {
            await MainWindow.RefreshWinapp2StateAsync();
        }

        if (_appliedWinapp2Revision == MainWindow.SessionState.Winapp2Revision)
        {
            return;
        }

        if (_winapp2Panel != null)
        {
            MainContent.Children.Remove(_winapp2Panel);
        }

        _winapp2Panel = MainWindow.SessionState.Winapp2Entries.Count > 0
            ? Winapp2CleanerPanel(MainWindow.SessionState.Winapp2Entries)
            : !string.IsNullOrWhiteSpace(MainWindow.SessionState.Winapp2Error)
                ? InfoBlock(MainWindow.SessionState.Winapp2Error!)
                : null;
        if (_winapp2Panel != null)
        {
            MainContent.Children.Add(_winapp2Panel);
        }

        _appliedWinapp2Revision = MainWindow.SessionState.Winapp2Revision;
    }

    private void AddTaskRow(MaintenanceTask task)
    {
        var row = new Border
        {
            Padding = new Thickness(14),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            BorderBrush = ThemeBorderBrush(),
            Background = ThemeCardBackground()
        };

        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var text = new StackPanel { Spacing = 4 };
        text.Children.Add(new TextBlock { Text = MainWindow.TaskLabel_Internal(task), FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        text.Children.Add(new TextBlock { Text = MainWindow.TaskDescription_Internal(task), TextWrapping = TextWrapping.Wrap, Opacity = 0.75 });
        text.Children.Add(new TextBlock { Text = MainWindow.TaskImpact_Internal(task), TextWrapping = TextWrapping.Wrap, Opacity = 0.65 });
        Grid.SetColumn(text, 0);
        grid.Children.Add(text);

        var risk = RiskBadge(task.RiskLevel, MainWindow.Localization.RiskName(task.RiskLevel));
        Grid.SetColumn(risk, 1);
        grid.Children.Add(risk);

        var actions = new AdaptiveWrapPanel { Spacing = 8 };
        if (task.CanPreview)
        {
            actions.Children.Add(IconButton(Symbol.Find, T("common.scan"), async (_, _) => await MainWindow.PreviewTaskAsync(task)));
        }
        actions.Children.Add(IconButton(Symbol.Play, T("common.run"), async (_, _) => await MainWindow.RunTaskAsync(task)));
        Grid.SetColumn(actions, 2);
        grid.Children.Add(actions);

        row.Child = grid;
        MainContent.Children.Add(row);
    }

    private Border PrivacyCleanerPanel()
    {
        var stack = new StackPanel { Spacing = 10 };
        stack.Children.Add(SectionTitle(T("privacy.cleaner")));
        stack.Children.Add(InfoBlock(T("privacy.cleanerDesc")));

        foreach (var item in PrivacyCleanerCatalog.BuildDefault())
        {
            stack.Children.Add(PrivacyCleanerRow(item));
        }

        return new Border
        {
            Padding = new Thickness(16),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            BorderBrush = ThemeBorderBrush(),
            Background = ThemeCardBackground(),
            Child = stack
        };
    }

    private Grid PrivacyCleanerRow(PrivacyCleanupItem item)
    {
        var row = new Grid { ColumnSpacing = 12, MinHeight = 44 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(132) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var risk = RiskBadge(item.RiskLevel, MainWindow.Localization.RiskName(item.RiskLevel));
        Grid.SetColumn(risk, 0);
        row.Children.Add(risk);

        var text = new StackPanel { Spacing = 2 };
        text.Children.Add(new TextBlock
        {
            Text = LocalizedPrivacyValue(item.Id, "label", item.Label),
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        text.Children.Add(new TextBlock
        {
            Text = $"{LocalizedPrivacyValue(item.Id, "source", item.Source)} / {LocalizedPrivacyValue(item.Id, "recommendation", item.Recommendation)}",
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.72
        });
        Grid.SetColumn(text, 1);
        row.Children.Add(text);

        var stateText = item.IsSensitive
            ? T("privacy.sensitive")
            : item.IsSelectedByDefault ? T("privacy.defaultSelected") : T("privacy.optional");
        var state = new TextBlock
        {
            Text = stateText,
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = item.IsSensitive ? 0.92 : 0.72,
            Foreground = item.IsSensitive ? Brush(Microsoft.UI.Colors.IndianRed) : null
        };
        Grid.SetColumn(state, 2);
        row.Children.Add(state);

        var action = new Button
        {
            Content = item.CanCleanAutomatically ? T("common.run") : T("common.scan"),
            MinWidth = 82,
            IsEnabled = item.CanCleanAutomatically && MainWindow.Catalog.TryGetById(item.Id, out _)
        };
        ToolTipService.SetToolTip(action, item.CanCleanAutomatically ? T("common.run") : T("privacy.previewOnly"));
        action.Click += async (_, _) =>
        {
            if (MainWindow.Catalog.TryGetById(item.Id, out var task))
            {
                await MainWindow.RunTaskAsync(task);
            }
        };
        Grid.SetColumn(action, 3);
        row.Children.Add(action);

        return row;
    }

    private string LocalizedPrivacyValue(string itemId, string field, string fallback)
    {
        var key = $"privacy.item.{itemId}.{field}";
        var value = T(key);
        return value == key ? fallback : value;
    }

    private Border Winapp2CleanerPanel(IReadOnlyList<CleanerEntry> entries)
    {
        var customDatabase = IsCustomWinapp2DatabaseActive();
        var stack = new StackPanel { Spacing = 10 };
        stack.Children.Add(SectionTitle(T("winapp2.title")));
        stack.Children.Add(InfoBlock(F("winapp2.detected", entries.Count)));
        stack.Children.Add(InfoBlock(T("winapp2.selectionSafety")));

        var row = new Grid { ColumnSpacing = 12, MinHeight = 44 };
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // Dropdown with Checkboxes (ListView inside Flyout)
        var dropDownBtn = new DropDownButton
        {
            Content = F("winapp2.selectApps", entries.Count(e => e.CanSelectByDefault(customDatabase))),
            HorizontalAlignment = HorizontalAlignment.Left
        };

        var listView = new ListView
        {
            SelectionMode = ListViewSelectionMode.Multiple,
            MaxHeight = 400,
            Width = 350
        };

        foreach (var entry in entries)
        {
            var details = new StackPanel { Spacing = 4 };
            details.Children.Add(new TextBlock { Text = entry.Name, TextWrapping = TextWrapping.Wrap });
            if (!string.IsNullOrWhiteSpace(entry.Warning))
                details.Children.Add(new TextBlock
                {
                    Text = F("winapp2.entryWarning", entry.Warning),
                    TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.8
                });
            var item = new ListViewItem
            {
                Content = details,
                Tag = entry,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                IsSelected = entry.CanSelectByDefault(customDatabase)
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(item, entry.Name);
            listView.Items.Add(item);
        }

        var runBtn = new Button { Content = T("common.scan"), MinWidth = 82, IsEnabled = listView.SelectedItems.Count > 0 };

        listView.SelectionChanged += (s, e) =>
        {
            dropDownBtn.Content = F("winapp2.selectApps", listView.SelectedItems.Count);
            runBtn.IsEnabled = listView.SelectedItems.Count > 0;
        };

        var search = new TextBox { PlaceholderText = T("winapp2.search"), Width = 350 };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(search, T("winapp2.search"));
        search.TextChanged += (_, _) => DebounceUiAction("winapp2-search", () =>
        {
            var query = search.Text.Trim();
            foreach (ListViewItem item in listView.Items)
            {
                var entry = (CleanerEntry)item.Tag;
                item.Visibility = entry.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                                  entry.Section.Contains(query, StringComparison.OrdinalIgnoreCase)
                    ? Visibility.Visible : Visibility.Collapsed;
            }
        });
        var pickerContent = new StackPanel { Spacing = 10 };
        pickerContent.Children.Add(search);
        pickerContent.Children.Add(listView);
        var flyout = new Flyout
        {
            Content = pickerContent,
            Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.Bottom
        };
        dropDownBtn.Flyout = flyout;
        Grid.SetColumn(dropDownBtn, 0);
        row.Children.Add(dropDownBtn);

        runBtn.Click += async (_, _) =>
        {
            runBtn.IsEnabled = false;
            dropDownBtn.IsEnabled = false;
            try
            {
                var selected = listView.SelectedItems.Select(i => (CleanerEntry)((ListViewItem)i).Tag).ToList();
                await PreviewAndRunWinapp2CleanupAsync(selected);
            }
            catch (Exception ex)
            {
                MainWindow.SetStatusText(F("winapp2.operationFailed", ex.Message), isBusy: false);
            }
            finally
            {
                dropDownBtn.IsEnabled = true;
                runBtn.IsEnabled = listView.SelectedItems.Count > 0;
            }
        };
        Grid.SetColumn(runBtn, 1);
        row.Children.Add(runBtn);

        stack.Children.Add(row);

        return new Border
        {
            Padding = new Thickness(16),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            BorderBrush = ThemeBorderBrush(),
            Background = ThemeCardBackground(),
            Child = stack,
            Margin = new Thickness(0, 16, 0, 0)
        };
    }

    private async Task PreviewAndRunWinapp2CleanupAsync(List<CleanerEntry> selectedEntries)
    {
        var customDatabase = IsCustomWinapp2DatabaseActive();
        MainWindow.SetStatusText(T("winapp2.scanning"));
        Winapp2CleanupPreview preview;
        try
        {
            preview = await MainWindow.Winapp2Cleanup.PreviewAsync(
                selectedEntries,
                MainWindow.Settings.ProtectedPaths,
                restrictCustomDatabase: customDatabase);
        }
        catch (Exception ex)
        {
            MainWindow.SetStatusText(F("winapp2.operationFailed", ex.Message), isBusy: false);
            await MainWindow.ShowDialogAsync_Internal(T("winapp2.title"), InfoBlock(ex.Message), T("common.close"));
            return;
        }

        if (preview.Candidates.Count == 0)
        {
            MainWindow.SetStatusText(T("common.ready"), isBusy: false);
            await MainWindow.ShowDialogAsync_Internal(T("winapp2.title"), InfoBlock(T("winapp2.nothingFound")), T("common.close"));
            return;
        }

        var confirmation = new StackPanel { Spacing = 10 };
        confirmation.Children.Add(new TextBlock
        {
            Text = F("winapp2.confirmBody", preview.Candidates.Count, Formatters.FormatBytes(preview.TotalBytes), selectedEntries.Count),
            TextWrapping = TextWrapping.Wrap
        });
        if (customDatabase)
        {
            confirmation.Children.Add(InfoBlock(T("winapp2.customDatabaseWarning")));
        }

        confirmation.Children.Add(new TextBlock
        {
            Text = T("winapp2.targetPaths"),
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        });
        var targetText = string.Join(Environment.NewLine, preview.Candidates.Take(25).Select(candidate => candidate.Path));
        if (preview.Candidates.Count > 25)
        {
            targetText += Environment.NewLine + F("winapp2.moreTargets", preview.Candidates.Count - 25);
        }
        confirmation.Children.Add(new ScrollViewer
        {
            MaxHeight = 220,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = new TextBlock
            {
                Text = targetText,
                FontFamily = new FontFamily("Consolas"),
                TextWrapping = TextWrapping.Wrap
            }
        });
        if (preview.Warnings.Count > 0)
        {
            confirmation.Children.Add(InfoBlock(F("winapp2.reviewWarnings", preview.Warnings.Count)));
            confirmation.Children.Add(new ScrollViewer
            {
                MaxHeight = 160,
                Content = new TextBlock { Text = string.Join(Environment.NewLine, preview.Warnings), TextWrapping = TextWrapping.Wrap }
            });
        }

        var dialog = new ContentDialog
        {
            Title = T("winapp2.confirmTitle"),
            Content = confirmation,
            PrimaryButtonText = T("common.delete"),
            CloseButtonText = T("common.cancel"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = MainWindow.Navigation_Internal.XamlRoot
        };
        if (await MainWindow.ShowThemedDialogAsync(dialog) != ContentDialogResult.Primary)
        {
            MainWindow.SetStatusText(T("common.ready"));
            return;
        }

        MainWindow.SetStatusText(T("winapp2.cleaning"));
        try
        {
            var result = await MainWindow.Winapp2Cleanup.RunAsync(
                preview,
                selectedEntries.Count,
                MainWindow.Settings.ProtectedPaths,
                restrictCustomDatabase: customDatabase);
            await MainWindow.ShowRunResultAsync_Internal(result);
        }
        finally
        {
            MainWindow.SetStatusText(T("common.ready"), isBusy: false);
        }
    }

    private Border OneClickPanel()
    {
        var stack = new StackPanel { Spacing = 16, HorizontalAlignment = HorizontalAlignment.Stretch };
        stack.Children.Add(new TextBlock
        {
            Text = T("oneClick.title"),
            FontSize = 22,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        });
        stack.Children.Add(InfoBlock(T("oneClick.description")));

        var cleanupItems = new StackPanel { Spacing = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        var systemItems = new StackPanel { Spacing = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        var performanceItems = new StackPanel { Spacing = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var (definition, task) in MainWindow.OneClickMaintenance.GetItems())
        {
            var checkBox = OneClickOption(task, definition.DefaultSelected);
            _oneClickSelections[task.Id] = checkBox;
            if (definition.IsPerformanceAction)
            {
                performanceItems.Children.Add(checkBox);
            }
            else if (!definition.DefaultSelected)
            {
                systemItems.Children.Add(checkBox);
            }
            else
            {
                cleanupItems.Children.Add(checkBox);
            }
        }

        var groups = new StackPanel { Spacing = 12, HorizontalAlignment = HorizontalAlignment.Stretch };
        groups.Children.Add(OneClickGroup(T("oneClick.cleanupGroup"), Symbol.Delete, cleanupItems, expanded: true));
        groups.Children.Add(OneClickGroup(T("oneClick.systemGroup"), Symbol.Setting, systemItems, expanded: false));
        groups.Children.Add(OneClickGroup(T("oneClick.performanceGroup"), Symbol.Repair, performanceItems, expanded: false));

        var footer = new StackPanel { Spacing = 12, HorizontalAlignment = HorizontalAlignment.Stretch };
        _oneClickProgress = new ProgressBar
        {
            Minimum = 0,
            Maximum = 1,
            Height = 4,
            Visibility = Visibility.Collapsed
        };
        _oneClickStatus = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.85, Visibility = Visibility.Collapsed };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetLiveSetting(_oneClickStatus, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        _oneClickSelectionSummary = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.75 };
        footer.Children.Add(_oneClickSelectionSummary);
        footer.Children.Add(_oneClickProgress);
        footer.Children.Add(_oneClickStatus);

        var actions = new AdaptiveWrapPanel();
        _oneClickRunButton = ActionButton(T("oneClick.analyze"), Symbol.Play, async (_, _) => await RunOneClickAsync());
        _oneClickRunButton.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        var selectAllSafeButton = ActionButton(T("oneClick.selectAllSafe"), Symbol.SelectAll, (_, _) =>
        {
            if (_oneClickRunning) return;
            foreach (var (definition, task) in MainWindow.OneClickMaintenance.GetItems())
            {
                if (!definition.IsPerformanceAction &&
                    task.Group.Equals("Cleanup", StringComparison.OrdinalIgnoreCase) &&
                    task.RiskLevel != RiskLevel.High &&
                    !task.Id.Equals("cleanup.aicaches", StringComparison.OrdinalIgnoreCase) &&
                    _oneClickSelections.TryGetValue(task.Id, out var box) &&
                    box.IsEnabled)
                {
                    box.IsChecked = true;
                }
            }
            UpdateOneClickSelectionSummary();
        });
        _oneClickStopButton = ActionButton(T("common.stop"), Symbol.Stop, (_, _) => _oneClickCancellation?.Cancel());
        _oneClickStopButton.IsEnabled = false;
        actions.Children.Add(_oneClickRunButton);
        actions.Children.Add(selectAllSafeButton);
        actions.Children.Add(_oneClickStopButton);
        footer.Children.Add(actions);
        stack.Children.Add(new Border
        {
            Padding = new Thickness(0, 0, 0, 16),
            BorderThickness = new Thickness(0, 0, 0, 1),
            BorderBrush = ThemeBorderBrush(),
            Child = footer
        });
        stack.Children.Add(groups);
        UpdateOneClickSelectionSummary();

        return new Border
        {
            Padding = new Thickness(20),
            CornerRadius = new CornerRadius(8),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            BorderThickness = new Thickness(1),
            BorderBrush = ThemeBorderBrush(),
            Background = ThemeCardBackground(),
            Child = stack
        };
    }

    private CheckBox OneClickOption(MaintenanceTask task, bool selectedByDefault)
    {
        var content = new StackPanel { Spacing = 4, HorizontalAlignment = HorizontalAlignment.Stretch };
        content.Children.Add(new TextBlock
        {
            Text = MainWindow.TaskLabel_Internal(task),
            FontSize = 14,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        });
        content.Children.Add(new TextBlock
        {
            Text = MainWindow.TaskImpact_Internal(task),
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.75
        });
        var checkBox = new CheckBox
        {
            Content = content,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(8, 10, 12, 10),
            MinHeight = 64,
            IsChecked = selectedByDefault,
            IsEnabled = !task.RequiresAdmin || SystemStatusService.IsAdministrator()
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(checkBox, MainWindow.TaskLabel_Internal(task));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(checkBox, MainWindow.TaskImpact_Internal(task));
        if (!checkBox.IsEnabled)
        {
            ToolTipService.SetToolTip(checkBox, T("oneClick.adminRequired"));
        }
        else if (task.RiskLevel == RiskLevel.High)
        {
            ToolTipService.SetToolTip(checkBox, T("oneClick.highRiskWarning"));
        }
        checkBox.Checked += (_, _) => UpdateOneClickSelectionSummary();
        checkBox.Unchecked += (_, _) => UpdateOneClickSelectionSummary();
        return checkBox;
    }

    private void UpdateOneClickSelectionSummary()
    {
        if (_oneClickSelectionSummary == null || _oneClickRunning) return;
        var count = _oneClickSelections.Values.Count(box => box.IsEnabled && box.IsChecked == true);
        _oneClickSelectionSummary.Text = F("oneClick.selectedCount", count);
        if (_oneClickRunButton != null) _oneClickRunButton.IsEnabled = count > 0;
    }

    private static Expander OneClickGroup(string title, Symbol symbol, StackPanel content, bool expanded)
    {
        var header = new Grid { ColumnSpacing = 12, MinHeight = 28 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(new SymbolIcon(symbol) { Width = 20, Height = 20, VerticalAlignment = VerticalAlignment.Center });
        var label = new TextBlock
        {
            Text = title,
            FontSize = 15,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(label, 1);
        header.Children.Add(label);
        var count = new Border
        {
            Padding = new Thickness(8, 2, 8, 2),
            CornerRadius = new CornerRadius(10),
            Background = ThemeBorderBrush(),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = content.Children.Count.ToString(), FontSize = 12 }
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAccessibilityView(count, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        Grid.SetColumn(count, 2);
        header.Children.Add(count);

        var expander = new Expander
        {
            Header = header,
            Content = new Border { Padding = new Thickness(8, 4, 8, 4), Child = content },
            IsExpanded = expanded,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(expander, title);
        return expander;
    }

    private async Task RunOneClickAsync()
    {
        if (_oneClickRunning || _oneClickRunButton == null || _oneClickStopButton == null ||
            _oneClickProgress == null || _oneClickStatus == null)
        {
            return;
        }

        var selectedIds = _oneClickSelections
            .Where(pair => pair.Value.IsEnabled && pair.Value.IsChecked == true)
            .Select(pair => pair.Key)
            .ToList();
        if (selectedIds.Count == 0)
        {
            await MainWindow.ShowDialogAsync_Internal(
                T("oneClick.title"),
                InfoBlock(T("oneClick.selectAtLeastOne")),
                T("common.close"));
            return;
        }

        _oneClickRunning = true;
        var generation = _oneClickState.Begin();
        _oneClickCancellation?.Dispose();
        _oneClickCancellation = new CancellationTokenSource();
        _oneClickRunButton.IsEnabled = false;
        _oneClickStopButton.IsEnabled = true;
        _oneClickProgress.Value = 0;
        _oneClickProgress.Visibility = Visibility.Visible;
        _oneClickStatus.Visibility = Visibility.Visible;
        _oneClickStatus.Text = T("oneClick.analyzing");
        MainWindow.SetStatusText(_oneClickStatus.Text, isBusy: true);
        SetOneClickSelectionsEnabled(false);

        var progress = new Progress<OneClickProgress>(value =>
        {
            if (!_oneClickState.AcceptsProgress(generation, value.IsRunning)) return;
            _oneClickProgress.Maximum = Math.Max(1, value.Total);
            _oneClickProgress.Value = value.Current;
            var task = MainWindow.Catalog.GetById(value.TaskId);
            var statusMsg = F(
                value.IsRunning ? "oneClick.runningProgress" : "oneClick.scanningProgress",
                value.Current, value.Total, MainWindow.TaskLabel_Internal(task));
            _oneClickStatus.Text = statusMsg;
            MainWindow.SetStatusText(statusMsg, isBusy: true);
        });

        try
        {
            var preview = await MainWindow.OneClickMaintenance.PreviewAsync(
                selectedIds, MainWindow.Settings.ProtectedPaths, progress, _oneClickCancellation.Token);
            _oneClickCancellation.Token.ThrowIfCancellationRequested();
            _oneClickState.AwaitConfirmation();
            _oneClickProgress.Visibility = Visibility.Collapsed;
            _oneClickStopButton.IsEnabled = false;
            _oneClickStatus.Text = T("oneClick.awaitingConfirmation");
            MainWindow.SetStatusText(_oneClickStatus.Text, isBusy: false);
            if (!await ConfirmOneClickAsync(preview))
            {
                _oneClickState.Finish(OneClickPhase.Cancelled);
                _oneClickStatus.Text = T("oneClick.cancelledBeforeRun");
                return;
            }

            _oneClickCancellation.Token.ThrowIfCancellationRequested();
            _oneClickState.StartRunning();
            _oneClickProgress.Value = 0;
            _oneClickProgress.Visibility = Visibility.Visible;
            _oneClickStopButton.IsEnabled = true;
            var summary = await MainWindow.OneClickMaintenance.RunAsync(
                preview, MainWindow.Settings.ProtectedPaths, progress, _oneClickCancellation.Token);
            var aggregate = BuildOneClickReport(summary);
            _oneClickState.Finish(summary.Cancelled ? OneClickPhase.Cancelled :
                aggregate.Success ? OneClickPhase.Completed : OneClickPhase.Failed);
            _oneClickProgress.Visibility = Visibility.Collapsed;
            _oneClickStopButton.IsEnabled = false;
            _oneClickStatus.Text = summary.Cancelled ? T("oneClick.cancelledAfterRun") :
                F("oneClick.completedSummary", Formatters.FormatBytes(summary.FreedBytes),
                    summary.FilesRemoved, summary.Results.Count(result => !result.Success));
            await MainWindow.SaveOperationReportAsync(aggregate);
            if (!summary.Cancelled)
                await MainWindow.RefreshHealthMetricsStateAsync(_oneClickCancellation.Token);
            await MainWindow.ShowRunResultAsync_Internal(aggregate);
        }
        catch (OperationCanceledException)
        {
            _oneClickState.Finish(OneClickPhase.Cancelled);
            _oneClickStatus.Text = T(_oneClickState.HasStartedExecution
                ? "oneClick.cancelledAfterRun" : "oneClick.cancelledBeforeRun");
        }
        catch (Exception ex)
        {
            _oneClickState.Finish(OneClickPhase.Failed);
            _oneClickStatus.Text = F("oneClick.failed", ex.Message);
        }
        finally
        {
            _oneClickRunning = false;
            _oneClickProgress.Visibility = Visibility.Collapsed;
            _oneClickProgress.Value = 0;
            _oneClickStopButton.IsEnabled = false;
            SetOneClickSelectionsEnabled(true);
            UpdateOneClickSelectionSummary();
            _oneClickCancellation?.Dispose();
            _oneClickCancellation = null;
            MainWindow.SetStatusText(_oneClickStatus.Text, isBusy: false);
        }
    }

    private async Task<bool> ConfirmOneClickAsync(OneClickPreview preview)
    {
        var panel = new StackPanel { Spacing = 10, MaxWidth = 720 };
        panel.Children.Add(new TextBlock
        {
            Text = F("oneClick.previewSummary", preview.EstimatedFileCount, Formatters.FormatBytes(preview.EstimatedBytes), preview.Tasks.Count),
            FontSize = 18,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        });
        var details = new StackPanel { Spacing = 8 };
        foreach (var item in preview.Tasks)
        {
            var line = new TextBlock
            {
                Text = item.IsPerformanceAction
                    ? F("oneClick.performanceLine", MainWindow.TaskLabel_Internal(item.Task))
                    : F("oneClick.cleanupLine", MainWindow.TaskLabel_Internal(item.Task), Formatters.FormatBytes(item.Preview.EstimatedBytes), item.Preview.EstimatedFileCount),
                TextWrapping = TextWrapping.Wrap
            };
            if (item.Task.RiskLevel == RiskLevel.High) line.Foreground = Brush(Colors.IndianRed);
            details.Children.Add(line);
            foreach (var warning in MainWindow.Localization.PreviewWarnings(item.Preview))
            {
                details.Children.Add(new TextBlock
                {
                    Text = $"  • {warning}",
                    Foreground = Brush(Colors.DarkOrange),
                    TextWrapping = TextWrapping.Wrap
                });
            }
        }
        panel.Children.Add(new ScrollViewer
        {
            Content = details,
            MaxHeight = 340,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        });

        var dialog = new ContentDialog
        {
            Title = T("oneClick.confirmTitle"),
            Content = panel,
            PrimaryButtonText = T("oneClick.cleanAndBoost"),
            CloseButtonText = T("common.cancel"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = MainWindow.Navigation_Internal.XamlRoot
        };
        return await MainWindow.ShowThemedDialogAsync(dialog) == ContentDialogResult.Primary;
    }

    private TaskRunResult BuildOneClickReport(OneClickRunSummary summary)
    {
        var now = DateTimeOffset.Now;
        var messages = summary.Results
            .Select(result => $"{MainWindow.TaskLabel_Internal(MainWindow.Catalog.GetById(result.TaskId))}: {(result.Success ? "OK" : "Failed")}")
            .ToList();
        if (summary.Cancelled)
        {
            messages.Add("One-click maintenance was cancelled before all actions completed.");
        }
        var errors = summary.Results
            .SelectMany(result => result.Errors.Select(error => $"{result.TaskId}: {error}"))
            .ToList();
        return new TaskRunResult(
            "maintenance.oneclick",
            "1-click cleanup and boost",
            summary.Results.Count > 0 ? summary.Results.Min(result => result.StartedAt) : now,
            now,
            !summary.Cancelled && summary.Results.All(result => result.Success),
            summary.FreedBytes,
            summary.FilesRemoved,
            summary.FilesSkipped,
            messages,
            errors);
    }

    private void SetOneClickSelectionsEnabled(bool enabled)
    {
        foreach (var (taskId, checkBox) in _oneClickSelections)
        {
            var task = MainWindow.Catalog.GetById(taskId);
            checkBox.IsEnabled = enabled && (!task.RequiresAdmin || SystemStatusService.IsAdministrator());
        }
    }

    private bool IsCustomWinapp2DatabaseActive()
    {
        var path = MainWindow.Settings.CustomWinapp2DatabasePath;
        return !string.IsNullOrWhiteSpace(path) && File.Exists(path);
    }

    private UIElement StorageSensePanel()
    {
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(SectionTitle(T("storageSense.title")));
        panel.Children.Add(new TextBlock
        {
            Text = T("storageSense.subtitle"),
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.78
        });

        var current = MainWindow.StorageSense.GetStorageSenseState();
        var enableToggle = new ToggleSwitch
        {
            Header = T("storageSense.enableHeader"),
            IsOn = current.IsEnabled,
            OffContent = T("common.off"),
            OnContent = T("common.on")
        };
        var tempCheck = new CheckBox
        {
            Content = T("storageSense.cleanTemp"),
            IsChecked = current.CleanTemporaryFiles
        };
        var recycleCheck = new CheckBox
        {
            Content = T("storageSense.cleanRecycleBin"),
            IsChecked = current.CleanRecycleBin
        };

        var compactStatus = new TextBlock
        {
            Text = T("storageSense.compactUnknown"),
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.8
        };

        var actions = new AdaptiveWrapPanel { Spacing = 8 };
        actions.Children.Add(ActionButton(T("storageSense.savePolicy"), Symbol.Save, (_, _) =>
        {
            MainWindow.StorageSense.ConfigureStorageSense(
                enableToggle.IsOn,
                tempCheck.IsChecked == true,
                recycleCheck.IsChecked == true,
                current.RecycleBinThresholdDays,
                current.RunFrequencyDays == 0 ? 30 : current.RunFrequencyDays);
            MainWindow.SetStatusText(T("run.completed"), isBusy: false);
        }));
        actions.Children.Add(ActionButton(T("storageSense.queryCompactOs"), Symbol.Find, async (_, _) =>
        {
            var state = await MainWindow.StorageSense.QueryCompactOsAsync();
            compactStatus.Text = string.IsNullOrWhiteSpace(state.RawSummary)
                ? (state.IsCompressed ? T("storageSense.compactEnabled") : T("storageSense.compactDisabled"))
                : state.RawSummary;
        }));
        actions.Children.Add(ActionButton(T("storageSense.enableCompactOs"), Symbol.Accept, async (_, _) =>
        {
            var res = await MainWindow.StorageSense.SetCompactOsAsync(true);
            compactStatus.Text = string.IsNullOrWhiteSpace(res.StandardOutput) ? res.StandardError : res.StandardOutput.Trim();
        }));

        panel.Children.Add(enableToggle);
        panel.Children.Add(tempCheck);
        panel.Children.Add(recycleCheck);
        panel.Children.Add(actions);
        panel.Children.Add(compactStatus);

        return new Border
        {
            Padding = new Thickness(14),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            BorderBrush = ThemeBorderBrush(),
            Background = ThemeCardBackground(),
            Child = panel
        };
    }

    private UIElement CookieKeepListPanel()
    {
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(SectionTitle(T("cookieKeep.title")));
        panel.Children.Add(new TextBlock
        {
            Text = T("cookieKeep.subtitle"),
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.78
        });

        var domainsBox = new TextBox
        {
            Header = T("cookieKeep.domainsHeader"),
            PlaceholderText = "github.com, google.com, microsoft.com",
            Text = string.Join(", ", MainWindow.Settings.CookieKeepDomains ?? []),
            TextWrapping = TextWrapping.Wrap
        };

        var resultText = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.85
        };

        var actions = new AdaptiveWrapPanel { Spacing = 8 };
        actions.Children.Add(ActionButton(T("cookieKeep.saveDomains"), Symbol.Save, (_, _) =>
        {
            var rawDomains = (domainsBox.Text ?? string.Empty)
                .Split([',', ';', '\r', '\n', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            MainWindow.Settings.CookieKeepDomains = AppSettingsService.NormalizeCookieKeepDomains(rawDomains);
            MainWindow.SettingsService.Save(MainWindow.Settings);
            domainsBox.Text = string.Join(", ", MainWindow.Settings.CookieKeepDomains);
            resultText.Text = F("cookieKeep.savedCount", MainWindow.Settings.CookieKeepDomains.Count);
        }));
        actions.Children.Add(ActionButton(T("cookieKeep.cleanSelective"), Symbol.Delete, (_, _) =>
        {
            var rawDomains = (domainsBox.Text ?? string.Empty)
                .Split([',', ';', '\r', '\n', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            MainWindow.Settings.CookieKeepDomains = AppSettingsService.NormalizeCookieKeepDomains(rawDomains);
            MainWindow.SettingsService.Save(MainWindow.Settings);

            var targets = MainWindow.BrowserCookies.DiscoverTargets();
            if (targets.Count == 0)
            {
                resultText.Text = T("cookieKeep.noBrowsersFound");
                return;
            }

            var totalDeleted = 0;
            var totalRemaining = 0;
            var skippedRunning = 0;
            foreach (var target in targets)
            {
                var res = MainWindow.BrowserCookies.CleanCookieDatabase(target, MainWindow.Settings.CookieKeepDomains);
                if (res.SkippedBecauseRunning)
                {
                    skippedRunning++;
                }
                else
                {
                    totalDeleted += res.CookiesDeleted;
                    totalRemaining += res.CookiesRemaining;
                }
            }

            resultText.Text = F("cookieKeep.cleanSummary", totalDeleted, totalRemaining, skippedRunning);
        }));

        panel.Children.Add(domainsBox);
        panel.Children.Add(actions);
        panel.Children.Add(resultText);

        return new Border
        {
            Padding = new Thickness(14),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            BorderBrush = ThemeBorderBrush(),
            Background = ThemeCardBackground(),
            Child = panel
        };
    }
}
