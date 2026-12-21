using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using UELauncher.Helpers;
using UELauncher.Models;
using UELauncher.Services;
using UELauncher.Views;

namespace UELauncher;

public partial class MainWindow : Window
{
    private readonly AppSettings _settings;
    private readonly BuildService _buildService = new();
    private readonly DispatcherTimer _editorPollTimer;
    private readonly DispatcherTimer _elapsedTimer;
    private readonly Stopwatch _buildStopwatch = new();

    private List<EngineInstall> _engines = new();
    private List<UnrealProject> _allProjects = new();
    private UnrealProject? _selectedProject;
    private bool _suppressEngineCombo;
    private bool _isConsoleExpanded;
    private double _consoleExpandedHeight = 256;
    private bool _isPolling;
    private bool _isLaunching;
    private bool _isBuildRunning;
    private string? _engineComboProjectPath;
    private string? _engineComboOverrideRoot;
    private int _enginesGeneration;

    private static readonly SolidColorBrush BrushInfo = new(Color.FromRgb(203, 213, 225));
    private static readonly SolidColorBrush BrushProgress = new(Color.FromRgb(56, 189, 248));
    private static readonly SolidColorBrush BrushWarning = new(Color.FromRgb(251, 191, 36));
    private static readonly SolidColorBrush BrushError = new(Color.FromRgb(248, 113, 113));
    private static readonly SolidColorBrush BrushSuccess = new(Color.FromRgb(74, 222, 128));

    public MainWindow()
    {
        InitializeComponent();
        NativeWindowTheme.ApplyDarkTitleBar(this);

        _settings = AppSettings.Load();
        Width = Math.Max(MinWidth, _settings.WindowWidth);
        Height = Math.Max(MinHeight, _settings.WindowHeight);
        _consoleExpandedHeight = Math.Max(95, _settings.ConsoleHeight);

        // Select persisted sort mode
        foreach (ComboBoxItem item in SortCombo.Items)
        {
            if (string.Equals(item.Tag?.ToString(), _settings.SortMode, StringComparison.OrdinalIgnoreCase))
            {
                SortCombo.SelectedItem = item;
                break;
            }
        }
        if (SortCombo.SelectedIndex < 0) SortCombo.SelectedIndex = 0;

        _buildService.LogReceived += OnBuildLogReceived;
        _buildService.ProgressChanged += OnBuildProgressChanged;

        _editorPollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _editorPollTimer.Tick += async (_, _) => await PollRunningEditorsAsync();

        _elapsedTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _elapsedTimer.Tick += (_, _) =>
        {
            if (_buildStopwatch.IsRunning)
                ElapsedTimerText.Text = _buildStopwatch.Elapsed.ToString(@"mm\:ss");
        };

        Loaded += async (_, _) =>
        {
            await RescanAllAsync();
            _editorPollTimer.Start();
        };

        SizeChanged += (_, _) =>
        {
            if (_isConsoleExpanded)
            {
                ApplyConsoleRowHeight(_consoleExpandedHeight);
            }
        };

        Closing += (_, _) =>
        {
            var bounds = WindowState == WindowState.Normal
                ? new Rect(Left, Top, Width, Height)
                : RestoreBounds;
            _settings.WindowWidth = bounds.Width;
            _settings.WindowHeight = bounds.Height;
            _settings.ConsoleHeight = _consoleExpandedHeight;
            _settings.Save();
            if (_buildService.IsBusy) _buildService.CancelActiveTask();
        };
    }

    private async Task RescanAllAsync()
    {
        HeaderSummaryText.Text = "Scanning engines & projects...";

        var (engines, projects) = await Task.Run(() =>
        {
            var eng = EngineDiscoveryService.DiscoverEngines(_settings.CustomEnginePaths);
            var projs = ProjectDiscoveryService.DiscoverProjects(_settings, eng);
            return (eng, projs);
        });

        _engines = engines;
        _enginesGeneration++;
        _engineComboProjectPath = null;
        _allProjects = projects;

        await ProjectDiscoveryService.RefreshRunningEditorsAsync(_allProjects);

        HeaderSummaryText.Text = $"{_allProjects.Count} projects  \u2022  {_engines.Count} UE installs detected";
        ApplyFilterAndSort();

        // Restore selection
        UnrealProject? toSelect = null;
        if (_selectedProject is not null)
            toSelect = _allProjects.FirstOrDefault(p => p.UProjectPath.Equals(_selectedProject.UProjectPath, StringComparison.OrdinalIgnoreCase));
        if (toSelect is null && !string.IsNullOrEmpty(_settings.LastSelectedProjectPath))
            toSelect = _allProjects.FirstOrDefault(p => p.UProjectPath.Equals(_settings.LastSelectedProjectPath, StringComparison.OrdinalIgnoreCase));
        toSelect ??= (ProjectsItemsControl.ItemsSource as IEnumerable<UnrealProject>)?.FirstOrDefault();

        SelectProject(toSelect);
    }

