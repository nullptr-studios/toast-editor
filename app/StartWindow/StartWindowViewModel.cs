/**
 * @file StartWindowViewModel.cs
 * @author Xein
 * @date 26 May 2026
 * @brief Start window logic: the project list, update checks and launching a project
 * @ingroup editor_start
 */

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using editor.Assets;
using editor.Components.Modals;
using editor.Engine;
using editor.Install;
using Lucide.Avalonia;
using editor.Components.Elements;

namespace editor.StartWindow;

/**
 * @brief Backs the start window and owns the path from "pick a project" to the loading splash
 *
 * App creates one at startup. With a `.toast` argument it calls
 * LaunchProject() straight away and no start window is shown.
 *
 * Opening a project (LaunchProject()) does this, in order:
 *
 * 1. Refuses if no SDK is selected (SdkManager.CurrentPath is null).
 * 2. Moves the project to the top of the recent list and saves it.
 * 3. Initializes ProjectContext with the project folder and the SDK's `assets` folder (the `core://` database).
 * 4. Builds the loader task list shown on the splash: `git init`, `git add .`
 *    and an initial commit when the folder has no `.git`; then the asset
 *    checks (missing files, missing artwork, metas, asset database rebuild,
 *    artwork hashes and changes, thumbnails, Lua definitions); then
 *    "Start engine", with one "Compile <extension>" row reserved per extension from
 *    ToastEngine.PlanBuilds().
 * 5. Replaces the main window with SplashLoaderWindow and closes this one.
 *
 * The first time the window loads it also checks for an editor update and,
 * if there isn't one, for a newer SDK (or for any SDK when none is installed).
 *
 * @mainthread
 * @see @ref editor_start
 * @ingroup editor_start
 */
public partial class StartWindowViewModel : ViewModelBase {
	private static readonly string ToastPath = BuildInfo.ToastPath;

	private readonly ProjectList m_projectList = ProjectList.LoadList();

	[ObservableProperty] private string m_searchText = "";
	private Window? m_window;
	private bool m_updateChecked;

	public StartWindowViewModel() {
		Projects.CollectionChanged += (_, _) => RebuildFilteredProjects();
		SdkManager.Changed += () => OnPropertyChanged(nameof(SdkLabel));
		RebuildFilteredProjects();
	}

	public string SdkLabel => SdkManager.Label;

	/**
	 * @brief `ManageSdksCommand`: opens the Manage SDKs dialog and refreshes the label after
	 * @param owner  Start window
	 * @return Task that finishes when the dialog closes
	 */
	[RelayCommand]
	public async Task ManageSdks(Window owner) {
		await new SdkManagerWindow().ShowDialog(owner);
		OnPropertyChanged(nameof(SdkLabel));
	}

	/**
	 * @brief Offers a newer SDK, or the first SDK when none is installed, then downloads and selects it
	 *
	 * Skipped while a custom SDK is in use and when the window has already
	 * closed. "Later" does nothing; you'll be asked again next start.
	 *
	 * @param owner  Start window
	 * @return Task that finishes when the prompt and download are done
	 */
	private async Task CheckForSdkUpdate(Window owner) {
		var release = await SdkManager.CheckForUpdateAsync();
		if (release is null || !owner.IsVisible) return;

		var current = SdkManager.CurrentVersion;
		var modal = new MessageModal(new ModalConfig(
			current is null ? "No SDK installed" : "SDK update available",
			current is null
				? $"Toast Engine v{release.Version} is available, the editor needs an SDK to open projects."
				: $"Toast Engine SDK v{release.Version} is available, you are on v{current}.",
			ModalButtons.OkCancel,
			LucideIconKind.Download,
			new SolidColorBrush(Color.Parse("#4a9eff")),
			current is null ? "Download" : "Update",
			CancelLabel: "Later"
		));
		if (await modal.ShowDialog<bool?>(owner) != true) return;

		var popup = new LoadingPopup($"Downloading Toast Engine v{release.Version}...");
		popup.Show(owner);
		try {
			await SdkManager.InstallAsync(release, new Progress<double>(p =>
				popup.SetText($"Downloading Toast Engine v{release.Version}... {p:P0}")));
			SdkManager.Select(release.Version);
			popup.Close();
		} catch (Exception e) {
			popup.Close();
			await App.Modals.ShowError("SDK download failed", e.Message);
		}
	}

