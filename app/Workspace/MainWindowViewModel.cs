/**
 * @file MainWindowViewModel.cs
 * @author Xein
 * @date 18 Jun 2026
 * @brief The editor's main window: docks, menus, open tabs, layouts, play/save commands and game builds
 * @ingroup editor_workspace
 */

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dock.Model.Controls;
using Dock.Model.Mvvm.Controls;
using editor.Assets;
using editor.Assets.Types;
using editor.Components.Modals;
using editor.Editors;
using editor.Engine;
using editor.Ide;
using editor.Extensions;
using editor.Git;
using Lucide.Avalonia;
using Proto.Events;

namespace editor.Workspace;

/**
 * @brief View model behind MainWindowView, and the one place that knows about every open tab
 *
 * The window has two dock trees. The main one (DockFactory) holds the workspace tabs in the middle and
 * the side tools: Hierarchy, Inspector, Signals, History, Locks, the data and schema editors, and side
 * extension tools. The second one is the "toast zone" (ToastZoneFactory), a drawer that slides up from the
 * bottom with the asset browser, logs and bottom extension tools.
 *
 * It keeps the set of open WorkspaceViewModel tabs and makes sure the engine always knows which one is
 * active: SyncActiveWorkspace() sends SetActiveWorkspace with the tab's EffectiveHandle, and the engine
 * answers with the hierarchy and inspector for it. It also owns the menus: File (new/open/save nodes),
 * Layout (named layouts), Game (play, reload extensions, builds), Git, and the panel visibility toggles.
 *
 * #Current is set in the constructor so workspaces and extensions can reach the main window.
 * @mainthread
 * @see @ref editor_workspace
 * @ingroup editor_workspace
 */
public partial class MainWindowViewModel : ViewModelBase, IDisposable, IIdeCommands {
	private readonly AutosaveService m_autosave;

	public static MainWindowViewModel? Current { get; private set; }

	private readonly LayoutFile m_defaultLayout;
	private readonly DockFactory m_dockFactory;
	private readonly ToastEngine m_toast;
	private readonly IdeService? m_ide;
	private readonly DispatcherTimer m_debuggerPoll = new() { Interval = TimeSpan.FromMilliseconds(250) };
	[ObservableProperty] private bool m_debuggerAttached;
	private readonly ToastZoneFactory m_toastZoneFactory;
	private ProjectSettingsWindow? m_projectSettingsWindow;
	private CommitWindow? m_commitWindow;
	private LockArtworkWindow? m_lockArtworkWindow;
	private bool m_gitBusy;
	private bool m_ideBusy;

	private readonly Dictionary<ulong, WorkspaceViewModel> m_workspaces = [];
	[ObservableProperty] private string m_activeLayoutName = LayoutStore.DefaultName;
	private ulong m_activeWorkspaceHandle;
	private bool m_applyingLayout;
	[ObservableProperty] private bool m_genericEditorVisible;

	[ObservableProperty] private bool m_hierarchyVisible = true;
	[ObservableProperty] private bool m_historyVisible;
	[ObservableProperty] private bool m_locksVisible;
	[ObservableProperty] private bool m_inspectorVisible = true;
	[ObservableProperty] private bool m_signalsVisible = true;
	[ObservableProperty] private IRootDock m_mainLayout;
	[ObservableProperty] private bool m_schemaEditorVisible;
	[ObservableProperty] private bool m_logsVisible = true;

	[ObservableProperty] private bool m_toastZoneActive;
	[ObservableProperty] private double m_toastZoneHeight = 400;
	[ObservableProperty] private IRootDock m_toastZoneLayout;
	private bool m_toastZonePinned;

	/**
	 * @brief Builds both dock trees, captures them as the default layout and hooks dock and play events
	 * @param toast The running engine
	 */
	public MainWindowViewModel(ToastEngine toast) {
		Current = this;
		m_toast = toast;

		GitState = new GitViewModel(GitService.Start(ProjectContext.ProjectPath));
		GitState.PropertyChanged += (_, e) => {
			if (e.PropertyName != nameof(GitViewModel.IsAvailable)) return;
			LockArtworkCommand.NotifyCanExecuteChanged();
			OpenCommitCommand.NotifyCanExecuteChanged();
			PullCommand.NotifyCanExecuteChanged();
			PushCommand.NotifyCanExecuteChanged();
		};

		// both trees are built in code first; that first shape doubles as the "Default" layout
		m_dockFactory = new DockFactory();
		MainLayout = m_dockFactory.CreateLayout();
		m_dockFactory.InitLayout(MainLayout);

		m_toastZoneFactory = new ToastZoneFactory();
		ToastZoneLayout = m_toastZoneFactory.CreateLayout();
		m_toastZoneFactory.InitLayout(ToastZoneLayout);

		m_defaultLayout = new LayoutFile {
			Name = LayoutStore.DefaultName,
			Main = m_dockFactory.CaptureLayout(),
			Toast = m_toastZoneFactory.CaptureLayout(),
			ToastZoneHeight = 400
		};

		// closing a panel with its own X has to untick the Tools menu entry. We write the backing
		// fields directly so the On*VisibleChanged hooks don't try to toggle the panel a second time
		m_dockFactory.DockableClosed += (_, e) => {
			if (e.Dockable is WorkspaceViewModel ws) m_workspaces.Remove(ws.Handle);
			if (e.Dockable == m_dockFactory.Hierarchy) m_hierarchyVisible = false;
			if (e.Dockable == m_dockFactory.History) m_historyVisible = false;
			if (e.Dockable == m_dockFactory.Locks) m_locksVisible = false;
			if (e.Dockable == m_dockFactory.Inspector) m_inspectorVisible = false;
			if (e.Dockable == m_dockFactory.Signals) m_signalsVisible = false;
			if (e.Dockable == m_dockFactory.GenericEditorVm) m_genericEditorVisible = false;
			if (e.Dockable == m_dockFactory.SchemaEditorVm) m_schemaEditorVisible = false;

			OnPropertyChanged(nameof(HierarchyVisible));
			OnPropertyChanged(nameof(HistoryVisible));
			OnPropertyChanged(nameof(LocksVisible));
			OnPropertyChanged(nameof(InspectorVisible));
			OnPropertyChanged(nameof(SignalsVisible));
			OnPropertyChanged(nameof(GenericEditorVisible));
			OnPropertyChanged(nameof(SchemaEditorVisible));

			// last tab gone: tell the engine nothing is active so the panels empty out. Otherwise reset
			// the cached handle so the sync below always re-sends for whichever tab Dock activated
			if (m_workspaces.Count == 0) {
				m_activeWorkspaceHandle = 0;
				m_dockFactory.Hierarchy?.Clear();
				m_dockFactory.History?.Clear();
				Events.Send(new SetActiveWorkspace { Handle = 0 });
			} else {
				m_activeWorkspaceHandle = 0;
				SyncActiveWorkspace();
			}
		};

		m_toastZoneFactory.DockableClosed += (_, e) => {
			if (e.Dockable != m_toastZoneFactory.LogsVm) return;
			m_logsVisible = false;
			OnPropertyChanged(nameof(LogsVisible));
		};

		m_dockFactory.ActiveDockableChanged += (_, _) => {
			SyncActiveWorkspace();
			if (m_dockFactory.Signals?.IsActive == true) m_dockFactory.Signals.Refresh();
			PlayCommand.NotifyCanExecuteChanged();
			SimulateCommand.NotifyCanExecuteChanged();
			PlayInWindowCommand.NotifyCanExecuteChanged();
		};

		m_dockFactory.SchemaEditorVm!.SchemaSaved += OnSchemaSaved;

		EditorManager.OpenRequested += OnEditorOpenRequested;

		WorkspaceViewModel.PlayModeChanged += OnPlayModeChanged;

		m_debuggerPoll.Tick += (_, _) => PollDebugger();
		m_debuggerPoll.Start();
		m_ide = IdeService.Start(toast.ProjectPath, this);

		m_autosave = new AutosaveService(EnumerateAutosavables);
	}

	public WorkspaceViewModel? ActiveWorkspace => m_dockFactory.ActiveWorkspace;

	public HierarchyViewModel? Hierarchy => m_dockFactory.Hierarchy;
	public HistoryViewModel? History => m_dockFactory.History;

	public GitViewModel GitState { get; }

	public IReadOnlyList<string> LayoutNames => LayoutStore.EnumerateNames();

	public bool CanModifyActiveLayout => !LayoutStore.IsBuiltin(ActiveLayoutName);

	public void Dispose() {
		if (ReferenceEquals(Current, this)) Current = null;
		m_autosave.Stop();
		m_debuggerPoll.Stop();
		m_ide?.Dispose();
		m_projectSettingsWindow?.Close();
		m_projectSettingsWindow = null;
		m_commitWindow?.Close();
		m_commitWindow = null;
		m_lockArtworkWindow?.Close();
		m_lockArtworkWindow = null;
		EditorManager.OpenRequested -= OnEditorOpenRequested;
		WorkspaceViewModel.PlayModeChanged -= OnPlayModeChanged;
		if (m_dockFactory.SchemaEditorVm is { } schema) schema.SchemaSaved -= OnSchemaSaved;
		foreach (var workspace in m_workspaces.Values) workspace.Dispose();
		m_dockFactory.Hierarchy?.Dispose();
		m_dockFactory.Inspector?.Dispose();
		m_dockFactory.Signals?.Dispose();
		m_dockFactory.History?.Dispose();
		m_dockFactory.Locks?.Dispose();
		m_toastZoneFactory.AssetBrowserVm?.Dispose();
		GitState.Dispose();
		GitService.Current?.Dispose();
		GC.SuppressFinalize(this);
	}