    private async Task PollRunningEditorsAsync()
    {
        if (_isPolling || _allProjects.Count == 0 || _isBuildRunning || _buildService.IsBusy) return;
        _isPolling = true;
        try
        {
            var prevRunning = _allProjects.Select(p => p.IsEditorRunning).ToArray();
            await ProjectDiscoveryService.RefreshRunningEditorsAsync(_allProjects);
            if (FilterRunning?.IsChecked == true &&
                _allProjects.Select(p => p.IsEditorRunning).SequenceEqual(prevRunning) == false)
            {
                ApplyFilterAndSort();
            }

            var selected = _selectedProject;
            if (selected is not null)
            {
                var status = await Task.Run(() => ProjectDiscoveryService.ComputeBuildStatus(selected));
                ProjectDiscoveryService.ApplyBuildStatus(selected, status);
                if (ReferenceEquals(_selectedProject, selected))
                {
                    UpdateInspectorUI();
                }
            }
        }
        finally
        {
            _isPolling = false;
        }
    }

    private void ApplyFilterAndSort()
    {
        if (ProjectsItemsControl is null) return;

        var query = SearchBox?.Text?.Trim() ?? "";
        IEnumerable<UnrealProject> q = _allProjects;

        if (!string.IsNullOrEmpty(query))
        {
            q = q.Where(p =>
                p.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                p.EngineBadgeText.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                p.ProjectDir.Contains(query, StringComparison.OrdinalIgnoreCase));
        }

        if (FilterFav?.IsChecked == true)
            q = q.Where(p => p.IsFavorite);
        else if (FilterCpp?.IsChecked == true)
            q = q.Where(p => p.IsCpp);
        else if (FilterBp?.IsChecked == true)
            q = q.Where(p => !p.IsCpp);
        else if (FilterRunning?.IsChecked == true)
            q = q.Where(p => p.IsEditorRunning);

        var sortTag = (SortCombo?.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Recent";
        var ordered = sortTag switch
        {
            "Name" => q.OrderByDescending(p => p.IsFavorite).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase),
            "Engine" => q.OrderByDescending(p => p.IsFavorite).ThenByDescending(p => p.EngineAssociation).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase),
            _ => q.OrderByDescending(p => p.IsFavorite).ThenByDescending(p => p.IsEditorRunning).ThenByDescending(p => p.LastModified)
        };