	/**
	 * @brief Runs once per session: offers an editor update, or falls through to CheckForSdkUpdate()
	 *
	 * The SDK check only runs when there's no editor update to offer. If you
	 * pick "Later" on the editor update, the SDK isn't checked this session.
	 *
	 * @param owner  Start window
	 * @return Task that finishes when the checks are done
	 */
	private async Task CheckForUpdate(Window owner) {
		if (m_updateChecked) return;
		m_updateChecked = true;

		var info = await Updater.CheckAsync();
		if (info is null || !owner.IsVisible) {
			await CheckForSdkUpdate(owner);
			return;
		}

		var modal = new MessageModal(new ModalConfig(
			"Update available",
			$"Toast Editor {BuildInfo.DisplayName(info.Name)} is out, you are on {BuildInfo.DisplayName(BuildInfo.ReleaseName!)}.\n" +
			"Updating will restart the editor.",
			ModalButtons.OkCancel,
			LucideIconKind.Download,
			new SolidColorBrush(Color.Parse("#4a9eff")),
			"Update",
			CancelLabel: "Later"
		));
		if (await modal.ShowDialog<bool?>(owner) != true) return;

		var popup = new LoadingPopup($"Downloading Toast Editor {BuildInfo.DisplayName(info.Name)}...");
		popup.Show(owner);
		try {
			await Updater.ApplyAsync(info, new Progress<double>(p =>
				popup.SetText($"Downloading Toast Editor {BuildInfo.DisplayName(info.Name)}... {p:P0}")));
		} catch (Exception e) {
			popup.Close();
			await App.Modals.ShowError("Update failed", e.Message);
		}
	}

	public ObservableCollection<ProjectListItem> Projects => m_projectList.Projects;

	public ObservableCollection<ProjectListItem> FilteredProjects { get; } = [];

	public void SaveProjects() {
		m_projectList.SaveList();
	}

	public void ResetSearch() {
		SearchText = "";
	}

	/**
	 * @brief Generated-property hook: refilters when the search text changes
	 * @param value  New text
	 */
	partial void OnSearchTextChanged(string value) {
		RebuildFilteredProjects();
	}

	private void RebuildFilteredProjects() {
		FilteredProjects.Clear();

		var matches = string.IsNullOrWhiteSpace(SearchText)
			? Projects
			: Projects.Where(p => FuzzyMatcher.Matches(p.Title, SearchText));

		foreach (var project in matches) FilteredProjects.Add(project);
	}

	/**
	 * @brief Called by the window on load, stores it and starts the update checks in the background
	 * @param window  The start window
	 */
	public void SetWindow(Window window) {
		m_window = window;
		_ = CheckForUpdate(window);
	}