	/**
	 * @brief Refreshes the data editor and regenerates the Lua schema stubs after a schema is saved
	 * @param path Path of the saved schema
	 */
	private void OnSchemaSaved(string path) {
		m_dockFactory.GenericEditorVm?.RefreshFromSchema(path);
		DataSchemaStubGenerator.Generate();
	}

	private void OnPlayModeChanged() {
		var active = m_dockFactory.ActiveWorkspace;
		m_activeWorkspaceHandle = active?.EffectiveHandle ?? 0;
		m_dockFactory.History?.SetWorkspace(active is { PlayHandle: 0 } ? active.History : null);

		SaveCurrentNodeCommand.NotifyCanExecuteChanged();
		SaveCurrentNodeAsCommand.NotifyCanExecuteChanged();
		SaveAllNodesCommand.NotifyCanExecuteChanged();
		PlayCommand.NotifyCanExecuteChanged();
		SimulateCommand.NotifyCanExecuteChanged();
		PlayInWindowCommand.NotifyCanExecuteChanged();
		NewNodeCommand.NotifyCanExecuteChanged();
		OpenNodeFileCommand.NotifyCanExecuteChanged();
		foreach (var workspace in m_workspaces.Values) workspace.RefreshCanActivateTab();
	}

	/**
	 * @brief Lists everything AutosaveService should consider: tabs, the data and schema editors, extension tools
	 * @return Lazily evaluated sequence; AutosaveService asks again on every pass
	 */
	private IEnumerable<IAutosavable> EnumerateAutosavables() {
		foreach (var ws in m_workspaces.Values) yield return ws;
		if (m_dockFactory.GenericEditorVm is { } generic) yield return generic;
		if (m_dockFactory.SchemaEditorVm is { } schema) yield return schema;
		foreach (var extension in EditorExtensionManager.Instance.ToastTools)
			if (extension.Autosavable is { } autosavable) yield return autosavable;
	}

	[RelayCommand]
	private Task AutosaveNow() {
		return m_autosave.RequestAutosave();
	}

	[RelayCommand]
	private static void OpenDocumentation() {
		Process.Start(new ProcessStartInfo { FileName = "https://docs.nullptr.es", UseShellExecute = true });
	}