        var list = ordered.ToList();
        ProjectsItemsControl.ItemsSource = list;
        EmptyStatePanel.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateCardSelectionVisuals();
    }

    private void SelectProject(UnrealProject? project)
    {
        _selectedProject = project;
        if (project is not null)
        {
            _settings.LastSelectedProjectPath = project.UProjectPath;
            _settings.Save();
            _ = RefreshProjectStatusAsync(project);
        }
        UpdateInspectorUI();
        UpdateCardSelectionVisuals();
    }

    private async Task RefreshProjectStatusAsync(UnrealProject project)
    {
        var status = await Task.Run(() => ProjectDiscoveryService.ComputeBuildStatus(project));
        ProjectDiscoveryService.ApplyBuildStatus(project, status);
        if (ReferenceEquals(_selectedProject, project))
        {
            UpdateInspectorUI();
        }
    }

    private void UpdateCardSelectionVisuals()
    {
        ProjectsItemsControl.UpdateLayout();
        for (int i = 0; i < ProjectsItemsControl.Items.Count; i++)
        {
            if (ProjectsItemsControl.ItemContainerGenerator.ContainerFromIndex(i) is ContentPresenter cp)
            {
                if (VisualTreeHelper.GetChildrenCount(cp) > 0 && VisualTreeHelper.GetChild(cp, 0) is Border bd)
                {
                    bool selected = ReferenceEquals(ProjectsItemsControl.Items[i], _selectedProject);
                    bd.BorderBrush = selected
                        ? new SolidColorBrush(Color.FromRgb(56, 189, 248))
                        : new SolidColorBrush(Color.FromRgb(38, 48, 66));
                    bd.BorderThickness = selected ? new Thickness(2) : new Thickness(1.2);
                }
            }
        }
    }

    private void UpdateInspectorUI()
    {
        if (_selectedProject is null)
        {
            InspectorPanel.Visibility = Visibility.Collapsed;
            return;
        }

        var p = _selectedProject;
        InspectorPanel.Visibility = Visibility.Visible;

        InspectorName.Text = p.Name;
        InspectorPath.Text = p.UProjectPath;
        InspectorMonogram.Text = p.Monogram;
        InspectorThumb.Source = p.Thumbnail;
        InspectorFallbackBg.Background = new LinearGradientBrush(
            (Color)ColorConverter.ConvertFromString(p.FallbackGradientStart),
            (Color)ColorConverter.ConvertFromString(p.FallbackGradientEnd),
            45);

        InspectorStatusDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString(p.StatusBadgeColor));
        InspectorStatusTitle.Text = p.IsEditorRunning
            ? $"Unreal Editor Running (PID {p.RunningEditorPid})"
            : p.StatusBadgeText;
        InspectorStatusDetail.Text = p.IsEditorRunning
            ? "Close Editor before running a C++ rebuild to avoid locked DLLs."
            : p.StatusDetail;
        CloseEditorBtn.Visibility = p.IsEditorRunning ? Visibility.Visible : Visibility.Collapsed;

        // Primary CTA text
        if (p.BuildStatus == ProjectBuildStatus.MissingEngine)
        {
            PrimaryRunTitle.Text = "Select Engine Below";
            PrimaryRunSub.Text = $"Engine '{p.EngineAssociation}' not detected";
        }
        else if (p.IsEditorRunning && p.IsCpp && p.BuildStatus == ProjectBuildStatus.BuildNeeded)
        {
            PrimaryRunTitle.Text = "\u25B6  Close Editor, Build & Run";
            PrimaryRunSub.Text = $"Source changed \u2014 closes PID {p.RunningEditorPid}, compiles {p.EditorTarget}, reopens";
        }
        else if (p.IsEditorRunning)
        {
            PrimaryRunTitle.Text = "\u2197  Focus Running Editor";
            PrimaryRunSub.Text = $"Running (PID {p.RunningEditorPid}) \u2014 click to bring window to front";
        }
        else if (p.IsCpp && p.BuildStatus == ProjectBuildStatus.BuildNeeded)
        {
            PrimaryRunTitle.Text = "\u25B6  Build & Run";
            PrimaryRunSub.Text = $"Compile {p.EditorTarget}, then open {p.EffectiveEngine?.DisplayName}";
        }
        else
        {
            PrimaryRunTitle.Text = "\u25B6  Launch Editor";
            PrimaryRunSub.Text = p.IsCpp
                ? $"Binaries up to date \u2014 instant launch ({p.EffectiveEngine?.DisplayName})"
                : $"Blueprint project \u2014 instant launch ({p.EffectiveEngine?.DisplayName})";
        }

        bool busy = _isBuildRunning || _buildService.IsBusy || _isLaunching;
        bool hasEngine = p.EffectiveEngine is not null;
        PrimaryRunBtn.IsEnabled = !busy && hasEngine;
        BtnLaunchOnly.IsEnabled = !busy && hasEngine;
        BtnBuildEditor.IsEnabled = !busy && hasEngine && p.IsCpp;
        BtnCleanRebuild.IsEnabled = !busy && hasEngine && p.IsCpp;
        BtnRegenSln.IsEnabled = !busy && hasEngine && p.IsCpp;
        BtnOpenIde.IsEnabled = !busy && p.IsCpp;
        BtnPackage.IsEnabled = !busy && hasEngine;

        // Populate engine override dropdown only when project, override, or discovered engines changed
        // (prevents closing an open dropdown every 4 seconds on poll tick)
        bool needsComboRebuild =
            !string.Equals(_engineComboProjectPath, p.UProjectPath, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(_engineComboOverrideRoot, p.EngineOverrideRoot, StringComparison.OrdinalIgnoreCase) ||
            EngineOverrideCombo.Tag is not int gen || gen != _enginesGeneration;

        if (needsComboRebuild && !EngineOverrideCombo.IsDropDownOpen)
        {
            _suppressEngineCombo = true;
            EngineOverrideCombo.Items.Clear();
            var autoMatch = EngineDiscoveryService.MatchEngine(p.EngineAssociation, null, _engines);
            var autoLabel = autoMatch is not null
                ? $"Auto ({autoMatch.DisplayName} \u2014 from .uproject)"
                : $"Auto (UE {p.EngineAssociation} \u2014 not found)";
            EngineOverrideCombo.Items.Add(new ComboBoxItem { Content = autoLabel, Tag = "" });

            int selectedIdx = 0;
            for (int i = 0; i < _engines.Count; i++)
            {
                var eng = _engines[i];
                EngineOverrideCombo.Items.Add(new ComboBoxItem { Content = $"{eng.DisplayName}  ({eng.RootPath})", Tag = eng.RootPath });
                if (!string.IsNullOrEmpty(p.EngineOverrideRoot) &&
                    p.EngineOverrideRoot.Equals(eng.RootPath, StringComparison.OrdinalIgnoreCase))
                {
                    selectedIdx = i + 1;
                }
            }
            EngineOverrideCombo.SelectedIndex = selectedIdx;
            EngineOverrideCombo.Tag = _enginesGeneration;
            _engineComboProjectPath = p.UProjectPath;
            _engineComboOverrideRoot = p.EngineOverrideRoot;
            _suppressEngineCombo = false;
        }

        // Metadata
        MetaType.Text = p.IsCpp ? "C++ & Blueprints" : "Blueprint Only";
        MetaTarget.Text = p.IsCpp ? p.EditorTarget : "N/A";
        MetaModules.Text = p.Modules.Count > 0 ? string.Join(", ", p.Modules) : (p.IsCpp ? "(Plugins / Source)" : "None");
        MetaPlugins.Text = $"{p.EnabledPluginCount} enabled";
        MetaModified.Text = p.LastModifiedDisplay;
    }

    // =========================================================================
    // Build & Launch Workflows
    // =========================================================================

    /// <summary>
    /// Before a C++ build: UnrealBuildTool refuses to build ANY editor target of an engine while an editor of that
    /// engine runs with Live Coding (exit code 6, "Unable to build while Live Coding is active"), and a running editor
    /// of this project also locks its DLLs. So look at every editor process of the engine, not only this project's,
    /// and offer to close them all, like SFBGameTools.bat does.
    /// </summary>
    private async Task<bool> ConfirmIfEditorRunningForBuildAsync(UnrealProject project)
    {
        await ProjectDiscoveryService.RefreshRunningEditorsAsync(new[] { project });
        var engine = project.EffectiveEngine;
        if (engine is null) return true;

        var blockers = await ProjectDiscoveryService.GetEngineEditorProcessesAsync(engine);
        bool lockHeld = ProjectDiscoveryService.IsLiveCodingLockHeld(engine);
        if (blockers.Count == 0 && !lockHeld) return true;

        var list = blockers.Count > 0
            ? string.Join("\n", blockers.Select(b => "  \u2022 " + b.Label))
            : "  \u2022 (Live Coding lock held by a process Forge cannot see)";

        var result = System.Windows.MessageBox.Show(
            $"Unreal Engine {engine.DisplayName} is in use:\n\n{list}\n\n" +
            "Unreal cannot build any project of this engine while one of its editors is open with Live Coding, " +
            "and an open editor of this project locks its DLLs.\n\n" +
            "Close them before building? Unreal asks you to save unsaved work first.\n\n" +
            "  \u2022 Yes = Close and build\n" +
            "  \u2022 No = Build anyway (likely to fail)\n" +
            "  \u2022 Cancel = Abort",
            "Unreal Editor Running",
            MessageBoxButton.YesNoCancel,
            MessageBoxImage.Warning);

        if (result == MessageBoxResult.Cancel) return false;
        if (result == MessageBoxResult.No) return true;

        // Editors first (they own LiveCodingConsole), then whatever is left.
        foreach (var b in blockers.OrderByDescending(b => b.IsEditorWindow))
        {
            if (!await CloseEditorProcessAsync(b.Pid, b.Label))
            {
                AppendConsoleLine(new BuildLogEntry("Build cancelled: an Unreal process is still open.", LogSeverity.Warning));
                return false;
            }
        }

        // LiveCodingConsole can outlive the editor for a moment; wait for the lock to go.
        for (int i = 0; i < 20 && ProjectDiscoveryService.IsLiveCodingLockHeld(engine); i++)
            await Task.Delay(500);
        if (ProjectDiscoveryService.IsLiveCodingLockHeld(engine))
        {
            AppendConsoleLine(new BuildLogEntry(
                "Live Coding is still active for this engine. Close every Unreal Editor of this engine, then build again.",
                LogSeverity.Warning));
        }

        await ProjectDiscoveryService.RefreshRunningEditorsAsync(new[] { project });
        await PollRunningEditorsAsync();
        return true;
    }

    /// <summary>
    /// Asks an Unreal process to close and waits for it (the editor may be showing a save prompt). Only kills it when
    /// the user agrees. Returns false when the process is still running.
    /// </summary>
    private async Task<bool> CloseEditorProcessAsync(int pid, string label)
    {
        Process proc;
        try { proc = Process.GetProcessById(pid); }
        catch (ArgumentException) { return true; } // already gone

        using (proc)
        {
            try
            {
                AppendConsoleLine(new BuildLogEntry($"Closing {label}...", LogSeverity.Warning));
                bool asked = proc.CloseMainWindow();
                if (await Task.Run(() => proc.WaitForExit(asked ? 30000 : 3000)))
                {
                    AppendConsoleLine(new BuildLogEntry("Closed.", LogSeverity.Info));
                    return true;
                }

                var force = System.Windows.MessageBox.Show(
                    $"{label} did not close (it may be waiting on a save prompt).\n\n" +
                    "Force it closed? Unsaved changes in it will be lost.\n\n" +
                    "  \u2022 Yes = Force close\n  \u2022 No = Leave it open and cancel the build",
                    "Unreal Editor Still Open",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);
                if (force != MessageBoxResult.Yes) return false;

                proc.Kill(entireProcessTree: true);
                await Task.Run(() => proc.WaitForExit(5000));
                AppendConsoleLine(new BuildLogEntry("Force closed.", LogSeverity.Info));
                return proc.HasExited;
            }
            catch (Exception ex)
            {
                AppendConsoleLine(new BuildLogEntry($"Could not close PID {pid}: {ex.Message}", LogSeverity.Warning));
                try { return proc.HasExited; } catch { return false; }
            }
        }
    }

    private async Task RunManagedBuildAsync(Func<Task> action)
    {
        if (_isBuildRunning || _buildService.IsBusy) return;

        _isBuildRunning = true;
        SetConsoleExpanded(true);
        CancelBuildBtn.Visibility = Visibility.Visible;
        BuildProgressBar.Visibility = Visibility.Visible;
        BuildProgressBar.IsIndeterminate = true;
        _buildStopwatch.Restart();
        _elapsedTimer.Start();
        UpdateInspectorUI();

        try
        {
            await action();
        }
        finally
        {
            _isBuildRunning = false;
            _buildStopwatch.Stop();
            _elapsedTimer.Stop();
            ElapsedTimerText.Text = _buildStopwatch.Elapsed.ToString(@"mm\:ss");
            CancelBuildBtn.Visibility = Visibility.Collapsed;
            BuildProgressBar.IsIndeterminate = false;
            if (_selectedProject is not null)
            {
                var sel = _selectedProject;
                var st = await Task.Run(() => ProjectDiscoveryService.ComputeBuildStatus(sel));
                ProjectDiscoveryService.ApplyBuildStatus(sel, st);
            }
            UpdateInspectorUI();
        }
    }

    private void LaunchAndMonitorEditor(UnrealProject project)
    {
        var proc = _buildService.LaunchEditor(project);
        if (proc is null)
        {
            SetConsoleExpanded(true);
            ConsoleStatusText.Text = $"Failed to launch {project.Name}";
            return;
        }

        int pid = proc.Id;
        project.IsEditorRunning = true;
        project.RunningEditorPid = pid;
        ConsoleStatusText.Text = $"Launched {project.Name} (PID {pid})";
        UpdateInspectorUI();

        _ = MonitorLaunchedEditorAsync(project, proc, pid);
    }

    private async Task MonitorLaunchedEditorAsync(UnrealProject project, Process proc, int pid)
    {
        var startUtc = DateTime.UtcNow;
        int exitCode = 0;
        try
        {
            await proc.WaitForExitAsync();
            exitCode = proc.ExitCode;
        }
        catch { }
        finally
        {
            proc.Dispose();
        }

        var elapsed = DateTime.UtcNow - startUtc;
        await Dispatcher.InvokeAsync(async () =>
        {
            if (elapsed < TimeSpan.FromSeconds(25) && exitCode != 0)
            {
                SetConsoleExpanded(true);
                AppendConsoleLine(new BuildLogEntry(
                    $"Unreal Editor for {project.Name} (PID {pid}) exited shortly after launch (exit code {exitCode}). Click 'Latest Log' to inspect startup errors.",
                    LogSeverity.Error));
                ConsoleStatusText.Text = $"{project.Name} exited with code {exitCode}";
            }
            await PollRunningEditorsAsync();
        });
    }

    private async Task SmartBuildAndRunProjectAsync(UnrealProject project)
    {
        if (_isBuildRunning || _buildService.IsBusy || _isLaunching) return;

        if (project.EffectiveEngine is null)
        {
            System.Windows.MessageBox.Show(
                $"No Unreal Engine installation matched '{project.EngineAssociation}'.\nPick an override in the Inspector or add the engine under Folders & Engines.",
                "Engine Not Found", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _isLaunching = true;
        UpdateInspectorUI();
        try
        {
            await ProjectDiscoveryService.RefreshRunningEditorsAsync(new[] { project });
            var freshStatus = await Task.Run(() => ProjectDiscoveryService.ComputeBuildStatus(project));
            ProjectDiscoveryService.ApplyBuildStatus(project, freshStatus);
            UpdateInspectorUI();
            bool needsBuild = project.IsCpp && project.BuildStatus != ProjectBuildStatus.UpToDate;

            // Running and nothing to compile: just bring it forward. Running but stale: fall through to the
            // build, whose guard offers to close the editor first.
            if (!needsBuild && project.IsEditorRunning && project.RunningEditorPid is int runningPid)
            {
                bool focused = NativeWindowTheme.TryBringProcessWindowToFront(runningPid);
                AppendConsoleLine(new BuildLogEntry(
                    focused
                        ? $"Unreal Editor is already running for {project.Name} (PID {runningPid}) \u2014 brought existing window to front."
                        : $"Unreal Editor is already running for {project.Name} (PID {runningPid}). Close it first or wait for it to finish starting.",
                    LogSeverity.Warning));
                ConsoleStatusText.Text = $"{project.Name} already running (PID {runningPid})";
                UpdateInspectorUI();
                return;
            }

            if (!needsBuild)
            {
                LaunchAndMonitorEditor(project);
                return;
            }
        }
        finally
        {
            _isLaunching = false;
            UpdateInspectorUI();
        }

        if (!await ConfirmIfEditorRunningForBuildAsync(project)) return;

        await RunManagedBuildAsync(async () =>
        {
            bool ok = await _buildService.BuildEditorAsync(project, regenerateFirst: false);
            if (ok)
            {
                LaunchAndMonitorEditor(project);
            }
        });
    }

    // =========================================================================
    // UI Event Handlers
    // =========================================================================

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        bool hasText = !string.IsNullOrEmpty(SearchBox.Text);
        SearchPlaceholder.Visibility = hasText ? Visibility.Collapsed : Visibility.Visible;
        ClearSearchBtn.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;
        ApplyFilterAndSort();
    }

    private void ClearSearch_Click(object sender, RoutedEventArgs e) => SearchBox.Clear();

    private void Filter_Changed(object sender, RoutedEventArgs e) => ApplyFilterAndSort();

    private void SortCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SortCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag)
        {
            _settings.SortMode = tag;
            _settings.Save();
        }
        ApplyFilterAndSort();
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RescanAllAsync();

    private async void Settings_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SettingsDialog(_settings, _engines) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            await RescanAllAsync();
        }
    }

    private async void ProjectCard_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is UnrealProject proj)
        {
            SelectProject(proj);
            if (e.ClickCount == 2)
            {
                await SmartBuildAndRunProjectAsync(proj);
            }
        }
    }

    private void ToggleFavorite_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button btn && btn.Tag is UnrealProject proj)
        {
            proj.IsFavorite = !proj.IsFavorite;
            if (proj.IsFavorite) _settings.Favorites.Add(proj.UProjectPath);
            else _settings.Favorites.Remove(proj.UProjectPath);
            _settings.Save();
            ApplyFilterAndSort();
        }
    }

    private async void CardQuickPlay_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button btn && btn.Tag is UnrealProject proj)
        {
            SelectProject(proj);
            await SmartBuildAndRunProjectAsync(proj);
        }
    }

    private async void SmartBuildAndRun_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedProject is not null)
            await SmartBuildAndRunProjectAsync(_selectedProject);
    }

    private async void LaunchOnly_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedProject is null || _isBuildRunning || _buildService.IsBusy || _isLaunching) return;

        var project = _selectedProject;
        _isLaunching = true;
        UpdateInspectorUI();
        try
        {
            await ProjectDiscoveryService.RefreshRunningEditorsAsync(new[] { project });
            if (project.IsEditorRunning && project.RunningEditorPid is int runningPid)
            {
                var choice = System.Windows.MessageBox.Show(
                    $"Unreal Editor is already running for '{project.Name}' (PID {runningPid}).\n\n" +
                    "  \u2022 Yes = Bring existing Editor window to front\n" +
                    "  \u2022 No = Launch a second Editor instance anyway\n" +
                    "  \u2022 Cancel = Do nothing",
                    "Editor Already Running",
                    MessageBoxButton.YesNoCancel,
                    MessageBoxImage.Information);

                if (choice == MessageBoxResult.Cancel) return;
                if (choice == MessageBoxResult.Yes)
                {
                    NativeWindowTheme.TryBringProcessWindowToFront(runningPid);
                    AppendConsoleLine(new BuildLogEntry(
                        $"Unreal Editor is already running for {project.Name} (PID {runningPid}) \u2014 brought existing window to front.",
                        LogSeverity.Warning));
                    ConsoleStatusText.Text = $"{project.Name} already running (PID {runningPid})";
                    return;
                }
            }

            LaunchAndMonitorEditor(project);
        }
        finally
        {
            _isLaunching = false;
            UpdateInspectorUI();
        }
    }

    private async void BuildEditor_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedProject is null || _isBuildRunning || _buildService.IsBusy) return;
        if (!await ConfirmIfEditorRunningForBuildAsync(_selectedProject)) return;
        await RunManagedBuildAsync(() => _buildService.BuildEditorAsync(_selectedProject, regenerateFirst: false));
    }

    private async void CleanRebuild_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedProject is null || _isBuildRunning || _buildService.IsBusy) return;
        var confirm = System.Windows.MessageBox.Show(
            $"Clean Rebuild will delete Binaries, Intermediate, and .sln files for '{_selectedProject.Name}' (preserving Binaries\\ThirdParty and precompiled plugins), then regenerate and compile from scratch.\n\nProceed?",
            "Confirm Clean Rebuild", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        if (!await ConfirmIfEditorRunningForBuildAsync(_selectedProject)) return;
        await RunManagedBuildAsync(() => _buildService.CleanRebuildAsync(_selectedProject));
    }

    private async void RegenSln_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedProject is null || _isBuildRunning || _buildService.IsBusy) return;
        await RunManagedBuildAsync(() => _buildService.RegenerateProjectFilesAsync(_selectedProject));
    }

    private async void OpenIde_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedProject is null || _isBuildRunning || _buildService.IsBusy) return;
        var target = ProjectDiscoveryService.FindSolutionPath(_selectedProject.ProjectDir, _selectedProject.Name);

        if (target is null)
        {
            bool ok = false;
            await RunManagedBuildAsync(async () => ok = await _buildService.RegenerateProjectFilesAsync(_selectedProject));
            if (!ok) return;
            target = ProjectDiscoveryService.FindSolutionPath(_selectedProject.ProjectDir, _selectedProject.Name);
        }

        if (target is not null)
        {
            Process.Start(new ProcessStartInfo { FileName = target, UseShellExecute = true });
        }
    }

    private async void PackageWin64_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedProject is null || _isBuildRunning || _buildService.IsBusy) return;
        var dlg = new OpenFolderDialog
        {
            Title = $"Select output folder for packaged '{_selectedProject.Name}' (Win64 Development)"
        };
        if (dlg.ShowDialog(this) != true) return;

        await RunManagedBuildAsync(() => _buildService.PackageWin64Async(_selectedProject, dlg.FolderName, "Development"));
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedProject is not null && Directory.Exists(_selectedProject.ProjectDir))
        {
            Process.Start(new ProcessStartInfo { FileName = _selectedProject.ProjectDir, UseShellExecute = true });
        }
    }

    private void OpenLog_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedProject is null) return;
        var logsDir = Path.Combine(_selectedProject.ProjectDir, "Saved", "Logs");
        var mainLog = Path.Combine(logsDir, $"{_selectedProject.Name}.log");

        if (File.Exists(mainLog))
        {
            Process.Start(new ProcessStartInfo { FileName = mainLog, UseShellExecute = true });
        }
        else if (Directory.Exists(logsDir))
        {
            var latest = Directory.EnumerateFiles(logsDir, "*.log")
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
            Process.Start(new ProcessStartInfo { FileName = latest ?? logsDir, UseShellExecute = true });
        }
        else
        {
            System.Windows.MessageBox.Show("No Saved/Logs folder found for this project yet.", "Logs", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private async void CloseRunningEditor_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedProject?.RunningEditorPid is int pid)
        {
            await CloseEditorProcessAsync(pid, _selectedProject.Name);
            await PollRunningEditorsAsync();
        }
    }

    private void EngineOverrideCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEngineCombo || _selectedProject is null) return;
        if (EngineOverrideCombo.SelectedItem is ComboBoxItem item)
        {
            var root = item.Tag?.ToString() ?? "";
            if (string.IsNullOrEmpty(root))
            {
                _settings.EngineOverrides.Remove(_selectedProject.UProjectPath);
                _selectedProject.EngineOverrideRoot = null;
            }
            else
            {
                _settings.EngineOverrides[_selectedProject.UProjectPath] = root;
                _selectedProject.EngineOverrideRoot = root;
            }
            _settings.Save();
            _selectedProject.EffectiveEngine = EngineDiscoveryService.MatchEngine(
                _selectedProject.EngineAssociation, _selectedProject.EngineOverrideRoot, _engines);
            _engineComboOverrideRoot = _selectedProject.EngineOverrideRoot;
            UpdateInspectorUI();
            _ = RefreshProjectStatusAsync(_selectedProject);
        }
    }

    private void InspectorPath_Click(object sender, MouseButtonEventArgs e)
    {
        if (_selectedProject is not null)
        {
            ConsoleStatusText.Text = TryCopyToClipboard(_selectedProject.UProjectPath)
                ? "Copied .uproject path to clipboard"
                : "Clipboard busy — try again";
        }
    }

    // =========================================================================
    // Console Helpers
    // =========================================================================

    private double GetMaxConsoleHeight()
    {
        double available = ActualHeight > 0 ? ActualHeight - 250 : Height - 250;
        return Math.Max(140, available);
    }

    private void ApplyConsoleRowHeight(double desiredHeight)
    {
        double clamped = Math.Clamp(desiredHeight, 95, GetMaxConsoleHeight());
        ConsoleRow.Height = new GridLength(clamped, GridUnitType.Pixel);
    }

    private void SetConsoleExpanded(bool expanded)
    {
        _isConsoleExpanded = expanded;
        ConsoleBox.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        ToggleConsoleBtn.Content = expanded ? "\u25BC  Build Console" : "\u25B2  Build Console";
        if (expanded)
        {
            ApplyConsoleRowHeight(_consoleExpandedHeight);
        }
        else
        {
            ConsoleRow.Height = GridLength.Auto;
        }
    }

    private void ConsoleResizeThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (!_isConsoleExpanded)
        {
            // Dragging upward from the collapsed bar opens the console smoothly
            if (e.VerticalChange < -3)
            {
                _consoleExpandedHeight = Math.Clamp(95 - e.VerticalChange, 95, GetMaxConsoleHeight());
                SetConsoleExpanded(true);
            }
            return;
        }

        double currentHeight = ConsoleRow.Height.IsAbsolute ? ConsoleRow.Height.Value : _consoleExpandedHeight;
        double nextHeight = currentHeight - e.VerticalChange;
        double maxHeight = GetMaxConsoleHeight();
        _consoleExpandedHeight = Math.Clamp(nextHeight, 95, maxHeight);
        ConsoleRow.Height = new GridLength(_consoleExpandedHeight, GridUnitType.Pixel);
    }

    private void ConsoleResizeThumb_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (_isConsoleExpanded)
        {
            _settings.ConsoleHeight = _consoleExpandedHeight;
            _settings.Save();
        }
    }

    private void ToggleConsole_Click(object sender, RoutedEventArgs e) => SetConsoleExpanded(!_isConsoleExpanded);

    private void CancelBuild_Click(object sender, RoutedEventArgs e) => _buildService.CancelActiveTask();

    private void ClearLog_Click(object sender, RoutedEventArgs e) => ConsoleBox.Document.Blocks.Clear();

    private void CopyLog_Click(object sender, RoutedEventArgs e)
    {
        var text = new TextRange(ConsoleBox.Document.ContentStart, ConsoleBox.Document.ContentEnd).Text;
        if (!string.IsNullOrEmpty(text))
        {
            ConsoleStatusText.Text = TryCopyToClipboard(text)
                ? "Copied console log to clipboard"
                : "Clipboard busy — try again";
        }
    }

    private static bool TryCopyToClipboard(string text)
    {
        // WPF Clipboard.SetText flushes OLE clipboard immediately and throws CLIPBRD_E_CANT_OPEN
        // when another app (Clipboard History, remote desktop, IDE) momentarily locks the clipboard.
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                System.Windows.Clipboard.SetDataObject(text, copy: true);
                return true;
            }
            catch (ExternalException)
            {
                Thread.Sleep(25);
            }
        }

        try
        {
            System.Windows.Clipboard.SetDataObject(text, copy: false);
            return true;
        }
        catch (ExternalException)
        {
            return false;
        }
    }

    private void OnBuildLogReceived(BuildLogEntry entry)
    {
        Dispatcher.BeginInvoke(() => AppendConsoleLine(entry));
    }

    private void OnBuildProgressChanged(double? percent, string statusText)
    {
        Dispatcher.BeginInvoke(() =>
        {
            ConsoleStatusText.Text = statusText;
            if (percent.HasValue)
            {
                BuildProgressBar.IsIndeterminate = false;
                BuildProgressBar.Value = percent.Value;
            }
            else
            {
                BuildProgressBar.IsIndeterminate = true;
            }
        });
    }

    private void AppendConsoleLine(BuildLogEntry entry)
    {
        var brush = entry.Severity switch
        {
            LogSeverity.Error => BrushError,
            LogSeverity.Warning => BrushWarning,
            LogSeverity.Progress => BrushProgress,
            LogSeverity.Success => BrushSuccess,
            _ => BrushInfo
        };

        var p = new Paragraph(new Run(entry.Text) { Foreground = brush })
        {
            Margin = new Thickness(0, 0, 0, 2),
            LineHeight = 17
        };
        ConsoleBox.Document.Blocks.Add(p);

        // Trim very old lines so memory stays tiny during huge clean rebuilds
        if (ConsoleBox.Document.Blocks.Count > 2500)
        {
            ConsoleBox.Document.Blocks.Remove(ConsoleBox.Document.Blocks.FirstBlock);
        }

        ConsoleBox.ScrollToEnd();
    }
}
