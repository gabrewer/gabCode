using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using GabCode.Windows.Projects;
using GabCode.Windows.Terminal.Hosting;
using GabCode.Windows.Terminal.Profiles;
using GabCode.Windows.Terminal.Views;
using GabCode.Windows.Terminal.Settings;

namespace GabCode.Windows;

public partial class MainWindow : Window
{
    private ProjectContext? project;
    private readonly WorkspaceProjectLoader projectLoader;
    private readonly WorkspaceProjectCreator projectCreator = new();
    private readonly WorkspaceSelectionPreference selectionPreference;
    private readonly LastWorkspacePreference lastWorkspacePreference;
    private readonly WorktreeReferenceStore worktreeReferences = new();
    private readonly DispatcherTimer referenceRefresh = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(2) };
    private bool readingReferences;
    private long referenceRevision;
    private ReferenceTarget? referenceSnapshotTarget;
    private IReadOnlyList<ReferencePresentationItem> referenceSnapshot = [];
    private string? activeWorkspacePath;
    private readonly GitWorktreeDiscovery worktreeDiscovery = new();
    private readonly IGabCodeInstanceLauncher instanceLauncher;
    private readonly TerminalProfileResolver profileResolver;
    private readonly ITerminalExitConfirmationService exitConfirmation;
    private RetainedTerminalLayout? terminalLayout;
    private readonly WorktreeChangeReviewService reviewService = new();
    private WorktreeReviewSidebar? reviewSidebar;
    private CancellationTokenSource? diffCancellation;
    private ReadOnlyDiffView? diffView;
    private UIElement? diffReturnFocus;
    private ReviewFile? activeDiffFile;
    private long diffGeneration;
    private WorktreeTerminalRegistry? terminalRegistry;
    private TerminalSessionView? piTerminal;
    private TerminalSessionView? commandsTerminal;
    private TerminalSessionView? openingFocusTarget;
    private bool closeInProgress;
    private bool allowClose;
    private CancellationTokenSource? discoveryCancellation;
    private TaskCompletionSource? refreshCompletion;
    private CancellationTokenSource? workspaceOpenCancellation;
    private CancellationTokenSource? worktreeActionCancellation;
    private string? worktreeActionRepositoryPath;
    private readonly VisualStudioCodePreference visualStudioCodePreference = new();
    private readonly TerminalFontPreferenceStore terminalFontPreference = new();
    private TerminalFontSettingsDialog? terminalFontSettingsDialog;
    private WorktreeNavigationState? worktreeState;
    private WorktreeRefreshCoordinator? refreshCoordinator;
    private bool applyingWorktreeSelection;
    private string? retainedWorktreePath;
    private string? retainedWorktreeRepositoryPath;
    private WorktreeNavigationEntry? blockedWorktreeEntry;
    private readonly HashSet<WorktreeTerminalPair> observedTerminalPairs = [];
    private readonly HashSet<string> closingWorkspacePaths = new(WorktreePath.Comparer);
    private readonly WorkspaceMutationGate workspaceMutationGate = new();
    private static readonly RoutedCommand RefreshWorktreesCommand = new("Refresh Worktrees", typeof(MainWindow));

    public MainWindow()
        : this(null, TerminalProfileResolver.CreateDefault(), new TerminalExitConfirmationService(), isProjectInitialization: true)
    {
    }

    public MainWindow(string workingDirectory)
        : this(new ProjectContext("gabCode", workingDirectory), TerminalProfileResolver.CreateDefault(), new TerminalExitConfirmationService(), isProjectInitialization: true)
    {
    }

    internal MainWindow(ProjectContext project, TerminalProfileResolver profileResolver, ITerminalExitConfirmationService exitConfirmation, IGabCodeInstanceLauncher? instanceLauncher = null)
        : this(project ?? throw new ArgumentNullException(nameof(project)), profileResolver, exitConfirmation, isProjectInitialization: true, instanceLauncher)
    {
    }

    internal MainWindow(string workingDirectory, TerminalProfileResolver profileResolver, ITerminalExitConfirmationService exitConfirmation)
        : this(new ProjectContext("gabCode", workingDirectory), profileResolver, exitConfirmation, isProjectInitialization: true)
    {
    }

    // Explicit preference injection keeps isolated workflow tests away from the real user profile.
    internal MainWindow(TerminalProfileResolver profileResolver, ITerminalExitConfirmationService exitConfirmation,
        LastWorkspacePreference lastWorkspacePreference, WorkspaceSelectionPreference selectionPreference, WorkspacePanelLayoutStore? dockStore = null)
        : this(null, profileResolver, exitConfirmation, isProjectInitialization: true, null,
            lastWorkspacePreference, selectionPreference, dockStore)
    {
    }

    private MainWindow(ProjectContext? project, TerminalProfileResolver profileResolver, ITerminalExitConfirmationService exitConfirmation,
        bool isProjectInitialization, IGabCodeInstanceLauncher? instanceLauncher = null,
        LastWorkspacePreference? lastWorkspacePreference = null, WorkspaceSelectionPreference? selectionPreference = null,
        WorkspacePanelLayoutStore? dockStore = null)
    {
        this.project = project;
        this.dockStore = dockStore ?? new WorkspacePanelLayoutStore();
        this.selectionPreference = selectionPreference ?? new WorkspaceSelectionPreference();
        this.lastWorkspacePreference = lastWorkspacePreference ?? new LastWorkspacePreference();
        projectLoader = new WorkspaceProjectLoader(selectionPreference: this.selectionPreference);
        this.profileResolver = profileResolver ?? throw new ArgumentNullException(nameof(profileResolver));
        this.exitConfirmation = exitConfirmation ?? throw new ArgumentNullException(nameof(exitConfirmation));
        this.instanceLauncher = instanceLauncher ?? new GabCodeInstanceLauncher();
        InitializeComponent();
        referenceRefresh.Tick += (_, _) => _ = UpdateWorktreeReferencesAsync();
        Loaded += (_, _) => referenceRefresh.Start();
        terminalFontPreference.Changed += TerminalFontPreference_Changed;
        InputBindings.Add(new KeyBinding(RefreshWorktreesCommand, Key.F5, ModifierKeys.None) { CommandTarget = this });
        CommandBindings.Add(new CommandBinding(RefreshWorktreesCommand, RefreshWorktreesCommand_Executed, RefreshWorktreesCommand_CanExecute));
        Closing += MainWindow_Closing;
        PreviewKeyDown += DockDrag_PreviewKeyDown;
        Activated += (_, _) => TryApplyOpeningFocus();
        Deactivated += (_, _) => openingFocusTarget = null;
        PreviewGotKeyboardFocus += (_, args) =>
        {
            if (openingFocusTarget is not { } target || args.NewFocus is not DependencyObject next ||
                ReferenceEquals(next, this) || ReferenceEquals(next, target) || target.IsAncestorOf(next)) return;
            openingFocusTarget = null;
        };

        if (project is null)
        {
            SwapTerminalsButton.IsEnabled = false;
            return;
        }

        if (!Directory.Exists(project.ProjectFolder))
        {
            ShowWorkingDirectoryFailure(project.ProjectFolder);
            return;
        }

        ActivateProject(project);
    }

    internal TerminalSessionView? PiTerminal => piTerminal;
    internal TerminalSessionView? CommandsTerminal => commandsTerminal;
    internal string? ProjectFolder => project?.ProjectFolder;
    internal bool IsPiInMain => terminalLayout?.IsPiInMain is true;
    internal int ActiveTerminalCount => terminalRegistry?.ActiveTerminalCount ?? 0;

    internal void ShowPiInMain()
    {
        openingFocusTarget = null;
        terminalLayout?.ShowPiInMain();
        piTerminal?.RefreshLayout();
        commandsTerminal?.RefreshLayout();
        piTerminal?.FocusTerminal();
        if (piTerminal is { } top && top.State is not GabCode.Windows.Terminal.Conpty.TerminalSessionState.Running)
            openingFocusTarget = top;
    }

    internal void ShowCommandsInMain()
    {
        openingFocusTarget = null;
        terminalLayout?.ShowCommandsInMain();
        piTerminal?.RefreshLayout();
        commandsTerminal?.RefreshLayout();
        commandsTerminal?.FocusTerminal();
        if (commandsTerminal is { } top && top.State is not GabCode.Windows.Terminal.Conpty.TerminalSessionState.Running)
            openingFocusTarget = top;
    }

    private void ActivateProject(ProjectContext nextProject)
    {
        CloseReviewDiff(restoreFocus: false);
        project = nextProject;
        Title = nextProject.WindowTitle;
        AutomationProperties.SetName(this, Title);
        WorktreePathText.Text = nextProject.ProjectFolder;
        WorktreePathText.ToolTip = nextProject.ProjectFolder;
        WorktreeFailureSurface.Visibility = Visibility.Collapsed;
        EmptyProjectSurface.Visibility = Visibility.Collapsed;
        TerminalWorkspace.Visibility = Visibility.Visible;
        EnsureDockHosts();
        SwapTerminalsButton.IsEnabled = true;
        CreateTerminalWorkspace();
        SyncReviewSidebar();
        _ = RefreshWorktreesAsync();
    }

    private void SyncReviewSidebar()
    {
        if (project is null) return;
        if (reviewSidebar is null)
        {
            reviewSidebar = new WorktreeReviewSidebar(reviewService);
            reviewSidebar.ConfigureBranchMenu(CreateBranchStashMenu());
            reviewSidebar.DiffRequested += (file, focus) => _ = OpenReviewDiffAsync(file, focus);
            reviewSidebar.SelectionRetained += file => _ = RefreshReviewDiffAsync(file);
            reviewSidebar.DocumentStale += reason =>
            {
                if (diffView is null) return;
                ++diffGeneration;
                diffCancellation?.Cancel();
                diffView.MarkStale(reason);
            };
            reviewSidebar.SelectionInvalidated += () =>
            {
                CloseReviewDiff(restoreFocus: false);
                RefreshStatusText.Text = "Selected review file is no longer available; the read-only diff was closed.";
            };
            ReviewSidebarRegion.Content = reviewSidebar;
            ReviewSidebarRegion.Visibility = Visibility.Visible;
        }
        ReviewSidebarRegion.IsEnabled = true;
        reviewSidebar.Select(project.ProjectFolder, project.MainBranch);
        UpdateReviewBranch();
    }

    private void UpdateReviewBranch()
    {
        if (project is null || reviewSidebar is null) return;
        var entry = worktreeState?.Entries.FirstOrDefault(e => WorktreePath.Comparer.Equals(e.Path, project.ProjectFolder) && e.Availability == WorktreeAvailability.Available);
        reviewSidebar.SetCurrentBranch(project.ProjectFolder, entry?.Branch);
    }

    private void CreateTerminalWorkspace()
    {
        openingFocusTarget = null;
        ClosedWorkspaceSurface.Visibility = Visibility.Collapsed;
        ReferencesStatus.Text = string.Empty;
        ReferencesStatus.ToolTip = null;
        ++referenceRevision;
        referenceSnapshotTarget = null;
        referenceSnapshot = [];
        UpdateReferenceButtons(referenceSnapshot);
        _ = UpdateWorktreeReferencesAsync();
        var pair = (terminalRegistry ??= new WorktreeTerminalRegistry(profileResolver.Resolve, () => terminalFontPreference.EffectiveSelection, activeWorkspacePath)).GetOrCreate(project!.ProjectFolder);
        var newlyOpened = !pair.First.HasStarted && !pair.Second.HasStarted;
        ObserveTerminalPair(pair);
        MarkTerminalPairOwned(pair);
        pair.Attach(MainTerminalRegion, BottomTerminalRegion);
        piTerminal = pair.First;
        commandsTerminal = pair.Second;
        terminalLayout = pair.Layout;
        ShowPiInMain();
        if (newlyOpened) openingFocusTarget = piTerminal;
        _ = Dispatcher.BeginInvoke(TryApplyOpeningFocus, DispatcherPriority.Input);
    }

    private void ShowWorkingDirectoryFailure(string directory)
    {
        EmptyProjectSurface.Visibility = Visibility.Collapsed;
        TerminalWorkspace.Visibility = Visibility.Collapsed;
        SwapTerminalsButton.IsEnabled = false;
        WorktreeFailureMessage.Text = $"The project folder does not exist or is unavailable: {directory}";
        WorktreeFailureSurface.Visibility = Visibility.Visible;
    }

    private async void OpenWorkspaceButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "gabCode workspace (*.gabcode-workspace)|*.gabcode-workspace", CheckFileExists = true };
        if (dialog.ShowDialog(this) == true) await OpenWorkspaceAsync(dialog.FileName);
    }

    internal async Task<bool> OpenWorkspaceAsync(string workspacePath)
    {
        if (workspaceOpenCancellation is not null || worktreeActionCancellation is not null || workspaceMutationGate.IsEntered) return false;
        if (discoveryCancellation is not null)
        {
            if (refreshCompletion is not { } completion) return false;
            discoveryCancellation.Cancel();
            await completion.Task;
        }
        workspaceOpenCancellation = new CancellationTokenSource();
        RefreshStatusText.Text = "Opening workspace…";
        if (project is null) EmptyProjectMessage.Text = "Opening workspace…";
        var openingNotice = StartSlowDiscoveryNotice(() =>
        {
            if (project is null) EmptyProjectMessage.Text = "Opening the workspace is taking longer than expected. You can cancel.";
            else RefreshStatusText.Text = "Opening the workspace is taking longer than expected. You can cancel.";
        });
        CancelDiscoveryButton.Visibility = Visibility.Visible;
        if (project is not null)
        {
            CancelRefreshButton.Visibility = Visibility.Visible;
            CancelRefreshButton.Content = "Cancel opening";
            AutomationProperties.SetName(CancelRefreshButton, "Cancel workspace opening");
        }
        try
        {
            var nextProject = await projectLoader.LoadAsync(workspacePath, workspaceOpenCancellation.Token);
            openingNotice.Stop();
            if (ProjectWindowRouting.ShouldLaunchNewWindow(project is not null))
            {
                instanceLauncher.Launch(Path.GetFullPath(workspacePath));
                return true;
            }
            activeWorkspacePath = Path.GetFullPath(workspacePath);
            ActivateProject(nextProject);
            RestoreDockLayout();
            _ = UpdateWorktreeReferencesAsync();
            await lastWorkspacePreference.WriteAsync(activeWorkspacePath);
            if (nextProject.UsedPrimaryFallback)
                RefreshStatusText.Text = $"The previously selected worktree is no longer available. Opened {Path.GetFileName(nextProject.ProjectFolder)} instead.";
            return true;
        }
        catch (OperationCanceledException)
        {
            RefreshStatusText.Text = "Workspace opening was cancelled.";
            if (project is null) EmptyProjectMessage.Text = RefreshStatusText.Text;
            return false;
        }
        catch (Exception exception)
        {
            var heading = exception is FormatException ? "Invalid workspace file" : "Workspace could not be opened";
            var reason = DescribeWorkspaceOpenFailure(exception);
            var details = $"Reason: {reason}\nWorkspace file: {Path.GetFullPath(workspacePath)}";
            WorktreeFailureHeading.Text = heading;
            if (project is null)
            {
                EmptyProjectHeading.Text = heading;
                EmptyProjectMessage.Text = $"{details}\nChoose another workspace or create one for an existing Git folder.";
                EmptyProjectSurface.Visibility = Visibility.Visible;
                WorktreeFailureSurface.Visibility = Visibility.Collapsed;
            }
            else
            {
                WorktreeFailureMessage.Text = details;
                WorktreeFailureSurface.Visibility = Visibility.Visible;
            }
            return false;
        }
        finally
        {
            openingNotice.Stop();
            workspaceOpenCancellation.Dispose();
            workspaceOpenCancellation = null;
            CancelDiscoveryButton.Visibility = Visibility.Collapsed;
            CancelRefreshButton.Content = "Cancel";
            AutomationProperties.SetName(CancelRefreshButton, "Cancel worktree refresh");
            if (worktreeActionCancellation is null && discoveryCancellation is null) CancelRefreshButton.Visibility = Visibility.Collapsed;
            if (project is not null) _ = RefreshWorktreesAsync();
        }
    }

    private async void CreateWorkspaceButton_Click(object sender, RoutedEventArgs e)
    {
        var projectFolderDialog = new OpenFolderDialog { Title = "Select Project Folder" };
        if (projectFolderDialog.ShowDialog(this) != true) return;
        var workspaceName = WorkspaceCreationDefaults.GetWorkspaceName(projectFolderDialog.FolderName);
        var projectRoot = projectFolderDialog.FolderName;
        IReadOnlyDictionary<string, string> branches;
        discoveryCancellation = new CancellationTokenSource();
        CancelDiscoveryButton.Visibility = Visibility.Visible;
        OpenWorkspaceButton.IsEnabled = false;
        CreateWorkspaceButton.IsEnabled = false;
        var discoveryRequest = discoveryCancellation;
        EmptyProjectMessage.Text = "Searching for Git repositories…";
        var discoveryIsSlow = false;
        var discoveryNotice = StartSlowDiscoveryNotice(() =>
        {
            discoveryIsSlow = true;
            EmptyProjectMessage.Text = "Git discovery is taking longer than expected. You can cancel.";
        });
        var discoveryProgress = new Progress<GitDiscoveryProgress>(status =>
        {
            if (!ReferenceEquals(discoveryCancellation, discoveryRequest) || discoveryRequest.IsCancellationRequested) return;
            var prefix = discoveryIsSlow ? "Git discovery is taking longer than expected. You can cancel. " : string.Empty;
            EmptyProjectMessage.Text = $"{prefix}{status.Phase}: {status.FoldersScanned} folders scanned; {status.RepositoriesFound} repositories found.";
        });
        try
        {
            branches = await worktreeDiscovery.DiscoverAsync(projectRoot, discoveryProgress, discoveryCancellation.Token);
        }
        catch (OperationCanceledException)
        {
            EmptyProjectMessage.Text = "Git repository discovery was cancelled. Choose a project folder to try again.";
            return;
        }
        catch (Exception exception)
        {
            WorktreeFailureMessage.Text = exception.Message;
            WorktreeFailureSurface.Visibility = Visibility.Visible;
            return;
        }
        finally
        {
            discoveryNotice.Stop();
            discoveryCancellation.Dispose();
            discoveryCancellation = null;
            CancelDiscoveryButton.Visibility = Visibility.Collapsed;
            OpenWorkspaceButton.IsEnabled = true;
            CreateWorkspaceButton.IsEnabled = true;
        }
        var branchDialog = new WorkspaceBranchDialog(branches.Keys.Order().ToArray()) { Owner = this };
        if (branchDialog.ShowDialog() != true) return;
        var nameDialog = new WorkspaceNameDialog(workspaceName) { Owner = this };
        if (nameDialog.ShowDialog() != true) return;
        var saveDialog = new SaveFileDialog
        {
            Filter = "gabCode workspace (*.gabcode-workspace)|*.gabcode-workspace",
            DefaultExt = ".gabcode-workspace",
            FileName = $"{nameDialog.WorkspaceName}.gabcode-workspace",
            OverwritePrompt = false,
        };
        if (saveDialog.ShowDialog(this) != true) return;
        try
        {
            var created = await projectCreator.CreateAsync(saveDialog.FileName, nameDialog.WorkspaceName, projectRoot, branchDialog.Branch, ProjectWindowRouting.ShouldLaunchNewWindow(project is not null));
            if (project is null)
            {
                var loadedProject = await projectLoader.LoadAsync(saveDialog.FileName);
                activeWorkspacePath = Path.GetFullPath(saveDialog.FileName);
                ActivateProject(loadedProject);
                RestoreDockLayout();
            }
        }
        catch (Exception exception)
        {
            WorktreeFailureMessage.Text = exception.Message;
            WorktreeFailureSurface.Visibility = Visibility.Visible;
        }
    }

    internal static DispatcherTimer StartSlowDiscoveryNotice(Action showNotice)
    {
        var threshold = TimeSpan.FromSeconds(3);
        var started = Stopwatch.GetTimestamp();
        var timer = new DispatcherTimer { Interval = threshold };
        timer.Tick += (_, _) =>
        {
            var remaining = threshold - Stopwatch.GetElapsedTime(started);
            if (remaining > TimeSpan.Zero)
            {
                timer.Interval = remaining;
                return;
            }
            timer.Stop();
            showNotice();
        };
        timer.Start();
        return timer;
    }

    private void CancelDiscoveryButton_Click(object sender, RoutedEventArgs e)
    {
        discoveryCancellation?.Cancel();
        workspaceOpenCancellation?.Cancel();
    }

    private async Task<bool> ReplaceProjectAsync(ProjectContext nextProject)
    {
        if (piTerminal is not null || commandsTerminal is not null)
        {
            if (ActiveTerminalCount != 0 && exitConfirmation.Confirm(this, ActiveTerminalCount) == TerminalExitDecision.Cancel) return false;
            await (terminalRegistry?.CloseAllAsync() ?? Task.CompletedTask);
            openingFocusTarget = null;
            piTerminal = null;
            commandsTerminal = null;
            terminalLayout = null;
        }
        ActivateProject(nextProject);
        return true;
    }

    private void RefreshWorktreesCommand_Executed(object sender, ExecutedRoutedEventArgs e) => _ = RefreshWorktreesAsync();

    private void RefreshWorktreesCommand_CanExecute(object sender, CanExecuteRoutedEventArgs e)
    {
        e.CanExecute = project is not null && discoveryCancellation is null && workspaceOpenCancellation is null && worktreeActionCancellation is null;
        e.Handled = true;
    }

    private void OpenTerminalFontSettings_Click(object sender, RoutedEventArgs e)
    {
        terminalFontSettingsDialog ??= new TerminalFontSettingsDialog(terminalFontPreference, visualStudioCodePreference);
        terminalFontSettingsDialog.Owner = this;
        terminalFontSettingsDialog.Closed += (_, _) =>
        {
            terminalFontSettingsDialog = null;
            Activate();
        };
        terminalFontSettingsDialog.Show();
        terminalFontSettingsDialog.Activate();
    }

    private void TerminalFontPreference_Changed(TerminalFontSelection selection)
    {
        Dispatcher.InvokeAsync(() => terminalRegistry?.ApplyFont(selection), DispatcherPriority.DataBind);
    }

    private void SwapTerminalsButton_Click(object sender, RoutedEventArgs e)
    {
        if (terminalLayout?.HasDocument is true) return;
        if (IsPiInMain) ShowCommandsInMain(); else ShowPiInMain();
    }

    internal async Task OpenReviewDiffAsync(ReviewFile file, UIElement? returnFocus = null)
    {
        if (project is null || terminalLayout is null || ClosedWorkspaceSurface.Visibility == Visibility.Visible) return;
        var worktree = project.ProjectFolder;
        diffCancellation?.Cancel();
        diffCancellation?.Dispose();
        diffCancellation = new CancellationTokenSource();
        var token = diffCancellation.Token;
        var generation = ++diffGeneration;
        diffReturnFocus = returnFocus ?? diffReturnFocus;
        activeDiffFile = file;
        var comparison = file.Group switch
        {
            ReviewGroup.Staged => "HEAD → index",
            ReviewGroup.Unstaged when file.Status == ReviewStatus.Untracked => "empty → worktree",
            ReviewGroup.Unstaged when file.Status == ReviewStatus.Conflicted => "unmerged stages",
            ReviewGroup.Unstaged => "index → worktree",
            _ => file.Comparison ?? "commit comparison"
        };
        var displayPath = file.OldPath is null ? file.Path : file.OldPath + " → " + file.Path;
        var label = $"{displayPath} — {file.Status} — {comparison}{(file.CommitSha is null ? string.Empty : " — " + file.CommitSha)}";
        var currentFile = ReadOnlyDiffView.CurrentFile(worktree, file);
        var view = new ReadOnlyDiffView(label, currentFile);
        view.CloseRequested += (_, _) => { if (ReferenceEquals(diffView, view)) CloseReviewDiff(); };
        view.RetryRequested += (_, _) =>
        {
            if (!ReferenceEquals(diffView, view)) return;
            view.AllowViewerRetry();
            _ = RefreshReviewDiffAsync(file);
        };
        view.OpenCurrentFileRequested += (_, _) =>
        {
            if (!ReferenceEquals(diffView, view) || currentFile is null || project is null ||
                !WorktreePath.Comparer.Equals(project.ProjectFolder, worktree) || ReadOnlyDiffView.CurrentFile(worktree, file) is null) return;
            try { OpenInVsCode(currentFile); }
            catch (Exception exception) { RefreshStatusText.Text = $"Could not open current file in VS Code: {exception.Message}"; }
        };
        var tabs = new TabControl { Background = SystemParameters.HighContrast ? SystemColors.WindowBrush : System.Windows.Media.Brushes.Black };
        var firstTab = new TabItem { Header = "Terminal 1" };
        var secondTab = new TabItem { Header = "Terminal 2" };
        AutomationProperties.SetName(firstTab, "First terminal");
        AutomationProperties.SetName(secondTab, "Second terminal");
        tabs.Items.Add(firstTab);
        tabs.Items.Add(secondTab);
        var previousView = diffView;
        terminalLayout.OpenDocument(view, terminalLayout.HasDocument ? (TabControl)BottomTerminalRegion.Content : tabs);
        previousView?.DisposeViewer();
        diffView = view;
        SwapTerminalsButton.IsEnabled = false;
        view.FocusDocument();
        try
        {
            if (file.Status == ReviewStatus.Conflicted)
            {
                view.ShowUnavailable("Unresolved conflict — normal two-way diff unavailable.");
                return;
            }
            view.BeginViewerInitialization();
            var document = await reviewService.GetReviewDocumentAsync(worktree, file, project.MainBranch, token);
            if (generation == diffGeneration && ReferenceEquals(diffView, view) && WorktreePath.Comparer.Equals(project?.ProjectFolder, worktree))
                await view.ShowDocumentAsync(document, generation, worktree + ":" + file.Identity, file.Path, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (generation == diffGeneration && ReferenceEquals(diffView, view)) { view.ShowUnavailable(error.Message); }
    }

    private async Task RefreshReviewDiffAsync(ReviewFile file)
    {
        if (project is null || diffView is null || activeDiffFile?.Identity != file.Identity) return;
        var path = project.ProjectFolder;
        diffCancellation?.Cancel(); diffCancellation?.Dispose();
        diffCancellation = new CancellationTokenSource();
        var token = diffCancellation.Token;
        var current = ++diffGeneration;
        var view = diffView;
        try
        {
            if (file.Status == ReviewStatus.Conflicted)
            {
                view.ShowUnavailable("Unresolved conflict — normal two-way diff unavailable.");
                return;
            }
            view.BeginViewerInitialization();
            var document = await reviewService.GetReviewDocumentAsync(path, file, project.MainBranch, token);
            if (current == diffGeneration && ReferenceEquals(diffView, view) && WorktreePath.Comparer.Equals(project?.ProjectFolder, path))
                await view.ShowDocumentAsync(document, current, path + ":" + file.Identity, file.Path, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (current == diffGeneration && ReferenceEquals(diffView, view)) { view.ShowUnavailable(error.Message); }
    }

    private void CloseReviewDiff(bool restoreFocus = true)
    {
        ++diffGeneration;
        diffCancellation?.Cancel();
        diffCancellation?.Dispose();
        diffCancellation = null;
        if (diffView is null) return;
        var closingView = diffView;
        diffView = null;
        terminalLayout?.CloseDocument();
        closingView.DisposeViewer();
        SwapTerminalsButton.IsEnabled = terminalLayout is not null;
        var target = diffReturnFocus;
        var file = activeDiffFile;
        diffReturnFocus = null;
        activeDiffFile = null;
        if (restoreFocus && target is { IsVisible: true } && target.Focus()) return;
        if (restoreFocus && file is not null && reviewSidebar?.FocusFile(file) is true) return;
        if (restoreFocus) (IsPiInMain ? piTerminal : commandsTerminal)?.FocusTerminal();
    }

    private async void RefreshWorktrees_Click(object sender, RoutedEventArgs e) => await RefreshWorktreesAsync();

    private async Task RefreshWorktreesAsync()
    {
        if (project is null || discoveryCancellation is not null || workspaceOpenCancellation is not null || worktreeActionCancellation is not null || workspaceMutationGate.IsEntered) return;
        discoveryCancellation = new CancellationTokenSource();
        var completion = refreshCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var generation = refreshCoordinator?.BeginRefresh() ?? 0;
        RefreshWorktreesButton.IsEnabled = false;
        CancelRefreshButton.Visibility = Visibility.Visible;
        RefreshStatusText.Text = "Refreshing worktrees…";
        try
        {
            var anchor = worktreeState?.Entries.FirstOrDefault(entry => entry.IsPrimary)?.Path ?? project.ProjectFolder;
            var reconciliation = await worktreeDiscovery.ReconcileMissingSecondaryWorktreesAsync(anchor, discoveryCancellation.Token);
            ReconcileWorktrees(reconciliation.Entries, generation, confirmedRemoval: true);
            if (!reconciliation.Entries.Any(entry => WorktreePath.Comparer.Equals(entry.Path, project.ProjectFolder)))
            {
                var safe = reconciliation.Entries.FirstOrDefault(entry => string.Equals(entry.Branch, project.MainBranch, StringComparison.Ordinal))
                    ?? reconciliation.Entries.First(entry => entry.IsPrimary);
                SelectWorktree(safe.Path, safe.Branch!);
            }
            RefreshStatusText.Text = reconciliation.PrunedPaths.Count == 0 ? string.Empty : $"Removed missing worktree: {string.Join(", ", reconciliation.PrunedPaths)}.";
        }
        catch (OperationCanceledException) { RefreshStatusText.Text = "Worktree refresh cancelled."; }
        catch (Exception exception) { RefreshStatusText.Text = $"Could not refresh worktrees: {exception.Message}"; }
        finally
        {
            discoveryCancellation.Dispose();
            discoveryCancellation = null;
            if (ReferenceEquals(refreshCompletion, completion)) refreshCompletion = null;
            completion.TrySetResult();
            RefreshWorktreesButton.IsEnabled = workspaceOpenCancellation is null;
            if (workspaceOpenCancellation is null) CancelRefreshButton.Visibility = Visibility.Collapsed;
        }
    }

    private void ReconcileWorktrees(IReadOnlyList<GitWorktreeEntry> entries, long generation = 0, bool confirmedRemoval = false)
    {
        var previousPaths = worktreeState?.Entries.Select(entry => entry.Path).ToArray() ?? [];
        var registered = entries.Where(entry => entry.Branch is not null).Select(entry => new RegisteredWorktree(entry.Path, entry.Branch!, entry.IsPrimary));
        worktreeState ??= new WorktreeNavigationState(registered);
        foreach (var pair in terminalRegistry?.Pairs ?? []) MarkTerminalPairOwned(pair);
        refreshCoordinator ??= new WorktreeRefreshCoordinator(worktreeState);
        if (generation == 0) generation = refreshCoordinator.BeginRefresh();
        if (!refreshCoordinator.TryReconcile(generation, registered)) return;
        var retainedPaths = worktreeState.Entries.Concat(worktreeState.Orphaned).Select(entry => entry.Path).ToHashSet(WorktreePath.Comparer);
        foreach (var removedPath in previousPaths.Where(path => !retainedPaths.Contains(path))) _ = RemoveWorktreeReferencesAsync(removedPath);
        if (confirmedRemoval)
        {
            var confirmedGeneration = refreshCoordinator.BeginRefresh();
            if (!refreshCoordinator.TryReconcile(confirmedGeneration, registered)) return;
        }
        PopulateWorktrees();
        UpdateReviewBranch();
    }

    private void CancelRefresh_Click(object sender, RoutedEventArgs e)
    {
        discoveryCancellation?.Cancel();
        worktreeActionCancellation?.Cancel();
        workspaceOpenCancellation?.Cancel();
    }

    private void PopulateWorktrees()
    {
        if (worktreeState is null) return;
        applyingWorktreeSelection = true;
        WorktreeList.Items.Clear();
        foreach (var entry in worktreeState.Entries)
        {
            var hasRunningTerminals = terminalRegistry?.Pairs.Any(pair => WorktreePath.Comparer.Equals(pair.Path, entry.Path) && pair.ActiveTerminalCount > 0) is true;
            var isSelected = WorktreePath.Comparer.Equals(entry.Path, project?.ProjectFolder);
            var item = new ListBoxItem { Tag = entry, Content = WorktreeSidebarItem.Create(entry, isSelected, hasRunningTerminals) };
            AutomationProperties.SetName(item, AutomationProperties.GetName((WorktreeSidebarItem)item.Content));
            WorktreeList.Items.Add(item);
            if (WorktreePath.Comparer.Equals(entry.Path, project?.ProjectFolder)) WorktreeList.SelectedItem = item;
        }
        if (worktreeState.Orphaned.Count != 0)
        {
            WorktreeList.Items.Add(new TextBlock { Text = "Orphaned terminals", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 8, 0, 4) });
            foreach (var entry in worktreeState.Orphaned)
            {
                var close = new Button { Content = "Close Terminals", Tag = entry, Margin = new Thickness(4, 0, 0, 0) };
                close.Click += CloseOrphanTerminals_Click;
                var sidebarItem = WorktreeSidebarItem.Create(entry, WorktreePath.Comparer.Equals(entry.Path, project?.ProjectFolder), (terminalRegistry?.GetActiveTerminalCount(entry.Path) ?? 0) > 0);
                var panel = new StackPanel();
                panel.Children.Add(sidebarItem);
                panel.Children.Add(close);
                var item = new ListBoxItem { Tag = entry, Content = panel };
                AutomationProperties.SetName(item, $"Orphaned terminals: {AutomationProperties.GetName(sidebarItem)}"); WorktreeList.Items.Add(item);
            }
        }
        applyingWorktreeSelection = false;
        UpdateSidebarIndicators();
    }

    private void MarkTerminalPairOwned(WorktreeTerminalPair pair) => worktreeState?.MarkTerminalPairCreated(pair.Path);

    private void ObserveTerminalPair(WorktreeTerminalPair pair)
    {
        if (!observedTerminalPairs.Add(pair)) return;
        pair.SessionChanged += TerminalPair_SessionChanged;
    }

    private void UnobserveTerminalPair(WorktreeTerminalPair pair)
    {
        if (!observedTerminalPairs.Remove(pair)) return;
        pair.SessionChanged -= TerminalPair_SessionChanged;
    }

    private void TerminalPair_SessionChanged(object? sender, EventArgs e)
    {
        if (closeInProgress || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        if (Dispatcher.CheckAccess()) { UpdateSidebarIndicators(); TryApplyOpeningFocus(); }
        else _ = Dispatcher.BeginInvoke(() => { UpdateSidebarIndicators(); TryApplyOpeningFocus(); }, DispatcherPriority.DataBind);
    }

    private void TryApplyOpeningFocus()
    {
        var target = openingFocusTarget;
        if (target is null || !ReferenceEquals(target, IsPiInMain ? piTerminal : commandsTerminal) || !ReferenceEquals(MainTerminalRegion.Content, target) ||
            !IsVisible || !IsActive || closeInProgress || Dispatcher.HasShutdownStarted) return;
        var source = PresentationSource.FromVisual(this) as System.Windows.Interop.HwndSource;
        if (source is null || NativeForegroundWindow() != source.Handle) return;
        if (target.State == GabCode.Windows.Terminal.Conpty.TerminalSessionState.Failed
            ? target.TryFocusFailedRetry() : target.TryFocusReadyTerminal())
        {
            openingFocusTarget = null;
            return;
        }
        var nativeFocusAtQueue = NativeFocusHandle();
        _ = Dispatcher.BeginInvoke(() =>
        {
            var nativeFocus = NativeFocusHandle();
            if (ReferenceEquals(openingFocusTarget, target) && !closeInProgress && IsVisible && IsActive &&
                ReferenceEquals(MainTerminalRegion.Content, target) &&
                ReferenceEquals(target, IsPiInMain ? piTerminal : commandsTerminal) &&
                terminalLayout?.HasDocument is not true && NativeForegroundWindow() == source.Handle &&
                (nativeFocus == nativeFocusAtQueue || nativeFocus == source.Handle || nativeFocus == IntPtr.Zero) &&
                (target.State == GabCode.Windows.Terminal.Conpty.TerminalSessionState.Failed
                    ? target.TryFocusFailedRetry() : target.TryFocusReadyTerminal()))
                openingFocusTarget = null;
        }, DispatcherPriority.Input);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetForegroundWindow")]
    private static extern IntPtr NativeForegroundWindow();

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetFocus")]
    private static extern IntPtr NativeFocusHandle();

    private void UpdateSidebarIndicators()
    {
        foreach (var item in WorktreeList.Items.OfType<ListBoxItem>())
        {
            if (item.Tag is not WorktreeNavigationEntry entry) continue;
            var sidebarItem = item.Content as WorktreeSidebarItem ??
                (item.Content as StackPanel)?.Children.OfType<WorktreeSidebarItem>().FirstOrDefault();
            if (sidebarItem is null) continue;
            var selected = WorktreePath.Comparer.Equals(entry.Path, project?.ProjectFolder);
            var running = (terminalRegistry?.GetActiveTerminalCount(entry.Path) ?? 0) > 0;
            sidebarItem.UpdateState(selected, running);
            var name = AutomationProperties.GetName(sidebarItem);
            AutomationProperties.SetName(item, entry.MissingRefreshes >= 2 ? $"Orphaned terminals: {name}" : name);
        }
    }

    private void WorktreeList_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(WorktreeList, e.OriginalSource as DependencyObject) is not ListBoxItem item || item.ContextMenu is null) return;
        e.Handled = true;
        if (!ConfigureWorktreeContextMenu(item)) return;
        item.ContextMenu.PlacementTarget = item;
        item.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        item.ContextMenu.IsOpen = true;
    }

    private void WorktreeList_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!SidebarContextMenuKeys.IsGesture(e.Key, Keyboard.Modifiers) ||
            ItemsControl.ContainerFromElement(WorktreeList, Keyboard.FocusedElement as DependencyObject) is not ListBoxItem item ||
            !ConfigureWorktreeContextMenu(item)) return;
        item.ContextMenu.PlacementTarget = item;
        item.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        item.ContextMenu.IsOpen = true;
        e.Handled = true;
    }

    private void WorktreeList_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (e.OriginalSource is ListBoxItem item && !ConfigureWorktreeContextMenu(item)) e.Handled = true;
    }

    private static bool ConfigureWorktreeContextMenu(ListBoxItem item)
    {
        if (item.Tag is not WorktreeNavigationEntry entry || item.ContextMenu is null || entry.Availability != WorktreeAvailability.Available) return false;
        var delete = item.ContextMenu.Items.OfType<MenuItem>().FirstOrDefault(menu => string.Equals(menu.Header?.ToString(), "Delete worktree", StringComparison.Ordinal));
        if (delete is not null)
        {
            delete.Visibility = entry.IsPrimary ? Visibility.Collapsed : Visibility.Visible;
            delete.IsEnabled = !entry.IsPrimary;
        }
        return true;
    }

    private static WorktreeNavigationEntry? ContextEntry(object sender)
    {
        if (sender is not MenuItem menu || menu.Parent is not ContextMenu context || context.PlacementTarget is not ListBoxItem { Tag: WorktreeNavigationEntry entry }) return null;
        return entry;
    }

    private async void CreateWorktreeFromMain_Click(object sender, RoutedEventArgs e)
    {
        var baseBranch = project?.MainBranch ?? ContextEntry(sender)?.Branch;
        if (!string.IsNullOrWhiteSpace(baseBranch)) await CreateNewWorktreeAsync(baseBranch);
    }

    private async void CreateWorktreeFromSelectedBranch_Click(object sender, RoutedEventArgs e)
    {
        var baseBranch = ContextEntry(sender)?.Branch;
        if (!string.IsNullOrWhiteSpace(baseBranch)) await CreateNewWorktreeAsync(baseBranch);
    }

    private async void CreateWorktreeFromExistingBranch_Click(object sender, RoutedEventArgs e)
    {
        if (project is null) return;
        try
        {
            IReadOnlyList<GitBranchReference> branches = await worktreeDiscovery.ListBranchesAsync(project.ProjectFolder);
            GitBranchReference selected;
            while (true)
            {
                var picker = new ExistingWorktreeBranchDialog(branches) { Owner = this };
                if (picker.ShowDialog() == true) { selected = picker.SelectedBranch; break; }
                if (!picker.RefreshRequested) return;
                branches = await worktreeDiscovery.RefreshRemoteBranchesAsync(project.ProjectFolder);
            }
            var sourceRef = selected.Name;
            var localBranch = selected.IsRemote && selected.Name.Contains('/', StringComparison.Ordinal)
                ? selected.Name[(selected.Name.IndexOf('/') + 1)..]
                : selected.Name;
            if (selected.IsRemote && branches.Any(branch => !branch.IsRemote && string.Equals(branch.Name, localBranch, StringComparison.Ordinal)))
            {
                RefreshStatusText.Text = $"Local branch '{localBranch}' already exists. Select that local branch or choose a different remote branch.";
                return;
            }
            var defaultName = localBranch.Replace('/', '-');
            var root = WorktreeActionRoot(project.ProjectFolder);
            var dialog = new WorktreeCreationDialog(selected.Name, defaultName, WorktreeActionNaming.SuggestPath(defaultName, root), branchEditable: false, latestRemoteAvailable: false, validateAsync: ValidateExistingWorktreeAsync, suggestedBranch: localBranch) { Owner = this };
            if (dialog.ShowDialog() != true) return;
            await RunWorktreeActionAsync("Creating worktree…", async cancellationToken =>
            {
                var entries = await worktreeDiscovery.CreateExistingWorktreeAsync(project.ProjectFolder, localBranch, sourceRef, dialog.WorktreePath, cancellationToken);
                await CompleteWorktreeCreationAsync(entries, localBranch, dialog);
            });
        }
        catch (Exception exception) { RefreshStatusText.Text = $"Could not create worktree: {exception.Message}"; }
    }

    private async Task CreateNewWorktreeAsync(string baseBranch)
    {
        if (project is null) return;
        try
        {
            var root = WorktreeActionRoot(project.ProjectFolder);
            var latestRemoteAvailable = await worktreeDiscovery.HasUsableRemoteAsync(project.ProjectFolder, baseBranch);
            var dialog = new WorktreeCreationDialog(baseBranch, "new-worktree", WorktreeActionNaming.SuggestPath("new-worktree", root), latestRemoteAvailable: latestRemoteAvailable, validateAsync: ValidateNewWorktreeAsync) { Owner = this };
            if (dialog.ShowDialog() != true) return;
            await RunWorktreeActionAsync("Creating worktree…", async cancellationToken =>
            {
                var entries = await worktreeDiscovery.CreateWorktreeAsync(project.ProjectFolder, baseBranch, dialog.BranchName, dialog.WorktreePath, dialog.FetchLatest, cancellationToken);
                await CompleteWorktreeCreationAsync(entries, dialog.BranchName, dialog);
            });
        }
        catch (Exception exception) { RefreshStatusText.Text = $"Could not create worktree: {exception.Message}"; }
    }

    private async Task RunWorktreeActionAsync(string progress, Func<CancellationToken, Task> action)
    {
        if (worktreeActionCancellation is not null || workspaceMutationGate.IsEntered) return;
        worktreeActionCancellation = new CancellationTokenSource();
        CancelRefreshButton.Visibility = Visibility.Visible;
        SetWorktreeInteractionEnabled(false);
        RefreshWorktreesButton.IsEnabled = false;
        RefreshStatusText.Text = progress;
        try { await action(worktreeActionCancellation.Token); }
        catch (OperationCanceledException)
        {
            try
            {
                var anchor = worktreeActionRepositoryPath ?? worktreeState?.Entries.FirstOrDefault(entry => entry.IsPrimary)?.Path ?? project?.ProjectFolder;
                if (!string.IsNullOrWhiteSpace(anchor)) ReconcileWorktrees(await worktreeDiscovery.DiscoverEntriesAsync(anchor));
                RefreshStatusText.Text = "Worktree action cancelled.";
            }
            catch (Exception exception) { RefreshStatusText.Text = $"Worktree action cancelled; reconciliation failed: {exception.Message}"; }
        }
        finally
        {
            worktreeActionCancellation.Dispose();
            worktreeActionCancellation = null;
            worktreeActionRepositoryPath = null;
            SetWorktreeInteractionEnabled(true);
            RefreshWorktreesButton.IsEnabled = true;
            CancelRefreshButton.Visibility = Visibility.Collapsed;
        }
    }

    private void SetWorktreeInteractionEnabled(bool enabled)
    {
        WorktreeList.IsHitTestVisible = enabled;
        WorktreeList.Focusable = enabled;
        if (!enabled)
        {
            foreach (var item in WorktreeList.Items.OfType<ListBoxItem>()) item.ContextMenu?.SetCurrentValue(ContextMenu.IsOpenProperty, false);
            CancelRefreshButton.Focus();
        }
    }

    private Task<string?> ValidateNewWorktreeAsync(string branch, string path, CancellationToken cancellationToken) =>
        project is null ? Task.FromResult<string?>("No workspace is active.") : worktreeDiscovery.ValidateNewWorktreeAsync(project.ProjectFolder, branch, path, cancellationToken: cancellationToken);

    private Task<string?> ValidateExistingWorktreeAsync(string branch, string path, CancellationToken cancellationToken) =>
        project is null ? Task.FromResult<string?>("No workspace is active.") : worktreeDiscovery.ValidateNewWorktreeAsync(project.ProjectFolder, branch, path, allowExistingLocalBranch: true, cancellationToken: cancellationToken);

    private async Task CompleteWorktreeCreationAsync(IReadOnlyList<GitWorktreeEntry> entries, string branch, WorktreeCreationDialog dialog)
    {
        var created = entries.SingleOrDefault(entry => string.Equals(entry.Branch, branch, StringComparison.Ordinal));
        if (created is null) throw new InvalidOperationException($"Git did not report the created worktree for branch '{branch}'.");
        var workspaceFileCreated = false;
        string? workspaceFileError = null;
        if (dialog.CreateVsCodeWorkspace)
        {
            try { await CreateVsCodeWorkspaceAsync(created.Path); workspaceFileCreated = true; }
            catch (Exception exception) { workspaceFileError = exception.Message; }
        }
        ReconcileWorktrees(entries);
        SelectWorktree(created.Path, branch);
        if (workspaceFileError is not null)
            RefreshStatusText.Text = $"Worktree created, but its VS Code workspace file could not be created: {workspaceFileError}";
        else RefreshStatusText.Text = string.Empty;
        if (!dialog.OpenInVsCode) return;
        try
        {
            var target = workspaceFileCreated ? Path.Combine(created.Path, $"{Path.GetFileName(created.Path)}.code-workspace") : created.Path;
            OpenInVsCode(target);
        }
        catch (Exception exception) { RefreshStatusText.Text = $"Worktree created, but VS Code could not be opened: {exception.Message}"; }
    }

    private async Task CreateVsCodeWorkspaceAsync(string worktreePath)
    {
        var file = Path.Combine(worktreePath, $"{Path.GetFileName(worktreePath)}.code-workspace");
        var json = JsonSerializer.Serialize(new { folders = new[] { new { path = "." } }, settings = new { } }, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(file, json);
    }

    private void SelectWorktree(string path, string branch)
    {
        if (project is null) return;
        CloseReviewDiff(restoreFocus: false);
        project = new ProjectContext(project.WorkspaceName, path, project.MainBranch);
        PersistSelectedWorktree(path);
        Title = project.WindowTitle;
        WorktreePathText.Text = path;
        WorktreePathText.ToolTip = path;
        CreateTerminalWorkspace();
        SyncReviewSidebar();
        PopulateWorktrees();
        FocusWorktreeListItem(path);
        _ = UpdateWorktreeReferencesAsync();
    }

    private void FocusWorktreeListItem(string path)
    {
        WorktreeList.Items.OfType<ListBoxItem>().FirstOrDefault(item => item.Tag is WorktreeNavigationEntry entry && WorktreePath.Comparer.Equals(entry.Path, path))?.Focus();
    }

    private static string WorktreeActionRoot(string worktreePath)
    {
        var parent = Directory.GetParent(worktreePath)?.FullName ?? worktreePath;
        return Path.Combine(parent, "wt");
    }

    private void OpenWorktreeInCode_Click(object sender, RoutedEventArgs e)
    {
        var entry = ContextEntry(sender);
        if (entry is null) return;
        try { OpenInVsCode(entry.Path); }
        catch (Exception exception) { RefreshStatusText.Text = $"Could not open worktree in VS Code: {exception.Message}"; }
    }

    private void OpenInVsCode(string target) => VisualStudioCodeLauncher.Open(visualStudioCodePreference.Resolve(), target);

    private void RevealWorktree_Click(object sender, RoutedEventArgs e)
    {
        var entry = ContextEntry(sender);
        if (entry is null) return;
        try
        {
            var info = new ProcessStartInfo("explorer.exe") { UseShellExecute = true };
            info.ArgumentList.Add(entry.Path);
            _ = Process.Start(info) ?? throw new InvalidOperationException("Explorer could not be started.");
        }
        catch (Exception exception) { RefreshStatusText.Text = $"Could not reveal worktree in Explorer: {exception.Message}"; }
    }

    private enum RetainedCleanupState { Removed, Retained, Registered, Cancelled }

    private void ShowWorktreeRecovery(string path, string message, WorktreeNavigationEntry? blockedEntry = null, string? repositoryPath = null)
    {
        retainedWorktreePath = path;
        retainedWorktreeRepositoryPath = repositoryPath ?? project?.ProjectFolder;
        blockedWorktreeEntry = blockedEntry;
        RefreshStatusText.Text = message;
        RetryCleanupButton.Visibility = Visibility.Visible;
        OpenRetainedFolderButton.Visibility = Visibility.Visible;
        RetryCleanupButton.Focus();
    }

    private void ClearWorktreeRecovery()
    {
        retainedWorktreePath = null;
        retainedWorktreeRepositoryPath = null;
        blockedWorktreeEntry = null;
        RetryCleanupButton.Visibility = Visibility.Collapsed;
        OpenRetainedFolderButton.Visibility = Visibility.Collapsed;
    }

    private async void RetryRetainedWorktreeCleanup_Click(object sender, RoutedEventArgs e)
    {
        if (project is null) return;
        if (blockedWorktreeEntry is { } blocked) { await DeleteWorktreeAsync(blocked); return; }
        if (string.IsNullOrWhiteSpace(retainedWorktreePath)) return;
        var path = retainedWorktreePath;
        await RunWorktreeActionAsync("Retrying cleanup…", async cancellationToken =>
        {
            var result = await RetryRetainedWorktreeCleanup(path, retainedWorktreeRepositoryPath!, requireNonEmptyConfirmation: true, cancellationToken);
            if (result == RetainedCleanupState.Removed)
            {
                ClearWorktreeRecovery();
                RefreshStatusText.Text = "Retained worktree folder removed.";
            }
            else if (result == RetainedCleanupState.Registered)
                ShowWorktreeRecovery(path, $"Cleanup stopped because a worktree is registered at {path}.", repositoryPath: retainedWorktreeRepositoryPath);
            else if (result == RetainedCleanupState.Retained)
                ShowWorktreeRecovery(path, $"Could not remove retained folder {path}. Close applications using it, then retry.");
            else if (result == RetainedCleanupState.Cancelled)
                ShowWorktreeRecovery(path, $"Cleanup cancelled; local folder remains at {path}.");
        });
    }

    private async Task<RetainedCleanupState> RetryRetainedWorktreeCleanup(string path, string repositoryPath, bool requireNonEmptyConfirmation, CancellationToken cancellationToken)
    {
        if (requireNonEmptyConfirmation)
        {
            try
            {
                if (Directory.EnumerateFileSystemEntries(path).Any() &&
                    MessageBox.Show(this, $"The retained folder is not empty:\n{path}\n\nDelete its remaining contents?", "Delete retained folder contents", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                    return RetainedCleanupState.Cancelled;
            }
            catch (DirectoryNotFoundException) { return RetainedCleanupState.Removed; }
            catch (UnauthorizedAccessException) { return RetainedCleanupState.Retained; }
            catch (IOException) { return RetainedCleanupState.Retained; }
        }

        for (var attempt = 1; attempt <= 3; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entries = await worktreeDiscovery.DiscoverEntriesAsync(repositoryPath, cancellationToken: cancellationToken);
            if (entries.Any(entry => WorktreePath.Comparer.Equals(entry.Path, path))) return RetainedCleanupState.Registered;
            try
            {
                Directory.Delete(path, recursive: true);
                return RetainedCleanupState.Removed;
            }
            catch (DirectoryNotFoundException) { return RetainedCleanupState.Removed; }
            catch (UnauthorizedAccessException) { }
            catch (IOException) { }
            if (attempt < 3) await Task.Delay(TimeSpan.FromSeconds(attempt), cancellationToken);
        }
        return RetainedCleanupState.Retained;
    }

    private void OpenRetainedFolder_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(retainedWorktreePath)) return;
        try { _ = Process.Start(new ProcessStartInfo("explorer.exe", retainedWorktreePath) { UseShellExecute = true }) ?? throw new InvalidOperationException("Explorer could not be started."); }
        catch (Exception exception) { RefreshStatusText.Text = $"Could not open retained folder: {exception.Message}"; }
    }

    private async void CloseWorkspace_Click(object sender, RoutedEventArgs e)
    {
        if (ContextEntry(sender) is { } entry) await CloseWorkspaceAsync(entry);
    }

    private async Task CloseWorkspaceAsync(WorktreeNavigationEntry entry)
    {
        var path = WorktreePath.Normalize(entry.Path);
        if (!closingWorkspacePaths.Add(path)) return;
        try
        {
            var pair = terminalRegistry?.Pairs.FirstOrDefault(item => WorktreePath.Comparer.Equals(item.Path, path));
            var activeTerminals = pair?.ActiveTerminalCount ?? 0;
            var dialog = new CloseWorkspaceDialog(entry, activeTerminals) { Owner = this };
            if (dialog.ShowDialog() != true) return;

            if (worktreeActionCancellation is not null || discoveryCancellation is not null || workspaceOpenCancellation is not null || closeInProgress || !workspaceMutationGate.TryEnter())
            {
                RefreshStatusText.Text = "Workspace close is unavailable while another workspace operation is running.";
                return;
            }

            try
            {
                var removed = pair is null || await terminalRegistry!.CloseAndRemoveAsync(path, pair);
            if (!removed)
            {
                RefreshStatusText.Text = $"Could not close workspace {entry.FolderName}; its terminal workspace changed while closing.";
                return;
            }

            if (pair is not null) UnobserveTerminalPair(pair);
            worktreeState?.MarkTerminalPairRemoved(path);
            if (WorktreePath.Comparer.Equals(project?.ProjectFolder, path))
            {
                CloseReviewDiff(restoreFocus: false);
                MainTerminalRegion.Content = null;
                BottomTerminalRegion.Content = null;
                openingFocusTarget = null;
                piTerminal = null;
                commandsTerminal = null;
                terminalLayout = null;
                ClosedWorkspaceMessage.Text = $"Terminals for {entry.FolderName} were closed. The Git worktree, branch, and files remain.";
                ClosedWorkspaceSurface.Visibility = Visibility.Visible;
                OpenClosedWorkspaceButton.Focus();
            }
                RefreshStatusText.Text = $"Workspace closed: {entry.FolderName}.";
                UpdateSidebarIndicators();
            }
            finally { workspaceMutationGate.Exit(); }
        }
        catch (Exception exception)
        {
            RefreshStatusText.Text = $"Could not close workspace {entry.FolderName}: {exception.Message}";
        }
        finally
        {
            closingWorkspacePaths.Remove(path);
        }
    }

    private void OpenClosedWorkspaceButton_Click(object sender, RoutedEventArgs e)
    {
        if (project is null || piTerminal is not null || commandsTerminal is not null) return;
        CreateTerminalWorkspace();
        UpdateSidebarIndicators();
    }

    private async void DeleteWorktree_Click(object sender, RoutedEventArgs e)
    {
        if (ContextEntry(sender) is { } entry) await DeleteWorktreeAsync(entry);
    }

    private async Task DeleteWorktreeAsync(WorktreeNavigationEntry entry)
    {
        if (entry.IsPrimary || project is null) return;
        var dialog = new WorktreeDeletionDialog(entry, terminalRegistry?.GetActiveTerminalCount(entry.Path) ?? 0) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        var activeTerminals = terminalRegistry?.GetActiveTerminalCount(entry.Path) ?? 0;
        var hasTerminalPair = terminalRegistry?.Pairs.Any(pair => WorktreePath.Comparer.Equals(pair.Path, entry.Path)) is true;
        var repositoryPath = worktreeState?.Entries.FirstOrDefault(item => item.IsPrimary)?.Path ?? project.ProjectFolder;
        if (activeTerminals != 0 && exitConfirmation.Confirm(this, activeTerminals) == TerminalExitDecision.Cancel) return;
        ClearWorktreeRecovery();
        worktreeActionRepositoryPath = repositoryPath;
        try
        {
            await RunWorktreeActionAsync("Removing worktree…", async cancellationToken =>
            {
                // Let Git perform the authoritative dirty-state check. A status probe against a
                // locked/removed worktree can itself time out and must not prevent removal recovery.
                if (activeTerminals != 0) await terminalRegistry!.CloseAndRemoveAsync(entry.Path);
                var outcome = await worktreeDiscovery.RemoveWorktreeWithOutcomeAsync(repositoryPath, entry.Path, force: false, cancellationToken);
                if (outcome.State == GitWorktreeRemovalState.Blocked &&
                    (outcome.Diagnostic?.Contains("modified or untracked", StringComparison.OrdinalIgnoreCase) is true) && ConfirmForceRemoval(entry, outcome.Diagnostic))
                    outcome = await worktreeDiscovery.RemoveWorktreeWithOutcomeAsync(repositoryPath, entry.Path, force: true, cancellationToken);

                if (outcome.State is GitWorktreeRemovalState.Blocked or GitWorktreeRemovalState.ReconciliationUnavailable)
                {
                    if (outcome.Attempt == GitWorktreeRemovalAttempt.Cancelled) throw new OperationCanceledException(cancellationToken);
                    throw new WorktreeRemovalBlockedException(outcome.Diagnostic ?? "Git reconciliation could not confirm removal.");
                }

                var retained = outcome.State == GitWorktreeRemovalState.RemovedWithRetainedPath;
                var primaryPath = outcome.Entries.First(entry => entry.IsPrimary).Path;
                var cleanup = RetainedCleanupState.Removed;
                if (retained && outcome.Attempt != GitWorktreeRemovalAttempt.Cancelled)
                    cleanup = await RetryRetainedWorktreeCleanup(outcome.Path, primaryPath, requireNonEmptyConfirmation: false, cancellationToken);
                if (cleanup == RetainedCleanupState.Registered)
                {
                    if (hasTerminalPair && activeTerminals == 0) await terminalRegistry!.CloseAndRemoveAsync(entry.Path);
                    var current = await worktreeDiscovery.DiscoverEntriesAsync(primaryPath, cancellationToken: cancellationToken);
                    ReconcileWorktrees(current);
                    var safe = current.FirstOrDefault(item => string.Equals(item.Branch, project.MainBranch, StringComparison.Ordinal) && !WorktreePath.Comparer.Equals(item.Path, outcome.Path))
                        ?? current.First(item => item.IsPrimary);
                    SelectWorktree(safe.Path, safe.Branch!);
                    ShowWorktreeRecovery(outcome.Path, $"Cleanup stopped because a worktree is registered at {outcome.Path}.", repositoryPath: primaryPath);
                    return;
                }
                retained = retained && cleanup != RetainedCleanupState.Removed;
                if (retained) ShowWorktreeRecovery(outcome.Path, $"Worktree removed; local folder remains at {outcome.Path}.", repositoryPath: primaryPath);

                if (hasTerminalPair && activeTerminals == 0) await terminalRegistry!.CloseAndRemoveAsync(entry.Path);
                await RemoveWorktreeReferencesAsync(entry.Path);
                ReconcileWorktrees(outcome.Entries, confirmedRemoval: true);
                SelectRemainingWorktree(outcome.Entries);
                if (outcome.Attempt == GitWorktreeRemovalAttempt.Cancelled)
                {
                    if (!retained) RefreshStatusText.Text = "Worktree removal was cancelled after Git removed its registration.";
                    return;
                }
                if (!dialog.DeleteLocalBranch || string.IsNullOrWhiteSpace(entry.Branch))
                {
                    if (!retained) RefreshStatusText.Text = "Worktree removed.";
                    return;
                }
                try { await worktreeDiscovery.DeleteLocalBranchAsync(repositoryPath, entry.Branch, force: false, cancellationToken); RefreshStatusText.Text = retained ? $"Worktree removed; local folder remains at {outcome.Path}. Local branch removed." : "Worktree and local branch removed."; }
                catch (InvalidOperationException exception) when (ConfirmForceBranchDeletion(entry, exception.Message))
                {
                    await worktreeDiscovery.DeleteLocalBranchAsync(repositoryPath, entry.Branch, force: true, cancellationToken);
                    RefreshStatusText.Text = retained ? $"Worktree removed; local folder remains at {outcome.Path}. Local branch removed." : "Worktree and local branch removed.";
                }
                catch (Exception exception) { RefreshStatusText.Text = retained ? $"Worktree removed; local folder remains at {outcome.Path}. Local branch was retained: {exception.Message}" : $"Worktree removed, but local branch was retained: {exception.Message}"; }
            });
        }
        catch (WorktreeRemovalBlockedException exception)
        {
            ShowWorktreeRecovery(entry.Path, $"Could not remove worktree at {entry.Path}: {exception.Message}", entry);
        }
        catch (Exception exception) { RefreshStatusText.Text = $"Could not remove worktree: {exception.Message}"; }
    }

    private sealed class WorktreeRemovalBlockedException(string message) : Exception(message);

    private bool ConfirmForceRemoval(WorktreeNavigationEntry entry, string error) =>
        MessageBox.Show(this, $"Git could not safely remove '{entry.Branch}'.\n\n{error}\n\nForce delete this worktree may permanently lose uncommitted and untracked files.", "Force delete this worktree", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;

    private bool ConfirmForceBranchDeletion(WorktreeNavigationEntry entry, string error) =>
        MessageBox.Show(this, $"The worktree was removed, but local branch '{entry.Branch}' is unmerged.\n\n{error}\n\nForce deletion permanently removes that local branch.", "Force delete local branch", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;

    private void SelectRemainingWorktree(IReadOnlyList<GitWorktreeEntry> entries)
    {
        if (project is null) return;
        var selected = entries.FirstOrDefault(item => string.Equals(item.Branch, project.MainBranch, StringComparison.Ordinal)) ?? entries.FirstOrDefault(item => item.Branch is not null);
        if (selected?.Branch is not null) SelectWorktree(selected.Path, selected.Branch);
    }

    private async void CloseOrphanTerminals_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: WorktreeNavigationEntry entry } || terminalRegistry is null) return;
        var activeCount = terminalRegistry.GetActiveTerminalCount(entry.Path);
        if (activeCount != 0 && exitConfirmation.Confirm(this, activeCount) == TerminalExitDecision.Cancel) return;
        try
        {
            await terminalRegistry.CloseAndRemoveAsync(entry.Path);
            worktreeState?.RemoveOrphan(entry.Path);
            CreateTerminalWorkspace();
            SyncReviewSidebar();
            PopulateWorktrees();
            FocusWorktreeListItem(project?.ProjectFolder ?? string.Empty);
        }
        catch (Exception exception) { RefreshStatusText.Text = $"Could not close orphaned terminals: {exception.Message}"; }
    }

    private void WorktreeList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (applyingWorktreeSelection || worktreeActionCancellation is not null || WorktreeList.SelectedItem is not ListBoxItem { Tag: WorktreeNavigationEntry entry }) return;
        var availability = GitWorktreeDiscovery.GetPathAvailability(entry.Path);
        if (entry.Availability != WorktreeAvailability.Available || availability != WorktreePathAvailability.Present)
        {
            if (entry.MissingRefreshes >= 2 && terminalRegistry?.Pairs.FirstOrDefault(pair => WorktreePath.Comparer.Equals(pair.Path, entry.Path)) is { } orphan)
            {
                CloseReviewDiff(restoreFocus: false);
                reviewSidebar?.Suspend();
                ReviewSidebarRegion.IsEnabled = false;
                orphan.Attach(MainTerminalRegion, BottomTerminalRegion);
                piTerminal = orphan.First;
                commandsTerminal = orphan.Second;
                terminalLayout = orphan.Layout;
                RefreshStatusText.Text = "Orphaned terminals are attached; worktree-scoped Git actions are unavailable.";
                return;
            }
            if (availability == WorktreePathAvailability.Missing)
            {
                applyingWorktreeSelection = true;
                WorktreeList.SelectedItem = WorktreeList.Items.OfType<ListBoxItem>().FirstOrDefault(item => item.Tag is WorktreeNavigationEntry current && WorktreePath.Comparer.Equals(current.Path, project?.ProjectFolder));
                applyingWorktreeSelection = false;
                FocusWorktreeListItem(project?.ProjectFolder ?? string.Empty);
                RefreshStatusText.Text = $"Worktree path is missing; reconciling {entry.Path}.";
                _ = RefreshWorktreesAsync();
                return;
            }
            RefreshStatusText.Text = $"Cannot activate worktree because its path is unavailable: {entry.Path}.";
            return;
        }
        CloseReviewDiff(restoreFocus: false);
        project = new ProjectContext(project!.WorkspaceName, entry.Path, project.MainBranch);
        PersistSelectedWorktree(entry.Path);
        Title = project.WindowTitle; WorktreePathText.Text = entry.Path; WorktreePathText.ToolTip = entry.Path;
        CreateTerminalWorkspace();
        SyncReviewSidebar();
        UpdateSidebarIndicators();
        _ = UpdateWorktreeReferencesAsync();
    }

    private bool CanManageReferences(string workspace, string worktree)
    {
        if (ownerClosing || closeInProgress || !WorktreePath.Comparer.Equals(activeWorkspacePath, workspace)) return false;
        var selected = WorktreePath.Comparer.Equals(project?.ProjectFolder, worktree);
        if (selected && ClosedWorkspaceSurface.Visibility == Visibility.Visible) return false;
        return worktreeState?.Entries.Any(entry => WorktreePath.Comparer.Equals(entry.Path, worktree) &&
            entry.Availability == WorktreeAvailability.Available) ?? selected;
    }

    private sealed record ReferenceTarget(string Workspace, string Worktree)
    {
        internal bool Matches(ReferenceTarget? other) => other is not null &&
            WorktreePath.Comparer.Equals(Workspace, other.Workspace) && WorktreePath.Comparer.Equals(Worktree, other.Worktree);
    }

    private ReferenceTarget? SelectedReferenceTarget() =>
        activeWorkspacePath is { } workspace && project?.ProjectFolder is { } worktree ? new(workspace, worktree) : null;

    private async Task UpdateWorktreeReferencesAsync()
    {
        if (ownerClosing || readingReferences || ClosedWorkspaceSurface.Visibility == Visibility.Visible ||
            SelectedReferenceTarget() is not { } target) return;
        readingReferences = true;
        var revision = referenceRevision;
        try
        {
            var references = await ReadReferenceItemsAsync(target);
            if (!IsDisplayed()) return;
            referenceSnapshotTarget = target;
            referenceSnapshot = references;
            UpdateReferenceButtons(references);
            if (ReferencesStatus.Text == "Could not load references.") WorktreeReferenceMenu.Report(ReferencesStatus, string.Empty);
        }
        catch (Exception error) when (IsReferenceError(error))
        {
            if (!IsDisplayed()) return;
            referenceSnapshotTarget = null;
            referenceSnapshot = [];
            UpdateReferenceButtons(referenceSnapshot);
            WorktreeReferenceMenu.Report(ReferencesStatus, "Could not load references.");
        }
        finally { readingReferences = false; }

        bool IsDisplayed() => !ownerClosing && revision == referenceRevision &&
            ClosedWorkspaceSurface.Visibility != Visibility.Visible && target.Matches(SelectedReferenceTarget());
    }

    private async Task<IReadOnlyList<ReferencePresentationItem>> ReadReferenceItemsAsync(ReferenceTarget target)
    {
        var references = await worktreeReferences.ReadCollectionAsync(target.Workspace, target.Worktree);
        return await Task.Run(() => ReferenceCollectionPresentation.Create(references, File.Exists));
    }

    private void UpdateReferenceButtons(IReadOnlyList<ReferencePresentationItem> references)
    {
        var markdown = references.Count(item => item.MarkdownPath is not null);
        var issues = references.Count - markdown;
        SetButton(MarkdownReferenceButton, "▣", "Markdown", markdown,
            references.FirstOrDefault(item => item.MarkdownPath is not null)?.MarkdownPath is { } path
                ? WorktreeReferenceDisplay.MarkdownFileName(path, 24) : null);
        SetButton(IssueReferenceButton, "⌁", "GitHub issue", issues,
            references.FirstOrDefault(item => item.Issue is not null)?.Issue?.DisplayName);

        static void SetButton(Button button, string icon, string label, int count, string? first)
        {
            var display = count switch { 1 => first ?? label, > 1 => $"{label} ({count})", _ => label };
            if (display.Length > 27) display = display[..26] + "…";
            var text = $"{icon}  {display} ▾";
            if (!Equals(button.Content, text)) button.Content = text;
            var name = $"{label} references, {count} attached";
            if (AutomationProperties.GetName(button) != name) AutomationProperties.SetName(button, name);
        }
    }

    private async Task RemoveWorktreeReferencesAsync(string worktreePath)
    {
        if (activeWorkspacePath is not { } workspacePath) return;
        try { await worktreeReferences.RemoveWorktreeAsync(workspacePath, worktreePath); }
        catch (Exception exception) { RefreshStatusText.Text = $"Worktree was removed, but its references could not be removed: {exception.Message}"; }
    }

    private void ReferenceActions_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { ContextMenu: { } menu } button) return;
        menu.PlacementTarget = button;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private async void ReferenceMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (sender is ContextMenu menu)
            await PopulateReferenceMenuAsync(menu, SelectedReferenceTarget(), () => menu.IsOpen);
    }

    private async void WorktreeReferenceSubmenu_Opened(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem menu || !ReferenceEquals(e.OriginalSource, menu)) return;
        var target = ContextEntry(menu)?.Path is { } path && activeWorkspacePath is { } workspace
            ? new ReferenceTarget(workspace, path) : null;
        await PopulateReferenceMenuAsync(menu, target, () => menu.IsSubmenuOpen);
    }

    private async Task PopulateReferenceMenuAsync(ItemsControl menu, ReferenceTarget? target, Func<bool> isOpen)
    {
        var markdown = menu.Tag as string == "markdown";
        if (target is null || !CanManageReferences(target.Workspace, target.Worktree))
        {
            SetMessage("Worktree unavailable");
            return;
        }

        if (target.Matches(referenceSnapshotTarget))
        {
            Populate(referenceSnapshot);
            return;
        }

        var loading = SetMessage("Loading references…");
        try
        {
            var items = await ReadReferenceItemsAsync(target);
            if (IsCurrent()) Populate(items);
        }
        catch (Exception error) when (IsReferenceError(error))
        {
            if (IsCurrent()) SetMessage("Could not load references");
        }

        bool IsCurrent() => isOpen() && menu.Items.Contains(loading) && CanManageReferences(target.Workspace, target.Worktree);
        MenuItem SetMessage(string message)
        {
            var item = new MenuItem { Header = message, IsEnabled = false };
            menu.Items.Clear();
            menu.Items.Add(item);
            return item;
        }

        void Populate(IReadOnlyList<ReferencePresentationItem> items) =>
            WorktreeReferenceMenu.Populate(menu, markdown, items,
                () => RunReferenceActionAsync(target, () => AddReferenceAsync(target, markdown)),
                item => RunReferenceActionAsync(target, () => OpenReferenceAsync(target, item)),
                item => RunReferenceActionAsync(target, () => DetachReferenceAsync(target, item)));
    }

    private void RequireReferenceTarget(ReferenceTarget target)
    {
        if (!CanManageReferences(target.Workspace, target.Worktree))
            throw new InvalidOperationException("This worktree is no longer available.");
    }

    private async Task RunReferenceActionAsync(ReferenceTarget target, Func<Task> action)
    {
        try
        {
            RequireReferenceTarget(target);
            ReferencesStatus.ToolTip = null;
            WorktreeReferenceMenu.Report(ReferencesStatus, string.Empty);
            await action();
        }
        catch (Exception error) when (IsReferenceError(error))
        {
            if (!ownerClosing)
            {
                // Error feedback is explicit; routine successful opens and mutations stay quiet.
                WorktreeReferenceMenu.Report(ReferencesStatus, error.Message);
                ReferencesStatus.ToolTip = error.Message;
            }
        }
        if (target.Matches(SelectedReferenceTarget()))
        {
            ++referenceRevision;
            referenceSnapshotTarget = null;
            await UpdateWorktreeReferencesAsync();
        }
    }

    private async Task AddReferenceAsync(ReferenceTarget target, bool markdown)
    {
        if (markdown)
        {
            var picker = new OpenFileDialog
            {
                Filter = "Markdown files|*.md;*.markdown", CheckFileExists = true, InitialDirectory = target.Worktree, Multiselect = true,
            };
            if (picker.ShowDialog(this) != true) return;
            foreach (var path in picker.FileNames)
            {
                RequireReferenceTarget(target);
                await worktreeReferences.AddMarkdownAsync(target.Workspace, target.Worktree, path);
            }
        }
        else
        {
            var dialog = new GitHubIssueDialog { Owner = this };
            if (dialog.ShowDialog() != true || dialog.Issue is not { } issue) return;
            RequireReferenceTarget(target);
            await worktreeReferences.AddIssueAsync(target.Workspace, target.Worktree, issue);
        }
    }

    private async Task OpenReferenceAsync(ReferenceTarget target, ReferencePresentationItem item)
    {
        if (item.MarkdownPath is { } markdown)
        {
            if (!await Task.Run(() => File.Exists(markdown)))
                throw new FileNotFoundException("Markdown file unavailable. You can still detach it.");
            RequireReferenceTarget(target);
            OpenInVsCode(markdown);
        }
        else if (item.Issue is { } issue)
        {
            using var browser = Process.Start(new ProcessStartInfo(issue.Url) { UseShellExecute = true })
                ?? throw new InvalidOperationException("The default browser could not be started.");
        }
    }

    private async Task DetachReferenceAsync(ReferenceTarget target, ReferencePresentationItem item)
    {
        if (item.MarkdownPath is { } markdown)
            await worktreeReferences.RemoveMarkdownAsync(target.Workspace, target.Worktree, markdown);
        else if (item.Issue is { } issue)
            await worktreeReferences.RemoveIssueAsync(target.Workspace, target.Worktree, issue);
    }

    private static bool IsReferenceError(Exception error) =>
        error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or Win32Exception;

    private void ExitMenu_Click(object sender, RoutedEventArgs e) => Close();

    private void McpSetup_Click(object sender, RoutedEventArgs e)
    {
        if (Environment.ProcessPath is not { } executable) return;
        openingFocusTarget = null;
        _ = new WorktreeMcpSetupDialog(executable) { Owner = this }.ShowDialog();
    }

    private static string DescribeWorkspaceOpenFailure(Exception exception) => exception switch
    {
        FileNotFoundException => "The workspace file could not be found.",
        DirectoryNotFoundException => "A required workspace or project folder could not be found.",
        UnauthorizedAccessException => "gabCode does not have permission to read the workspace or project folder.",
        FormatException => exception.Message,
        _ when string.IsNullOrWhiteSpace(exception.Message) => "An unexpected error occurred while opening the workspace.",
        _ => exception.Message
    };

    private async void PersistSelectedWorktree(string path)
    {
        if (activeWorkspacePath is null) return;
        try { await selectionPreference.WriteAsync(activeWorkspacePath, path); }
        catch (Exception exception) { RefreshStatusText.Text = $"Could not remember the selected worktree: {exception.Message}"; }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel) return;
        ownerClosing = true;
        CancelDockDrag();
        foreach (var (id, window) in floatingPanels)
            PanelWindowGeometry.Capture(window, id == "navigation" ? dockLayout.Navigation : dockLayout.Review);
    }

    protected override void OnClosed(EventArgs e)
    {
        referenceRefresh.Stop();
        stashWindowLifetime.Cancel();
        stashWindowLifetime.Dispose();
        ownerClosing = true;
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= DockDisplaySettingsChanged;
        if (activeWorkspacePath is not null)
        {
            try { dockStore.Write(activeWorkspacePath, dockLayout); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { System.Diagnostics.Trace.TraceWarning("Could not save dock layout: {0}", error.Message); }
        }
        reviewSidebar?.Dispose();
        CloseReviewDiff(restoreFocus: false);
        base.OnClosed(e);
    }

    private void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (workspaceMutationGate.IsEntered)
        {
            e.Cancel = true;
            RefreshStatusText.Text = "Workspace close is in progress.";
            return;
        }
        if (allowClose || ActiveTerminalCount == 0)
        {
            CloseReviewDiff(restoreFocus: false);
            return;
        }
        e.Cancel = true;
        if (closeInProgress) return;

        var focusedElement = Keyboard.FocusedElement;
        var activeCount = ActiveTerminalCount;
        if (activeCount != 0 && exitConfirmation.Confirm(this, activeCount) == TerminalExitDecision.Cancel)
        {
            if (focusedElement is not null) _ = Dispatcher.BeginInvoke(() => Keyboard.Focus(focusedElement), DispatcherPriority.Input);
            return;
        }

        openingFocusTarget = null;
        closeInProgress = true;
        CloseReviewDiff(restoreFocus: false);
        IsEnabled = false;
        _ = CloseSessionsAndWindowAsync();
    }

    private async Task CloseSessionsAndWindowAsync()
    {
        try
        {
            await (terminalRegistry?.CloseAllAsync() ?? Task.CompletedTask);
            allowClose = true;
            Close();
        }
        catch (Exception)
        {
            closeInProgress = false;
            IsEnabled = true;
            _ = MessageBox.Show(this, "gabCode could not confirm that every terminal process stopped. The window will remain open so cleanup can be retried.", "Terminal cleanup failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