	[RelayCommand]
	private void OpenProjectSettings() {
		if (m_projectSettingsWindow is { } existing) {
			if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
			existing.Activate();
			return;
		}

		if (m_dockFactory.ProjectSettingsVm is not { } viewModel) return;

		var window = new ProjectSettingsWindow(viewModel);
		m_projectSettingsWindow = window;
		window.Closed += (_, _) => m_projectSettingsWindow = null;

		if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime {
			    MainWindow: { } owner
		    })
			window.Show(owner);
		else
			window.Show();
	}

	[RelayCommand]
	private void OpenExtensions() => OpenProjectSettingsAt(SettingsTab.Extensions, "Extensions");

	/**
	 * @brief Opens Project Settings on a given page
	 * @param tab      Settings tab to show
	 * @param category Category inside the tab, or null for its first page
	 */
	public void OpenProjectSettingsAt(SettingsTab tab, string? category = null) {
		OpenProjectSettings();
		m_dockFactory.ProjectSettingsVm?.SelectSection(tab, category);
	}

	partial void OnHierarchyVisibleChanged(bool value) {
		ToggleMainTool("Hierarchy", value);
	}

	partial void OnHistoryVisibleChanged(bool value) {
		ToggleMainTool("History", value);
	}

	partial void OnLocksVisibleChanged(bool value) {
		ToggleMainTool("Locks", value);
	}

	private bool CanUseGit() {
		return GitState.IsAvailable;
	}

	[RelayCommand(CanExecute = nameof(CanUseGit))]
	private void OpenCommit() {
		if (m_commitWindow is { } existing) {
			if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
			existing.Activate();
			return;
		}

		var window = new CommitWindow(new CommitViewModel(GitState.Service));
		m_commitWindow = window;
		window.Closed += (_, _) => m_commitWindow = null;

		if (App.MainWindow is { } owner) window.Show(owner);
		else window.Show();
	}

	[RelayCommand(CanExecute = nameof(CanUseGit))]
	private Task Pull() {
		return RunGitOperation("Pull", GitState.Service.PullAsync, true);
	}

	[RelayCommand(CanExecute = nameof(CanUseGit))]
	private Task Push() {
		return RunGitOperation("Push", GitState.Service.PushAsync, false);
	}

	[RelayCommand(CanExecute = nameof(CanUseGit))]
	private async Task LockArtwork() {
		if (m_lockArtworkWindow is { } existing) {
			existing.Activate();
			return;
		}

		if (!GitState.Service.HasLfs) {
			await App.Modals.ShowError("Lock artwork", "git-lfs is not installed, so files can't be locked.");
			return;
		}

		var window = new LockArtworkWindow(new LockArtworkViewModel(GitState.Service));
		m_lockArtworkWindow = window;
		window.Closed += (_, _) => m_lockArtworkWindow = null;

		if (App.MainWindow is { } owner) window.Show(owner);
		else window.Show();
	}

	/**
	 * @brief Runs a git operation in a SimpleLoaderWindow, streaming its output into the loader log
	 *
	 * A failure throws inside the loader task, which shows the message and keeps the window open.
	 * @param label           Loader title, also used to pick a friendlier failure text
	 * @param operation       The git call
	 * @param assetsMayChange Rebuild the asset database afterwards unless git said "Already up to date"
	 * @return Completes when the loader closes
	 */
	private async Task RunGitOperation(string label, Func<Task<GitResult>> operation, bool assetsMayChange) {
		if (m_gitBusy || App.MainWindow is not { } owner) return;
		m_gitBusy = true;
		try {
			var output = "";
			var task = LoaderTask.Do(label, async log => {
				var result = await operation();
				output = result.Message;
				foreach (var line in result.Message.Split('\n', StringSplitOptions.RemoveEmptyEntries)) log(line.TrimEnd());
				if (!result.Ok) throw new InvalidOperationException(DescribeFailure(label, result.Message));
			});

			var vm = new LoaderViewModel([task]) {
				OnComplete = async () => {
					if (assetsMayChange && !output.Contains("Already up to date", StringComparison.OrdinalIgnoreCase))
						AssetDatabase.RebuildAssetDatabase();
					await Task.CompletedTask;
				}
			};

			await new SimpleLoaderWindow(vm).ShowDialog(owner);
		} finally {
			m_gitBusy = false;
		}
	}

	/**
	 * @brief Adds a plain explanation to a pull that failed because the branches diverged
	 * @param label   "Pull" or "Push"
	 * @param message Git's own output
	 * @return Text for the loader's error
	 */
	private static string DescribeFailure(string label, string message) {
		if (label == "Pull" && message.Contains("fast-forward", StringComparison.OrdinalIgnoreCase))
			return "Your branch and the remote have diverged, so it can't be fast-forwarded.\n" +
			       "Push your commits or resolve this outside the editor.\n\n" + message;
		return message;
	}

	partial void OnInspectorVisibleChanged(bool value) {
		ToggleMainTool("Inspector", value);
	}

	partial void OnSignalsVisibleChanged(bool value) {
		ToggleMainTool("Signals", value);
	}

	partial void OnGenericEditorVisibleChanged(bool value) {
		ToggleMainTool("GenericEditor", value);
	}

	partial void OnSchemaEditorVisibleChanged(bool value) {
		ToggleMainTool("SchemaEditor", value);
	}

	partial void OnLogsVisibleChanged(bool value) {
		ToggleToastTool("Logs", value);
		if (value && !m_applyingLayout) ShowToastZone(true);
	}

	/**
	 * @brief Makes a main-dock tool's visibility match @p value, ignored while a layout is being applied
	 * @param id    Tool id ("Hierarchy", "Inspector"...)
	 * @param value Wanted visibility
	 */
	private void ToggleMainTool(string id, bool value) {
		if (m_applyingLayout) return;
		if (value != m_dockFactory.IsToolVisible(id)) m_dockFactory.ToggleTool(id);
	}

	public IEnumerable<ExtensionToastDockable> ExtensionToastTools => m_toastZoneFactory.ExtensionTools.Where(t => t.Tool is not null);

	public IEnumerable<ExtensionToastDockable> ExtensionSideTools => m_dockFactory.ExtensionTools.Where(t => t.Tool is not null);

	/**
	 * @brief Returns whether an extension tool is showing, wherever it lives (side dock, drawer or its own window)
	 * @param id Extension tool id
	 * @return True if visible
	 */
	public bool IsExtensionToolVisible(string id) {
		if (m_dockFactory.ToolById(id) is ExtensionToastDockable) return m_dockFactory.IsToolVisible(id);
		return m_toastZoneFactory.ToolById(id) is ExtensionToastDockable { Tool.OpensInWindow: true } dock ? ExtensionToolWindow.IsOpenFor(dock) : m_toastZoneFactory.IsToolVisible(id);
	}

	/**
	 * @brief Shows or hides an extension tool from the Tools menu
	 *
	 * Side tools toggle in the main dock. Drawer tools that set `OpensInWindow` get their own
	 * ExtensionToolWindow. Other drawer tools are shown in the drawer, which then opens.
	 * IEditorTool::Shown() is called whenever a tool becomes visible.
	 * @param id Extension tool id
	 */
	public void ToggleExtensionTool(string id) {
		if (m_dockFactory.ToolById(id) is ExtensionToastDockable side) {
			if (m_dockFactory.ToggleTool(id)) side.Tool?.Shown();
			return;
		}

		if (m_toastZoneFactory.ToolById(id) is not { } tool) return;
		if (tool is ExtensionToastDockable { Tool.OpensInWindow: true } windowed) {
			if (ExtensionToolWindow.IsOpenFor(windowed)) ExtensionToolWindow.CloseFor(windowed);
			else ExtensionToolWindow.ShowFor(windowed, App.MainWindow);
			return;
		}

		if (m_toastZoneFactory.IsToolVisible(id)) {
			m_toastZoneFactory.ToggleTool(id);
			return;
		}

		m_toastZoneFactory.ShowTool(tool);
		ShowToastZone(true);
		(tool as ExtensionToastDockable)?.Tool?.Shown();
	}

	/**
	 * @brief Opens an asset in the extension tool that claims it, by tool id or by asset type
	 * @param editorTool    `editor_tool` value from the asset type
	 * @param assetType     Asset type name
	 * @param definition    Asset type definition, passed through to the tool
	 * @param uid           Asset uid
	 * @param virtualPath   Asset path
	 * @param contentSource Autosave to recover from, or null
	 * @return False if no extension tool takes it
	 */
	private bool TryOpenInExtensionTool(string editorTool, string assetType, object definition, string uid, string virtualPath, string? contentSource) {
		var tool = EditorExtensionManager.Instance.ToastTools.FirstOrDefault(t => t.Id == editorTool || t.AssetTypes.Contains(assetType));
		if (tool is null) return false;
		if (tool.Placement == ToolPlacement.Side) {
			tool.OpenAsset(new ToastAsset(uid, virtualPath, assetType, contentSource, definition));
			if (!m_dockFactory.IsToolVisible(tool.Id)) m_dockFactory.ToggleTool(tool.Id);
			return true;
		}

		if (m_toastZoneFactory.ToolById(tool.Id) is not ExtensionToastDockable dock) return false;
		tool.OpenAsset(new ToastAsset(uid, virtualPath, assetType, contentSource, definition));
		if (tool.OpensInWindow) {
			ExtensionToolWindow.ShowFor(dock, App.MainWindow);
			return true;
		}

		m_toastZoneFactory.ShowTool(dock);
		m_toastZonePinned = true;
		ToastZoneActive = true;
		return true;
	}

	/**
	 * @brief Drawer version of ToggleMainTool()
	 * @param id    Tool id
	 * @param value Wanted visibility
	 */
	private void ToggleToastTool(string id, bool value) {
		if (m_applyingLayout) return;
		if (value != m_toastZoneFactory.IsToolVisible(id)) m_toastZoneFactory.ToggleTool(id);
	}

	/**
	 * @brief Opens a double-clicked asset in the editor its type names (`editor_tool`)
	 *
	 * `NodeEditor` opens a workspace tab, `GenericEditor` and `SchemaEditor` open the built-in panels, and
	 * anything else goes to an extension opener or extension tool. Non-node assets take the git lock on open; nodes
	 * take it inside OpenWorkspaceFile(). Each path first offers to recover an autosave if one is newer.
	 * @param file Asset from the browser
	 */
	private async void OnEditorOpenRequested(AssetFile file) {
		// a file listed before the extension that adds its editor loaded still has the old definition
		if (file.Definition is not { } listed || (AssetTypeRegistry.ByType(listed.Type) ?? listed) is not { CanBeEdited: true } def) return;
		if (file.Uid is not { } uid) return;
		if (!AssetDatabase.TryResolve(uid, out var virtualPath, out _)) return;
		if (def.EditorTool == "NodeEditor" && !CanOpenNodes()) return;

		if (def is not ProjectSettingsAsset && def.EditorTool != "NodeEditor")
			await GitLockGuard.LockOnOpenAsync(ProjectContext.Resolve(virtualPath));

		var recoverPath = await AutosaveService.TryRecoverAsync(uid, virtualPath);

		switch (def.EditorTool) {
			case "GenericEditor":
				m_dockFactory.OpenGenericEditor(uid, virtualPath, def, recoverPath);
				GenericEditorVisible = true;
				break;
			case "SchemaEditor":
				m_dockFactory.OpenSchemaEditor(uid, virtualPath, recoverPath);
				SchemaEditorVisible = true;
				break;
			case "NodeEditor":
				await OpenWorkspaceFile(uid, virtualPath, recoverPath);
				break;
			default:
				if (EditorExtensionManager.Instance.OpenerFor(def.EditorTool) is { } opener) {
					opener(new ToastAsset(uid, virtualPath, def.Type, recoverPath, def));
					break;
				}

				TryOpenInExtensionTool(def.EditorTool, def.Type, def, uid, virtualPath, recoverPath);
				break;
		}
	}

	/**
	 * @brief Opens a `.tnode` as a tab behind a "Loading <file>" popup, then deals with the git lock
	 *
	 * The lock request runs in parallel with the load. If someone else holds the lock, the user picks
	 * between closing the tab again, Save As, or keeping it open read-mostly.
	 * @param uid         Asset uid
	 * @param virtualPath Project-virtual path
	 * @param recoverPath Absolute autosave path to restore from, or null
	 * @param takeLock    False when reopening a file we already hold (after Save As)
	 * @return Completes once the tab is open and any lock prompt is answered
	 */
	private async Task OpenWorkspaceFile(string uid, string virtualPath, string? recoverPath, bool takeLock = true) {
		var recoverVirtual = recoverPath is null ? null : ProjectContext.ToVirtual(recoverPath);

		WorkspaceViewModel? opened = null;
		LoadingPopup? popup = null;
		// show the popup and yield one render pass so it's actually on screen before the engine blocks
		if (App.MainWindow is { } owner) {
			popup = new LoadingPopup($"Loading {Path.GetFileName(virtualPath)}");
			_ = popup.ShowDialog(owner);
			await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { }, Avalonia.Threading.DispatcherPriority.Render);
		}

		var lockTask = takeLock
			? GitLockGuard.AcquireOnOpenAsync(ProjectContext.Resolve(virtualPath))
			: Task.FromResult(default(OpenLockState));

		try {
			var ws = await WorkspaceViewModel.OpenFileAsync(m_toast, uid, virtualPath, recoverVirtual);
			if (ws is null) return;
			m_workspaces[ws.Handle] = m_dockFactory.AddWorkspace(ws);
			SyncActiveWorkspace();
			if (popup is not null) await WaitForEngineAsync(ws);
			opened = ws;
		} finally {
			popup?.Close();
		}

		// only a lock held by someone else needs a decision; ours or none means we're done
		var held = await lockTask;
		if (opened is null || held.Kind != OpenLockKind.Other) return;

		switch (await LockedFileModal.ShowOpenAsync(Path.GetFileName(virtualPath), held.Owner ?? "someone else")) {
			case LockedSaveChoice.Cancel:
				opened.PendingClose = true; // skip the unsaved changes prompt
				m_dockFactory.CloseDockable(opened);
				break;
			case LockedSaveChoice.SaveAs:
				await opened.SaveAs();
				break;
		}
	}

	/**
	 * @brief Keeps the loading popup up until the new tab is actually usable
	 *
	 * Three gates, all under a 90 s cap: the hierarchy has arrived, five tick round trips in a row came back
	 * within 50 ms, and the viewport presented 30 frames without a hitch (capped at 8 s, since a slow machine
	 * may never get there).
	 * @param ws The tab that just opened
	 * @return Completes when the gates pass or time out
	 */
	private async Task WaitForEngineAsync(WorkspaceViewModel ws) {
		const int smoothFrames = 30;
		const long capMs = 90_000;
		const long responsiveMs = 50;
		const int responsiveRuns = 5;

		var timer = System.Diagnostics.Stopwatch.StartNew();

		// engine answers SetActiveWorkspace with the hierarchy
		while (m_dockFactory.Hierarchy is { HasCurrentHierarchy: false } && timer.ElapsedMilliseconds < capMs)
			await Task.Delay(30);

		// the tick thread is busy loading assets right after open; wait until empty round trips are cheap
		// several times in a row (a single fast one can be luck). Off the UI thread because OnTickThread blocks
		await Task.Run(() => {
			var responsive = 0;
			while (responsive < responsiveRuns && timer.ElapsedMilliseconds < capMs && ToastEngine.IsEngineReady) {
				var start = timer.ElapsedMilliseconds;
				ToastEngine.OnTickThread(() => { });
				responsive = timer.ElapsedMilliseconds - start <= responsiveMs ? responsive + 1 : 0;
				Thread.Sleep(20);
			}
		});

		// a slow machine never gets 30 smooth frames so cap the wait
		var smoothTimer = System.Diagnostics.Stopwatch.StartNew();
		while (ws.SmoothFrames < smoothFrames && smoothTimer.ElapsedMilliseconds < 8_000 && timer.ElapsedMilliseconds < capMs && ToastEngine.IsEngineReady)
			await Task.Delay(30);
	}

	public ToastEngine Engine => m_toast;

	/**
	 * @brief Finds the open tab for a `.tnode`
	 * @param assetUid File's asset uid
	 * @return The tab, or null if the file isn't open
	 */
	public WorkspaceViewModel? FindOpenWorkspace(string assetUid) {
		return m_workspaces.Values.FirstOrDefault(w => w.BackingAssetUid == assetUid);
	}

	/**
	 * @brief Takes the engine frame back from a detached viewport window
	 *
	 * Extension editors with their own viewport (see ViewportFocus) borrow the engine. When the main window
	 * gets focus again this hides their extra instances (SetShowOthers), forces SetActiveWorkspace to be
	 * re-sent, re-pushes the active tab's tool and snap state and asks for a fresh hierarchy.
	 */
	public void ReclaimEngine() {
		if (ViewportFocus.DetachedOwner == 0) return;
		Events.Send(new SetShowOthers { Show = false });
		ViewportFocus.DetachedOwner = 0;
		m_dockFactory.Hierarchy?.MakeCurrent();
		m_activeWorkspaceHandle = ulong.MaxValue;
		SyncActiveWorkspace();
		if (m_dockFactory.ActiveWorkspace is { } workspace) workspace.ResendViewState();
		Events.Send(new RequestHierarchyUpdate());
	}

	/**
	 * @brief Tells the engine which workspace the panels should show, if it changed
	 *
	 * Clears the hierarchy right away so the old tree doesn't flash, points History at the tab (not while
	 * it plays: the play clone has no history) and sends SetActiveWorkspace. The engine replies with
	 * UpdateHierarchyData for the new workspace.
	 */
	private void SyncActiveWorkspace() {
		if (m_applyingLayout) return;

		// a playing tab routes to its temporary play clone, not the frozen editing workspace
		var workspace = m_dockFactory.ActiveWorkspace;
		var handle = workspace?.EffectiveHandle ?? 0;
		if (handle == m_activeWorkspaceHandle) return;
		m_activeWorkspaceHandle = handle;
		m_dockFactory.Hierarchy?.Clear();
		m_dockFactory.History?.SetWorkspace(workspace is { PlayHandle: 0 } ? workspace.History : null);
		Events.Send(new SetActiveWorkspace { Handle = handle });
	}

	/**
	 * @brief Opens or closes the bottom drawer, unless it's pinned
	 * @param active True to open
	 */
	public void ShowToastZone(bool active) {
		if (m_toastZonePinned) return;
		ToastZoneActive = active;
	}

	public void ShowAssetBrowser() {
		if (m_toastZoneFactory.AssetBrowserVm is { } browser) m_toastZoneFactory.ShowTool(browser);
		if (ToastZoneActive) return;
		m_toastZonePinned = true;
		ToastZoneActive = true;
	}

	public void PinToastZone() {
		m_toastZonePinned = !m_toastZonePinned;
		ToastZoneActive = m_toastZonePinned;
	}

	/**
	 * @brief Snapshots both dock trees and the drawer height into a LayoutFile
	 * @param name Name stored in the file
	 * @return The layout
	 */
	private LayoutFile CaptureCurrent(string name) {
		return new LayoutFile {
			Name = name,
			Main = m_dockFactory.CaptureLayout(),
			Toast = m_toastZoneFactory.CaptureLayout(),
			ToastZoneHeight = ToastZoneHeight
		};
	}

	/**
	 * @brief Rebuilds both dock trees from a saved layout
	 *
	 * Refused during play mode. Each tree falls back to the default shape if its part of the file is
	 * unusable. Floating windows are closed and hidden dockables forgotten before the new roots go in.
	 * Editors with unsaved changes are shown again afterwards even if the layout hides them, so you can't
	 * lose work by switching layouts.
	 * @param file Layout to apply
	 */
	private void ApplyLayout(LayoutFile file) {
		if (WorkspaceViewModel.AnyPlayActive) return;

		// remember dirty editors before the rebuild hides them
		var dirty = CollectDirtyTools();

		m_applyingLayout = true;
		try {
			// build the new trees first; if both fail we haven't touched the live layout yet
			var mainRoot = m_dockFactory.RebuildLayout(file.Main)
				?? m_dockFactory.RebuildLayout(m_defaultLayout.Main);
			var toastRoot = m_toastZoneFactory.RebuildLayout(file.Toast)
				?? m_toastZoneFactory.RebuildLayout(m_defaultLayout.Toast);
			if (mainRoot is null || toastRoot is null) {
				Log.Warn($"Layout '{file.Name}' describes no usable dock tree");
				return;
			}

			// tear down the old trees' floating windows, then swap the roots in and resync the menu ticks
			if (MainLayout.ExitWindows.CanExecute(null)) MainLayout.ExitWindows.Execute(null);
			if (ToastZoneLayout.ExitWindows.CanExecute(null)) ToastZoneLayout.ExitWindows.Execute(null);
			MainLayout.HiddenDockables?.Clear();
			ToastZoneLayout.HiddenDockables?.Clear();

			m_dockFactory.InitLayout(mainRoot);
			m_toastZoneFactory.InitLayout(toastRoot);

			MainLayout = mainRoot;
			ToastZoneLayout = toastRoot;

			SyncVisibilityFromDocks();
			ToastZoneHeight = Math.Clamp(file.ToastZoneHeight, 100, 4000);
		} catch (Exception e) {
			Log.Warn($"Failed to apply layout '{file.Name}': {e.Message}");
		} finally {
			m_applyingLayout = false;
		}

		// m_applyingLayout is off again here, so these go through the normal show paths
		foreach (var id in dirty) RestoreTool(id);

		SyncActiveWorkspace();
	}

	/**
	 * @brief Ids of editors that have unsaved changes (data, schema, extension tools), workspace tabs aren't included
	 * @return Tool ids
	 */
	private List<string> CollectDirtyTools() {
		var dirty = new List<string>();
		if (m_dockFactory.GenericEditorVm is { IsDirty: true }) dirty.Add("GenericEditor");
		if (m_dockFactory.SchemaEditorVm is { IsDirty: true }) dirty.Add("SchemaEditor");
		foreach (var extension in EditorExtensionManager.Instance.ToastTools.Where(t => t.IsDirty)) dirty.Add(extension.Id);
		return dirty;
	}

	/**
	 * @brief Builds the rows of the "unsaved changes" dialog, each with its own save and discard action
	 * @return One item per dirty tab or editor
	 */
	private List<UnsavedItem> CollectUnsavedItems() {
		var items = new List<UnsavedItem>();

		foreach (var ws in m_workspaces.Values.Where(ws => ws.IsModified))
			items.Add(new UnsavedItem("Node", ws.Title ?? "Unnamed Node",
				async () => await ws.Save() && !ws.IsModified,
				ws.DeleteAutosaves));

		void AddEditor(string kind, bool dirty, string path, string uid, IAsyncRelayCommand save, Func<bool> stillDirty) {
			if (!dirty || string.IsNullOrEmpty(path)) return;
			items.Add(new UnsavedItem(kind, Path.GetFileName(path),
				async () => {
					await save.ExecuteAsync(null);
					return !stillDirty();
				},
				() => AutosaveService.Delete(uid, AssetTypeRegistry.GetExtension(path))));
		}

		if (m_dockFactory.GenericEditorVm is { } generic)
			AddEditor("Data", generic.IsDirty, generic.CurrentPath, generic.CurrentUid, generic.SaveCommand,
				() => generic.IsDirty);
		if (m_dockFactory.SchemaEditorVm is { } schema)
			AddEditor("Schema", schema.IsDirty, schema.CurrentPath, schema.CurrentUid, schema.SaveCommand,
				() => schema.IsDirty);
		foreach (var extension in EditorExtensionManager.Instance.ToastTools)
			if (extension.Document is { } document) {
				var tool = extension;
				AddEditor(tool.Title, tool.IsDirty, document.Path, document.Uid, new AsyncRelayCommand(tool.Save), () => tool.IsDirty);
			}

		return items;
	}

	public bool HasUnsavedWork() {
		return CollectUnsavedItems().Count > 0;
	}

	/**
	 * @brief Shows the Save All / Discard All / Cancel dialog before the editor closes
	 *
	 * Save All stops at the first item that doesn't save (say, the user cancels a Save As) and keeps the
	 * editor open.
	 * @param owner Window the dialog belongs to
	 * @return True if the editor may close
	 */
	public async Task<bool> ConfirmCloseAllAsync(Avalonia.Controls.Window owner) {
		var items = CollectUnsavedItems();
		if (items.Count == 0) return true;

		switch (await new UnsavedChangesModal(items).ShowDialog<UnsavedChangesResult>(owner)) {
			case UnsavedChangesResult.SaveAll:
				return await ScriptDebugger.RunWithoutStops(async () => {
					// canceling keeps the editor open
					foreach (var item in items)
						if (!await item.Save())
							return false;
					return true;
				}, WorkspaceViewModel.AnyPlayActive);
			case UnsavedChangesResult.DiscardAll:
				foreach (var item in items) item.Discard();
				return true;
			default:
				return false;
		}
	}

	/**
	 * @brief Makes a tool visible again after a layout change hid it
	 * @param id Tool id from CollectDirtyTools()
	 */
	private void RestoreTool(string id) {
		switch (id) {
			case "GenericEditor": GenericEditorVisible = true; break;
			case "SchemaEditor": SchemaEditorVisible = true; break;
			case "Logs": LogsVisible = true; break;
			default:
				if (m_dockFactory.ToolById(id) is ExtensionToastDockable && !m_dockFactory.IsToolVisible(id)) ToggleExtensionTool(id);
				else if (m_toastZoneFactory.ToolById(id) is ExtensionToastDockable && !m_toastZoneFactory.IsToolVisible(id)) ToggleExtensionTool(id);
				break;
		}
	}