	/**
	 * @brief Opens a project: records it, prepares the asset database and starts the engine behind the splash
	 *
	 * See the class description for the full step list. Only one project can be
	 * open per editor process; ProjectContext is initialized once and never reset.
	 *
	 * @param projectPath   `.toast` file, or a project folder
	 * @param parentWindow  Window to close once the splash is shown; null when launched from the command line
	 */
	internal void LaunchProject(string projectPath, Window? parentWindow) {
		if (SdkManager.CurrentPath is null) {
			_ = App.Modals.ShowError("No SDK", "Pick or download an engine SDK with Manage SDKs before opening a project.");
			return;
		}

		// Record the open first, so the project shows at the top of the list next
		// time even if loading below fails.
		m_projectList.Upsert(projectPath);
		m_projectList.SaveList();

		var projectDir = Directory.Exists(projectPath) ? projectPath : Path.GetDirectoryName(projectPath)!;
		var corePath = Path.Combine(ToastEngine.SdkPath, "assets");

		if (!ProjectContext.IsInitialized)
			ProjectContext.Initialize(projectDir, corePath);

		// Build the splash's task list. Order matters: git first so the initial
		// commit captures the untouched template; then the asset passes, where
		// metas must exist before the database rebuild reads them, and artwork
		// hashes must be synced before change detection compares against them.
		// Heavy passes run on the thread pool; each task's log callback feeds
		// the splash.
		var hasGit = Directory.Exists(Path.Combine(projectDir, ".git"));
		LoaderViewModel? vm = null;
		var tasks = new List<LoaderTask>();

		if (!hasGit) {
			tasks.Add(LoaderTask.Run("git init", "git", "init"));
			tasks.Add(LoaderTask.Run("git add .", "git", "add ."));
			tasks.Add(LoaderTask.Run("git commit", "git",
				"commit -m \"Initial commit\" --author \"nullptr Studios <toast-engine@nullptr.es>\""));
		}

		tasks.Add(LoaderTask.Do("Check for missing files", AssetDatabase.RelocateMissingAssets));
		tasks.Add(LoaderTask.Do("Check for missing artwork", AssetDatabase.RelocateMissingArtwork));

		tasks.Add(LoaderTask.Do("Generate missing metadata",
			async log => { await Task.Run(() => AssetDatabase.GenerateMissingMetas(log)); }));

		tasks.Add(LoaderTask.Do("Generate asset database", async log => {
			await Task.Run(() => AssetDatabase.RebuildAssetDatabase(false));
			log(
				$"Synced asset database from .meta files ({string.Join(", ", ProjectContext.Databases.Select(db => db + "://"))}, core://)");
		}));

		tasks.Add(LoaderTask.Do("Sync artwork database",
			async log => { await Task.Run(() => AssetDatabase.SyncArtworkHashes(log)); }));

		tasks.Add(LoaderTask.Do("Check for artwork changes", AssetDatabase.CheckArtworkChanges));

		tasks.Add(LoaderTask.Do("Generate missing thumbnails",
			async log => { await Task.Run(() => AssetDatabase.GenerateMissingThumbnails(log)); }));

		tasks.Add(LoaderTask.Do("Sync lua definitions", async log => {
			ProjectContext.SyncLuaDefinitions(log);
			await Task.CompletedTask;
		}));

		// Engine start is last. It waits for one render pass on the UI thread
		// first, so the splash is painted before the ToastEngine constructor runs.
		// EngineTaskTracker routes the engine's extension compile progress into the
		// reserved "Compile ..." rows. Thumbnails that need the renderer are
		// retried in the background once the engine reports ready (polled every
		// 500 ms, giving up after 600 tries, so 5 minutes).
		Dictionary<string, LoaderViewModel.ExternalTask> compiles = [];
		var startEngine = LoaderTask.Do("Start engine", async log => {
			await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
			using (EngineTaskTracker.Attach(vm!, compiles)) {
				_ = new ToastEngine(projectPath);
			}

			_ = Task.Run(async () => {
				for (var i = 0; i < 600 && !ToastEngine.IsEngineReady; i++) await Task.Delay(500);
				if (ToastEngine.IsEngineReady) AssetDatabase.GenerateMissingThumbnails(message => Log.Info(message));
			});
		});
		tasks.Add(startEngine);

		vm = new LoaderViewModel(tasks);
		// extensions are planned up front so the total never moves
		var plan = ToastEngine.PlanBuilds(projectPath);
		var reserved = vm.Reserve(startEngine, plan.Select(p => $"Compile {p.Name}").ToList());
		for (var i = 0; i < plan.Count; i++) compiles[plan[i].Id] = reserved[i];

		// The splash becomes the main window before the start window closes;
		// ShutdownMode is OnMainWindowClose, so the order keeps the app alive.
		var desktop = (IClassicDesktopStyleApplicationLifetime)Application.Current!.ApplicationLifetime!;
		desktop.MainWindow = new SplashLoaderWindow(vm);
		desktop.MainWindow.Show();
		parentWindow?.Close();
	}

	/**
	 * @brief Opens a recent project, or, if its manifest is gone, says so and removes the row
	 * @param projectPath   Manifest path from the list
	 * @param parentWindow  Start window
	 * @return Task that finishes once the launch has started or the row is handled
	 */
	private async Task LaunchProjectFromList(string projectPath, Window parentWindow) {
		if (!File.Exists(projectPath)) {
			var projectToRemove = m_projectList.Projects.FirstOrDefault(p => p.Path == projectPath);
			if (projectToRemove.Path == null) return;

			var modal = new MessageModal(new ModalConfig(
				$"Project {projectToRemove.Title} not found",
				$"Project was not found at directory {projectPath}, it will be removed from the list. If this is a mistake, add it back again with the \"Open Project\" button.",
				Icon: LucideIconKind.CircleAlert,
				IconColor: Application.Current!.TryGetResource("Yellow", null, out var r) ? r as SolidColorBrush : null
			));

			await modal.ShowDialog(m_window!);
			await RemoveProject(projectToRemove);

			return;
		}

		LaunchProject(projectPath, parentWindow);
	}

	/**
	 * @brief `OpenProjectCommand`: the Open project button, picks a `.toast` file and launches it
	 * @param parentWindow  Start window
	 * @return Task that finishes after the picker closes
	 */
	[RelayCommand]
	public async Task OpenProject(Window parentWindow) {
		var topLevel = TopLevel.GetTopLevel(parentWindow);
		var files = await topLevel!.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions {
			Title = "Open Project",
			AllowMultiple = false,
			FileTypeFilter = [
				new FilePickerFileType("Toast Engine Project") {
					Patterns = ["*.toast"]
				}
			]
		});

		if (files.Count > 0) {
			var projectPath = files[0].Path.LocalPath;
			LaunchProject(projectPath, parentWindow);
		}
	}

	/**
	 * @brief `NewProjectCommand`: the New project button, shows NewProjectWindow and opens the result
	 * @param parentWindow  Start window
	 * @return Task that finishes after the dialog closes
	 */
	[RelayCommand]
	public async Task NewProject(Window parentWindow) {
		var dialog = new NewProjectWindow {
			WindowStartupLocation = WindowStartupLocation.CenterOwner
		};
		var result = await dialog.ShowDialog<bool>(parentWindow);

		if (result) LaunchProject(dialog.ProjectPath, parentWindow);
	}

	/**
	 * @brief `OpenProjectFromListCommand`: double-click or Enter on a row
	 * @param item  Row to open
	 * @return Task that finishes once the launch has started
	 */
	[RelayCommand]
	private async Task OpenProjectFromList(ProjectListItem item) {
		if (m_window != null) await LaunchProjectFromList(item.Path, m_window);
	}

	/**
	 * @brief `RemoveProjectCommand`: the row's remove button or Delete; confirms, then drops the row
	 *
	 * Files aren't touched. The list is saved when the window closes or a project is opened.
	 *
	 * @param item  Row to remove
	 * @return Task that finishes after the confirm
	 */
	[RelayCommand]
	public async Task RemoveProject(ProjectListItem item) {
		var confirmed = await App.Modals.ShowConfirm("Remove Project",
			$"Remove \"{item.Title}\" from the list? This won't delete any files.");
		if (!confirmed) return;

		m_projectList.Projects.Remove(item);
	}
}