#pragma warning disable MVVMTK0034
	private void SyncVisibilityFromDocks() {
		m_toastZoneFactory.EvictWindowTools();
		m_hierarchyVisible = m_dockFactory.IsToolVisible("Hierarchy");
		m_historyVisible = m_dockFactory.IsToolVisible("History");
		m_locksVisible = m_dockFactory.IsToolVisible("Locks");
		m_inspectorVisible = m_dockFactory.IsToolVisible("Inspector");
		m_signalsVisible = m_dockFactory.IsToolVisible("Signals");
		m_genericEditorVisible = m_dockFactory.IsToolVisible("GenericEditor");
		m_schemaEditorVisible = m_dockFactory.IsToolVisible("SchemaEditor");
		m_logsVisible = m_toastZoneFactory.IsToolVisible("Logs");

		OnPropertyChanged(nameof(HierarchyVisible));
		OnPropertyChanged(nameof(HistoryVisible));
		OnPropertyChanged(nameof(LocksVisible));
		OnPropertyChanged(nameof(InspectorVisible));
		OnPropertyChanged(nameof(SignalsVisible));
		OnPropertyChanged(nameof(GenericEditorVisible));
		OnPropertyChanged(nameof(SchemaEditorVisible));
		OnPropertyChanged(nameof(LogsVisible));
	}
#pragma warning restore MVVMTK0034

	public void RestoreSession() {
		if (!ProjectContext.IsInitialized) return;
		if (LayoutStore.LoadSession() is not { } session) return;
		ApplyLayout(session);
		ActiveLayoutName = LayoutStore.IsBuiltin(session.Name) ? LayoutStore.DefaultName : session.Name;
	}

	public void SaveSessionLayout() {
		try {
			LayoutStore.SaveSession(CaptureCurrent(ActiveLayoutName));
		} catch (Exception e) {
			Log.Warn($"Failed to save the session layout: {e.Message}");
		}
	}

	/**
	 * @brief Backs `ApplyNamedLayoutCommand` (Layout menu entries)
	 * @param name Layout name; "Default" picks the built-in one
	 */
	[RelayCommand]
	private void ApplyNamedLayout(string? name) {
		if (string.IsNullOrEmpty(name)) return;
		var file = LayoutStore.IsBuiltin(name) ? m_defaultLayout : LayoutStore.Load(name);
		if (file is null) return;
		ApplyLayout(file);
		ActiveLayoutName = LayoutStore.IsBuiltin(name) ? LayoutStore.DefaultName : name;
	}

	[RelayCommand]
	private void ResetLayout() {
		ApplyLayout(m_defaultLayout);
		ActiveLayoutName = LayoutStore.DefaultName;
	}

	[RelayCommand]
	private void SaveLayout() {
		if (!CanModifyActiveLayout) return;
		LayoutStore.Save(ActiveLayoutName, CaptureCurrent(ActiveLayoutName));
	}

	/**
	 * @brief Backs `SaveLayoutAsCommand`: asks for a name and saves the current layout under it
	 *
	 * "Default" is reserved, names with characters a file name can't hold are refused, and an existing
	 * name asks before overwriting.
	 * @return Completes after the dialogs
	 */
	[RelayCommand]
	private async Task SaveLayoutAs() {
		if (App.MainWindow is not { } owner) return;

		var name = await new RenameModal("", "Save Layout", "Save", LucideIconKind.Save, "Layout name...")
			.ShowDialog<string?>(owner);
		if (string.IsNullOrWhiteSpace(name)) return;

		if (LayoutStore.IsBuiltin(name)) {
			await App.Modals.ShowWarning("Save Layout", $"\"{LayoutStore.DefaultName}\" is reserved.");
			return;
		}

		if (!LayoutStore.IsValidName(name)) {
			await App.Modals.ShowWarning("Save Layout", "That name contains invalid characters.");
			return;
		}

		if (LayoutStore.Exists(name) && !await App.Modals.ShowConfirm("Save Layout", $"Overwrite \"{name}\"?"))
			return;

		LayoutStore.Save(name, CaptureCurrent(name));
		ActiveLayoutName = name;
	}

	/**
	 * @brief Backs `DeleteLayoutCommand`: deletes a saved layout after confirmation
	 *
	 * Deleting the active layout falls back to Default.
	 * @param name Layout name
	 * @return Completes after the dialog
	 */
	[RelayCommand]
	private async Task DeleteLayout(string? name) {
		if (string.IsNullOrEmpty(name) || LayoutStore.IsBuiltin(name)) return;
		if (App.MainWindow is not { } owner) return;

		var confirmed = await new MessageModal(new ModalConfig(
			"Delete Layout",
			$"Delete the layout \"{name}\"? This cannot be undone.",
			ModalButtons.OkCancel,
			LucideIconKind.Shredder,
			new SolidColorBrush(Color.Parse("#d04040")),
			"Delete",
			OkIcon: LucideIconKind.Shredder
		)).ShowDialog<bool?>(owner) == true;
		if (!confirmed) return;

		LayoutStore.Delete(name);
		if (string.Equals(ActiveLayoutName, name, StringComparison.Ordinal)) ResetLayout();
	}

	private static bool CanOpenNodes() {
		return !WorkspaceViewModel.AnyPlayActive;
	}

	/**
	 * @brief Backs `NewNodeCommand` (Ctrl+N): pick a root type in NodeTypeTree, then open an unsaved tab
	 * @return Completes after the dialog
	 */
	[RelayCommand(CanExecute = nameof(CanOpenNodes))]
	private async Task NewNode() {
		if (App.MainWindow is not { } owner) return;
		var popup = new NodeTypeTree();
		var result = await popup.ShowDialog<string?>(owner);
		if (result is null) return;

		if (WorkspaceViewModel.CreateNew(m_toast, result) is not { } ws) return;
		m_workspaces[ws.Handle] = m_dockFactory.AddWorkspace(ws);
		SyncActiveWorkspace();
	}

	/**
	 * @brief Backs `OpenNodeFileCommand` (Ctrl+O): pick a `.tnode` from the asset list and open it
	 * @return Completes once the tab is open
	 */
	[RelayCommand(CanExecute = nameof(CanOpenNodes))]
	private async Task OpenNodeFile() {
		if (App.MainWindow is not { } owner) return;
		var uid = await new AssetList("Node").ShowDialog<string?>(owner);
		if (uid is null) return;

		if (!AssetDatabase.TryResolve(uid, out var virtualPath, out _)) return;

		var recoverPath = await AutosaveService.TryRecoverAsync(uid, virtualPath);
		await OpenWorkspaceFile(uid, virtualPath, recoverPath);
	}

	/**
	 * @brief Closes a tab without prompting and opens its file again from disk
	 *
	 * Used after Save As (the tab gets its new asset uid) and after discarding on a locked file. Posted to
	 * the dispatcher so the caller's save finishes first.
	 * @param workspace Tab to reopen; ignored if it was never saved
	 */
	public void ReopenWorkspaceFromDisk(WorkspaceViewModel workspace) {
		var uid = workspace.BackingAssetUid;
		var virtualPath = workspace.BackingUri;
		if (uid is null || virtualPath is null) return;

		Avalonia.Threading.Dispatcher.UIThread.Post(() => {
			workspace.PendingClose = true; // skip the unsaved changes prompt
			m_dockFactory.CloseDockable(workspace);
			_ = OpenWorkspaceFile(uid, virtualPath, null, takeLock: false);
		});
	}

	[RelayCommand]
	private void CloseNodeFile() {
		if (m_dockFactory.ActiveWorkspace is { } ws) m_dockFactory.CloseDockable(ws);
	}

	/**
	 * @brief Backs `CleanBakedLightingCacheCommand`: finds probe and irradiance bakes with no node left and deletes them
	 *
	 * Shows what it found (count and size) and asks before deleting; up to five failed paths are listed.
	 * @return Completes after the last dialog
	 */
	[RelayCommand]
	private async Task CleanBakedLightingCache() {
		if (App.MainWindow is not { } owner) return;

		if (!ProjectContext.IsInitialized) {
			await new MessageModal(new ModalConfig(
				"Clean Baked Lighting",
				"No project is open.",
				Icon: LucideIconKind.Info
			)).ShowDialog<bool?>(owner);
			return;
		}

		var orphans = await Task.Run(BakedLightingCache.FindOrphans);
		if (orphans.Count == 0) {
			await new MessageModal(new ModalConfig(
				"Clean Baked Lighting",
				"No orphaned bakes found - every cached probe and volume still belongs to a node in this project.",
				Icon: LucideIconKind.Check
			)).ShowDialog<bool?>(owner);
			return;
		}

		var total = orphans.Sum(o => o.Bytes);
		var probes = orphans.Count(o => o.Kind == "Reflection probe");
		var volumes = orphans.Count - probes;

		var breakdown = string.Join(", ", new[] {
			probes > 0 ? $"{probes} reflection probe{(probes == 1 ? "" : "s")}" : null,
			volumes > 0 ? $"{volumes} irradiance volume{(volumes == 1 ? "" : "s")}" : null
		}.Where(s => s is not null));

		var confirmed = await new MessageModal(new ModalConfig(
			"Clean Baked Lighting",
			$"Found {breakdown} with no node in this project, using {BakedLightingCache.FormatSize(total)}.\n\n" +
			"Delete them? Any node that is restored later will have to be re-baked.",
			ModalButtons.OkCancel,
			LucideIconKind.Shredder,
			new SolidColorBrush(Color.Parse("#d04040")),
			"Delete",
			OkIcon: LucideIconKind.Shredder
		)).ShowDialog<bool?>(owner) == true;
		if (!confirmed) return;

		var (deleted, bytes, failed) = BakedLightingCache.Delete(orphans);

		var message = $"Deleted {deleted} file{(deleted == 1 ? "" : "s")}, freeing {BakedLightingCache.FormatSize(bytes)}.";
		if (failed.Count > 0) message += $"\n\n{failed.Count} could not be removed: {string.Join(", ", failed.Take(5))}";

		await new MessageModal(new ModalConfig(
			"Clean Baked Lighting",
			message,
			Icon: failed.Count > 0 ? LucideIconKind.TriangleAlert : LucideIconKind.Check
		)).ShowDialog<bool?>(owner);
	}

	private static bool CanSave() {
		return !WorkspaceViewModel.AnyPlayActive;
	}

	[RelayCommand(CanExecute = nameof(CanSave))]
	private async Task SaveCurrentNode() {
		if (m_dockFactory.ActiveWorkspace is { } ws) await ws.Save();
	}

	[RelayCommand(CanExecute = nameof(CanSave))]
	private async Task SaveCurrentNodeAs() {
		if (m_dockFactory.ActiveWorkspace is { } ws) await ws.SaveAs();
	}

	[RelayCommand(CanExecute = nameof(CanSave))]
	private async Task SaveAllNodes() {
		foreach (var ws in m_workspaces.Values) await ws.Save();
	}

	private static bool CanReloadGame() {
		return ProjectContext.IsInitialized;
	}

	private static bool CanCompileGameRelease() {
		return ProjectContext.IsInitialized;
	}

	private bool CanPlay() {
		return m_dockFactory.ActiveWorkspace is { } ws && ws.TogglePlayCommand.CanExecute(null);
	}

	private bool CanSimulate() {
		return m_dockFactory.ActiveWorkspace is { } ws && ws.ToggleSimulateCommand.CanExecute(null);
	}

	private bool CanPlayInWindow() {
		return m_dockFactory.ActiveWorkspace is { } ws && ws.TogglePlayExternalCommand.CanExecute(null);
	}

	[RelayCommand(CanExecute = nameof(CanPlay))]
	private void Play() {
		if (m_dockFactory.ActiveWorkspace is { } ws)
			ws.TogglePlayCommand.Execute(null);
	}

	/** @brief Shows if a debugger is attached or not */
	private void PollDebugger() {
		DebuggerAttached = ScriptDebugger.Attached;
	}

	IdeState IIdeCommands.IdeState => new(
		ActiveWorkspace?.PlayState switch {
			PlayState.Playing => "play",
			PlayState.Simulating => "simulate",
			PlayState.PlayingExternal => "external",
			_ => "stopped"
		},
		ActiveWorkspace?.IsPaused == true, ScriptDebugger.Attached, CanPlay());

	string? IIdeCommands.IdePlay(bool simulate) {
		if (ActiveWorkspace is not { } ws) return "Open a node in the editor first";
		if (ws.PlayState != PlayState.Stopped) return "The game is running already";
		var command = simulate ? SimulateCommand : PlayCommand;
		if (!command.CanExecute(null)) return "The editor can't start the game right now";
		command.Execute(null);
		return null;
	}

	string? IIdeCommands.IdePause(bool paused) {
		if (ActiveWorkspace is not { CanPause: true } ws) return "The game isn't running";
		ws.IsPaused = paused;
		return null;
	}

	void IIdeCommands.IdeStop() {
		if (ActiveWorkspace is not { } ws) return;
		// a paused game can't be stopped with its own button
		ws.IsPaused = false;
		var command = ws.PlayState switch {
			PlayState.Playing => ws.TogglePlayCommand,
			PlayState.Simulating => ws.ToggleSimulateCommand,
			PlayState.PlayingExternal => ws.TogglePlayExternalCommand,
			_ => null
		};
		command?.Execute(null);
	}

	private string? WhyBusy() {
		if (m_ideBusy) return "The editor is still busy with the last thing you asked for";
		return App.MainWindow?.OwnedWindows.Any(window => window.IsDialog) == true ? "Close the dialog that's open in the editor first" : null;
	}

	private static void ComeForward() {
		if (App.MainWindow is not { } window) return;
		if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
		window.Activate();
	}

	async Task<string?> IIdeCommands.IdePlayScene(string uid, bool simulate) {
		if (WhyBusy() is { } busy) return busy;
		if (WorkspaceViewModel.AnyPlayActive) return "The game is running already";
		m_ideBusy = true;
		try {
			await AssetDatabase.CatchUpExternalChanges(); // it may be a new one
			if (!AssetDatabase.TryResolve(uid, out var path, out _)) return "The editor doesn't know this scene";
			if (!path.EndsWith(".tnode", StringComparison.OrdinalIgnoreCase)) return "Only scenes can be played";
			ReclaimEngine();

			if (await OpenForPlay(uid, path) is not { } ws) return FindOpenWorkspace(uid) is null ? "The scene wasn't opened" : "Canceled";
			var command = simulate ? ws.ToggleSimulateCommand : ws.TogglePlayCommand;
			if (WorkspaceViewModel.AnyPlayActive || !command.CanExecute(null)) return "The editor can't start the game right now";
			await command.ExecuteAsync(null);
			return ws.PlayState == PlayState.Stopped ? "The engine couldn't start the scene. The logs say why" : null;
		} finally {
			m_ideBusy = false;
		}
	}

	/**
	 * @brief Goes to the tab of a scene and makes sure it shows what the user means to play
	 * @param uid   Uid of the scene
	 * @param path  Its project-virtual path
	 * @return The tab, or null if the user canceled or it couldn't be opened
	 */
	private async Task<WorkspaceViewModel?> OpenForPlay(string uid, string path) {
		if (FindOpenWorkspace(uid) is { } open) {
			m_dockFactory.SetActiveDockable(open);
			SyncActiveWorkspace();
			var name = Path.GetFileName(path);
			var fromDisk = open.IsFileChanged;
			if (open.IsModified) {
				if (App.MainWindow is not { } owner) return null;
				ComeForward();
				var answer = await new MessageModal(open.IsFileChanged
					? new ModalConfig("Unsaved Changes", $"'{name}' has unsaved changes here, and another program changed the file. Play the file and lose the changes here?",
						ModalButtons.OkNoCancel, LucideIconKind.TriangleAlert, OkLabel: "Play the File", NoLabel: "Play What's Here")
					: new ModalConfig("Unsaved Changes", $"'{name}' has unsaved changes. Save them before it plays?",
						ModalButtons.OkNoCancel, LucideIconKind.Save, OkLabel: "Save", NoLabel: "Play without Saving")
				).ShowDialog<bool?>(owner);
				if (answer is null) return null;
				if (answer is false) return open;
				if (!fromDisk) {
					if (!await open.Save()) return null;
					// on a file that someone else locked
					// the user may have picked to load it again instead
					await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
					return open.PendingClose ? null : open;
				}
			}
			if (!fromDisk) return open;

			open.DeleteAutosaves();
			open.PendingClose = true; // the question was asked above
			m_dockFactory.CloseDockable(open);
			// the engine refuses to open a scene twice and drops the old file one tick after its workspace
			await Task.Run(() => {
				for (var i = 0; i < 3; i++) ToastEngine.OnTickThread(() => { });
			});
			await OpenWorkspaceFile(uid, path, null, takeLock: false);
		} else {
			if (File.Exists(AutosaveService.RealPath(uid, ".tnode"))) ComeForward();
			await OpenWorkspaceFile(uid, path, await AutosaveService.TryRecoverAsync(uid, path));
		}
		return FindOpenWorkspace(uid);
	}

	async Task<string?> IIdeCommands.IdeReloadExtensions(Action<IReadOnlyList<IdeExtension>> started, Action<IdeBuildEvent> progress) {
		if (WhyBusy() is { } busy) return busy;
		if (!CanReloadGame()) return "No project is open";
		if (ScriptDebugger.IsStopped && !WorkspaceViewModel.AnyPlayActive) return "A script is stopped at a breakpoint. Let it go on first";
		m_ideBusy = true;
		// the engine also builds by itself when a source file changes
		var ended = false;
		void OnProgress(ExtensionReloadProgress e) {
			if (ended) return;
			ended = e.Fraction >= 1 && e.Stage is (EngineTaskTracker.StageDone or EngineTaskTracker.StageFailed);
			progress(new IdeBuildEvent(e.Extension, IdeProtocol.Stage(e.Stage), e.Fraction, e.Message));
		}
		try {
			var builds = await Task.Run(ExtensionReload.AllBuilds);
			started(builds.Select(e => new IdeExtension(e.Id, e.Name, e.Source)).ToList());
			ExtensionEvents.Progress += OnProgress;
			return await ExtensionReload.RunAsync("Reload extensions", m_toast.ReloadGame, builds, quiet: true) ? null : "Some extensions failed to build or load";
		} finally {
			ExtensionEvents.Progress -= OnProgress;
			m_ideBusy = false;
		}
	}

	Task IIdeCommands.IdeAssetsChanged() => AssetDatabase.CatchUpExternalChanges();

	[RelayCommand(CanExecute = nameof(CanSimulate))]
	private void Simulate() {
		if (m_dockFactory.ActiveWorkspace is { } ws)
			ws.ToggleSimulateCommand.Execute(null);
	}

	[RelayCommand(CanExecute = nameof(CanPlayInWindow))]
	private void PlayInWindow() {
		if (m_dockFactory.ActiveWorkspace is { } ws)
			ws.TogglePlayExternalCommand.Execute(null);
	}

	[RelayCommand(CanExecute = nameof(CanReloadGame))]
	private async Task ReloadGame() {
		await ExtensionReload.RunAsync("Reload extensions", m_toast.ReloadGame, ExtensionReload.AllBuilds());
	}

	/**
	 * @brief Offers to save everything before a build, because the packer reads files from disk
	 * @param owner Dialog owner
	 * @return False if the user canceled or a save failed, "No" continues without saving
	 */
	private async Task<bool> SaveBeforeBuild(Avalonia.Controls.Window owner) {
		var dirtyWorkspaces = m_workspaces.Values.Where(ws => ws.IsModified).ToList();
		if (dirtyWorkspaces.Count == 0 && CollectDirtyTools().Count == 0) return true;

		var result = await new MessageModal(new ModalConfig(
			"Unsaved Changes",
			"The build packs the files on disk, so unsaved changes won't be included. Save everything before building?",
			ModalButtons.OkNoCancel,
			OkLabel: "Save All"
		)).ShowDialog<bool?>(owner);
		if (result is null) return false;
		if (result is false) return true;

		foreach (var ws in dirtyWorkspaces)
			if (!await ws.Save()) return false;
		if (m_dockFactory.GenericEditorVm is { IsDirty: true } generic) await generic.SaveCommand.ExecuteAsync(null);
		if (m_dockFactory.SchemaEditorVm is { IsDirty: true } schema) await schema.SaveCommand.ExecuteAsync(null);
		return true;
	}

	[RelayCommand(CanExecute = nameof(CanCompileGameRelease))]
	private Task CompileGameDevelopment() => CompileGame("RelWithDebInfo");

	[RelayCommand(CanExecute = nameof(CanCompileGameRelease))]
	private Task CompileGameRelease() => CompileGame("Release");

	/**
	 * @brief Builds a shippable game into `<project>/build` from the SDK's player and the project's assets
	 *
	 * Nothing is compiled here; the name is historical. The steps, each a row in the loader:
	 * clean the output (keeping `saveData`), copy the SDK binaries, copy enabled extensions into
	 * `extensions/`, bake `config://` into `configs.pak`, copy baked lighting and shader caches, then for
	 * every asset database stage its files, bake every node with ToastEngine::BakeAsset and pack it into
	 * `<db>.pak`, write `game.db` listing the paks and each extension's dependencies, mark a development
	 * build with `development.json` so it can be debugged, and
	 * finally run the steps extensions added with IEditorHost.AddBuildStep().
	 *
	 * Needs an SDK that has `packer` and a `player*` binary; otherwise it logs an error and stops.
	 * @param gameConfig "RelWithDebInfo" keeps `.pdb` files, "Release" drops them
	 * @return Completes when the loader closes
	 */
	private async Task CompileGame(string gameConfig) {
		if (App.MainWindow is not { } owner) return;
		if (!ProjectContext.IsInitialized) return;

		// a "runtime only" SDK has neither the packer nor the player, so there's nothing to build with
		var sdkBin = ToastEngine.SdkPath;
		var exeExt = OperatingSystem.IsWindows() ? ".exe" : "";
		var packerBin = Path.Combine(sdkBin, $"packer{exeExt}");
		if (!File.Exists(packerBin) || !Directory.EnumerateFiles(sdkBin, $"player*").Any()) {
			Log.Error($"Cannot build the game: the SDK ({ToastEngine.SdkPath}) has no player or packer, pick a full SDK in Manage SDKs");
			return;
		}
		if (!await SaveBeforeBuild(owner)) return;

		var withSymbols = gameConfig != "Release";
		var outputDir = Path.GetFullPath(Path.Combine(ProjectContext.ProjectPath, "build"));
		var stageRoot = Path.GetFullPath(Path.Combine(ProjectContext.ProjectPath, ".toast", "pack_stage"));
		Directory.CreateDirectory(outputDir);

		Log.InvalidateBacktraceCache();

		// the SDK carries tools and a dummy extension that a player never needs. Symbols ship only in the
		// development build, and dotfiles never. Everything below copies through Ships() so this is the single filter
		var notShipped = new[] { "packer", "unpacker", "pack_viewer", "reflection_generator", "com_toast_dummy", "toast-dap" };
		bool Ships(string file) {
			var name = Path.GetFileName(file);
			// dotfiles (.clang-format and the like, left in an SDK built from source) are never game files
			if (name.StartsWith('.')) return false;
			if (notShipped.Any(n => name.StartsWith(n, StringComparison.OrdinalIgnoreCase))) return false;
			return withSymbols || !name.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase);
		}

		async Task CopyEngine(Action<string> log) {
			// a shipped game starts log_server from its own folder; without it nothing the game logs is kept
			if (!File.Exists(Path.Combine(sdkBin, $"log_server{exeExt}")))
				Log.Warn($"the SDK ({sdkBin}) has no log_server{exeExt}, so the exported game won't keep logs");
			await Task.Run(() => {
				// an SDK keeps its symbols in pdb/, a game has them next to the DLLs
				var symbols = Path.Combine(sdkBin, "pdb");
				foreach (var file in Directory.EnumerateFiles(sdkBin).Concat(Directory.Exists(symbols) ? Directory.EnumerateFiles(symbols) : [])) {
					if (!Ships(file)) continue;
					log($"  copy {Path.GetFileName(file)}");
					File.Copy(file, Path.Combine(outputDir, Path.GetFileName(file)), true);
				}
			});
		}

		// extensions that ship: loaded, enabled, not the editor extension itself, and with a built bin/.
		// They all share one extensions/ folder, so two extensions shipping the same relative file with
		// different bytes is an error rather than a silent overwrite. crash_reporter.exe is the exception:
		// it goes next to the player
		var shipped = ExtensionList.Read()
			.Where(e => e.Loaded && e.Enabled && e.Id != Ext.Editor && Directory.Exists(Path.Combine(e.Install, "bin")))
			.ToList();

		async Task CopyExtensions(Action<string> log) {
			await Task.Run(() => {
				var root = Path.Combine(outputDir, "extensions");
				if (Directory.Exists(root)) Directory.Delete(root, true);
				Directory.CreateDirectory(root);
				foreach (var extension in shipped) {
					log($"  extension {extension.Name} ({extension.Id})");
					var bin = Path.Combine(extension.Install, "bin");
					foreach (var file in Directory.EnumerateFiles(bin, "*", SearchOption.AllDirectories)) {
						if (!Ships(file)) continue;
						if (string.Equals(Path.GetRelativePath(bin, file), "crash_reporter.exe", StringComparison.OrdinalIgnoreCase)) {
							File.Copy(file, Path.Combine(outputDir, "crash_reporter.exe"), true);
							continue;
						}
						var target = Path.Combine(root, Path.GetRelativePath(bin, file));
						if (File.Exists(target) && !File.ReadAllBytes(target).AsSpan().SequenceEqual(File.ReadAllBytes(file)))
							throw new Exception($"extension {extension.Id} ships {Path.GetRelativePath(bin, file)}, which another extension ships with other content");
						Directory.CreateDirectory(Path.GetDirectoryName(target)!);
						File.Copy(file, target, true);
					}
				}
			});
		}

		// each extension's dependencies.json ({"ids": [...]}) goes into game.db as a JSON array string
		List<(string Id, string Dependencies)> ShippedDependencies() {
			var result = new List<(string, string)>();
			foreach (var extension in shipped) {
				var ids = new List<string>();
				var file = Path.Combine(extension.Install, "dependencies.json");
				if (File.Exists(file)) {
					using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(file));
					if (json.RootElement.TryGetProperty("ids", out var list))
						ids.AddRange(list.EnumerateArray().Select(e => e.GetString() ?? "").Where(s => s.Length > 0));
				}
				result.Add((extension.Id, System.Text.Json.JsonSerializer.Serialize(ids)));
			}
			return result;
		}

		// an extension folder can hold several .toast files; the manifest is the one with an `id =` line
		string? ManifestOf(string install) =>
			Directory.EnumerateFiles(install, "*.toast")
				.FirstOrDefault(f => System.Text.RegularExpressions.Regex.IsMatch(File.ReadAllText(f), @"(?m)^\s*id\s*="));

		// runs `packer <stage> <pak>` from the project folder and streams its output into the loader
		async Task Pack(Action<string> log, string stageDir, string pakOut, string what) {
			log($"  packing → {Path.GetFileName(pakOut)}");
			await Task.Run(() => {
				using var proc = new Process();
				proc.StartInfo = new ProcessStartInfo {
					FileName = packerBin,
					Arguments = $"\"{stageDir}\" \"{pakOut}\"",
					WorkingDirectory = ProjectContext.ProjectPath,
					UseShellExecute = false,
					CreateNoWindow = true
				};
				var exitCode = TerminalReader.Run(proc, log);
				if (exitCode != 0)
					throw new Exception($"packer exited with code {exitCode} for {what}");
			});
		}

		// configs.pak: the project's config/ folder baked against its .toast manifest, plus each shipped
		// extension's manifest renamed to <id>.toast under extensions/
		async Task CookConfigs(Action<string> log) {
			var configDir = Path.Combine(ProjectContext.ProjectPath, "config");
			var toastFile = Directory.EnumerateFiles(ProjectContext.ProjectPath, "*.toast").FirstOrDefault() ?? "";
			var stageDir = Path.Combine(stageRoot, "configs");
			if (Directory.Exists(stageDir)) Directory.Delete(stageDir, true);

			log("  baking config://");
			if (!await Task.Run(() => ToastSettings.Cook(configDir, toastFile, stageDir)))
				throw new Exception("could not bake the config files; the log says which one");

			var manifests = Path.Combine(stageDir, "extensions");
			Directory.CreateDirectory(manifests);
			foreach (var extension in shipped) {
				var manifest = ManifestOf(extension.Install) ?? throw new Exception($"extension {extension.Id} has no manifest");
				log($"  manifest {extension.Id}");
				File.Copy(manifest, Path.Combine(manifests, extension.Id + ".toast"), true);
			}

			await Pack(log, stageDir, Path.Combine(outputDir, "configs.pak"), "configs");
		}

		// baked lighting and shaders live in cache and never reach a pak
		async Task CopyBakedLighting(Action<string> log) {
			foreach (var dir in new[] { "irradiance", "probes", "shaders" }) {
				var src = Path.Combine(ProjectContext.EngineCachePath, dir);
				if (!Directory.Exists(src)) continue;

				var dest = Path.Combine(outputDir, "cache", dir);
				Directory.CreateDirectory(dest);
				foreach (var file in Directory.EnumerateFiles(src)) {
					log($"  copy cache/{dir}/{Path.GetFileName(file)}");
					await Task.Run(() => File.Copy(file, Path.Combine(dest, Path.GetFileName(file)), true));
				}
			}
		}

		// one pak per asset database. Stage a clean copy of every source folder (minus .meta and .d.lua
		// stubs, and with read-only cleared because git-lfs locks leave files read-only), then overwrite
		// each .tnode in the stage with the engine's baked binary form, then pack the stage
		async Task BakeAndPack(Action<string> log, string dbName, IReadOnlyList<(string Prefix, string Folder)> sources) {
			var stageDir = Path.Combine(stageRoot, dbName);
			if (Directory.Exists(stageDir)) {
				foreach (var f in Directory.EnumerateFiles(stageDir, "*", SearchOption.AllDirectories))
					File.SetAttributes(f, FileAttributes.Normal);
				Directory.Delete(stageDir, true);
			}
			Directory.CreateDirectory(stageDir);

			log($"  staging {dbName}/ ...");
			await Task.Run(() => {
				foreach (var (prefix, folder) in sources) {
					if (!Directory.Exists(folder)) continue;
					foreach (var srcFile in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)) {
						var rel = Path.GetRelativePath(folder, srcFile);
						if (rel.EndsWith(".meta", StringComparison.OrdinalIgnoreCase) || rel.EndsWith(".d.lua", StringComparison.OrdinalIgnoreCase))
							continue;
						var dest = Path.Combine(stageDir, prefix, rel);
						Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
						File.Copy(srcFile, dest, true);
						File.SetAttributes(dest, File.GetAttributes(dest) & ~FileAttributes.ReadOnly);
					}
				}
			});

			log($"  baking nodes in {dbName}/ ...");
			foreach (var node in AssetStore.ListByType("node").Where(n => n.Db == dbName)) {
				var dest = Path.Combine(stageDir, node.Path.Replace('/', Path.DirectorySeparatorChar));
				Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
				log($"    bake {node.Path}");
				if (!await Task.Run(() => ToastEngine.BakeAsset(node.Uid, dest)))
					throw new Exception($"could not bake node {node.Virtual}");
			}

			await Pack(log, stageDir, Path.Combine(outputDir, $"{dbName}.pak"), dbName);
		}

		AssetDatabase.RebuildAssetDatabase();

		// output is this build only so old leftovers do not ship and saveData stays
		async Task CleanOutput(Action<string> log) {
			await Task.Run(() => {
				foreach (var entry in Directory.EnumerateFileSystemEntries(outputDir)) {
					if (string.Equals(Path.GetFileName(entry), "saveData", StringComparison.OrdinalIgnoreCase)) continue;
					log($"  remove {Path.GetFileName(entry)}");
					if (Directory.Exists(entry)) {
						foreach (var f in Directory.EnumerateFiles(entry, "*", SearchOption.AllDirectories))
							File.SetAttributes(f, FileAttributes.Normal);
						Directory.Delete(entry, true);
					} else {
						File.SetAttributes(entry, FileAttributes.Normal);
						File.Delete(entry);
					}
				}
			});
		}

		// fixed steps first, then one bake-and-pack per project database, then core:// (the core folder
		// plus its mounts, each under its own prefix), and game.db last since it lists every pak
		var tasks = new List<LoaderTask> {
			LoaderTask.Do("clean the output", CleanOutput),
			LoaderTask.Do("copy the engine", CopyEngine),
			LoaderTask.Do("copy the extensions", CopyExtensions),
			LoaderTask.Do("bake configs", CookConfigs),
			LoaderTask.Do("copy baked lighting and shaders", CopyBakedLighting)
		};

		var paks = new List<(string Db, string File)>();
		foreach (var db in ProjectContext.Databases) {
			var dbSource = Path.Combine(ProjectContext.ProjectPath, db);
			var dbCapture = db;
			paks.Add((db, $"{db}.pak"));
			tasks.Add(LoaderTask.Do($"bake & pack {db}://", log => BakeAndPack(log, dbCapture, [("", dbSource)])));
		}

		paks.Add((AssetStore.CoreDb, $"{AssetStore.CoreDb}.pak"));
		tasks.Add(LoaderTask.Do("bake & pack core://", log => BakeAndPack(log, AssetStore.CoreDb,
			ProjectContext.CoreMounts.Select(m => (m.Name, m.Folder)).Prepend(("", ProjectContext.CorePath)).ToList())));

		tasks.Add(LoaderTask.Do("write game.db", async log => {
			// the packer writes nothing for an empty folder (a game with no core:// assets, say), and the
			// player refuses a game.db that lists a pak it can't find, so only the written paks are listed
			var path = Path.Combine(outputDir, AssetStore.RuntimeDatabaseName);
			var written = paks.Where(p => File.Exists(Path.Combine(outputDir, p.File))).ToList();
			foreach (var (db, _) in paks.Except(written))
				log($"  {db}:// had nothing to pack, so game.db doesn't list it");
			await Task.Run(() => AssetStore.ExportRuntimeDatabase(path, written, ShippedDependencies()));
			log($"  wrote {AssetStore.RuntimeDatabaseName} ({written.Count} pak(s))");
		}));

		// the player only lets a debugger in if this file is there
		if (withSymbols) {
			tasks.Add(LoaderTask.Do("mark as a development build", async log => {
				var id = ProjectContext.ReadProjectId();
				if (id.Length == 0) {
					log("  the project has no id in its .toast file, so this build can't be debugged");
					return;
				}
				await File.WriteAllTextAsync(Path.Combine(outputDir, "development.json"),
					System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string> { ["project"] = id }));
				log("  wrote development.json");
			}));
		}

		// last, so a step sees the game exactly as it ships
		foreach (var (name, run) in EditorExtensionManager.Instance.BuildSteps)
			tasks.Add(LoaderTask.Do(name, log => run(new GameBuild(outputDir, !withSymbols, log))));

		var vm = new LoaderViewModel(tasks);
		await new SimpleLoaderWindow(vm).ShowDialog(owner);
	}
}
