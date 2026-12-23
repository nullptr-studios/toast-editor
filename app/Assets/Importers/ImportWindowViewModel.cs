/**
 * @file ImportWindowViewModel.cs
 * @author Xein
 * @date 05 Jun 2026
 * @brief Logic of the full import window: the artwork tree, its checkboxes and the import run
 * @ingroup editor_assets
 */

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using editor.Components.Elements;
using editor.Components.Modals;
using editor.Engine;

namespace editor.Assets.Importers;

/**
 * @brief A row of the import tree (file or folder) with a three-state checkbox
 * @ingroup editor_assets
 * @mainthread
 */
public abstract partial class ImportNodeViewModel : ViewModelBase {
	[ObservableProperty] private string m_fullPath = string.Empty;
	[ObservableProperty] private bool m_isEnabled = true;
	[ObservableProperty] private bool m_isExpanded = true;
	[ObservableProperty] private bool m_isReadOnly;

	private bool? m_isSelected = false;
	[ObservableProperty] private bool m_isVisible = true;
	[ObservableProperty] private string m_name = string.Empty;
	[ObservableProperty] private IReadOnlyList<TextSegment> m_nameSegments = [];

	/**
	 * @brief Sets path and name
	 * @param path    Path
	 * @param parent  Parent folder, or null for the root
	 */
	protected ImportNodeViewModel(string path, ImportFolderViewModel? parent) {
		FullPath = Path.GetFullPath(path);
		Name = Path.GetFileName(path);
		Parent = parent;
		m_nameSegments = [new TextSegment(Name, false)];
	}

	public bool? IsSelected {
		get => m_isSelected;
		set {
			if (SetProperty(ref m_isSelected, value)) OnSelectionChanged(value);
		}
	}

	public ImportFolderViewModel? Parent { get; }

	public virtual bool ShowChip => false;
	public virtual string ChipText => string.Empty;
	public virtual string ChipColor => string.Empty;

	public virtual bool IsImportedFile => false;

	public virtual Action? SelectionChangedCallback { get; set; }

	/**
	 * @brief Reacts to a user change of #IsSelected
	 * @param value  New state
	 */
	protected virtual void OnSelectionChanged(bool? value) { }

	public virtual void ToggleSelection() {
		if (!IsEnabled || IsReadOnly) return;
		IsSelected = IsSelected != true;
	}

	/**
	 * @brief Sets #IsSelected without running OnSelectionChanged(), for state computed from children
	 * @param value  New state
	 */
	public void UpdateSelectionSilently(bool? value) {
		SetProperty(ref m_isSelected, value, nameof(IsSelected));
	}

	/**
	 * @brief Applies the search box
	 * @param filter  Fuzzy filter text
	 */
	public abstract void ApplyFilter(string filter);

	/**
	 * @brief Updates `NameSegments` for highlighting
	 * @param filter  Filter text
	 */
	protected void BuildNameSegments(string filter) {
		if (string.IsNullOrEmpty(filter)) {
			NameSegments = [new TextSegment(Name, false)];
			return;
		}

		NameSegments = FuzzyMatcher.Segments(Name, filter) ?? [new TextSegment(Name, false)];
	}
}

/**
 * @brief A file in the import tree
 *
 * Already-imported files start unchecked and are hidden unless "show
 * imported" is on; checking one reimports it. Files no importer takes are
 * disabled. Others restore their last checkbox state.
 *
 * @ingroup editor_assets
 */
public class ImportFileViewModel : ImportNodeViewModel {
	private readonly string m_chipColor;
	private readonly string m_chipText;

	/**
	 * @brief Builds the row
	 * @param path               File path
	 * @param parent             Folder
	 * @param allowedExtensions  Extensions some importer takes
	 * @param importedFiles      Files already in the artwork database
	 * @param importers          Importers, for the chip
	 * @param state              Saved checkbox state
	 */
	public ImportFileViewModel(
		string path, ImportFolderViewModel? parent,
		List<string> allowedExtensions, HashSet<string> importedFiles,
		List<IAssetImporter> importers, ImportTreeState state)
		: base(path, parent) {
		var ext = Path.GetExtension(path).ToLowerInvariant();

		if (importedFiles.Contains(path) || importedFiles.Contains(FullPath)) {
			IsImported = true;
			IsSelected = false;
		} else if (!allowedExtensions.Contains(ext)) {
			IsEnabled = false;
			IsSelected = false;
		} else {
			var saved = state.GetFileSelected(FullPath);
			IsSelected = saved ?? false;
		}

		var matchedImporter = importers.FirstOrDefault(i => i.CanHandle(path));
		if (matchedImporter != null) {
			var outputType = matchedImporter.PrimaryOutputType;
			m_chipText = outputType.ChipText;
			m_chipColor = outputType.ChipColor;
		} else {
			m_chipText = string.Empty;
			m_chipColor = string.Empty;
		}
	}

	public bool IsImported { get; }

	public override bool IsImportedFile => IsImported;

	public override bool ShowChip => !string.IsNullOrEmpty(m_chipText);
	public override string ChipText => m_chipText;
	public override string ChipColor => m_chipColor;

	public override Action? SelectionChangedCallback { get; set; }

	/**
	 * @brief Updates the parent's mixed state and notifies the window
	 * @param value  New state
	 */
	protected override void OnSelectionChanged(bool? value) {
		Parent?.UpdateSelectionFromChildren();
		SelectionChangedCallback?.Invoke();
	}

	/**
	 * @brief Shows the row when it matches; imported files only with @p showImported
	 * @param filter        Filter text
	 * @param showImported  Show imported files
	 */
	public void ApplyFilter(string filter, bool showImported) {
		if (IsImported)
			IsVisible = showImported && (string.IsNullOrWhiteSpace(filter) ||
				FuzzyMatcher.Matches(Name, filter));
		else
			IsVisible = string.IsNullOrWhiteSpace(filter) ||
				FuzzyMatcher.Matches(Name, filter);
		BuildNameSegments(filter);
	}

	/**
	 * @brief Filter with imported files hidden
	 * @param filter  Filter text
	 */
	public override void ApplyFilter(string filter) {
		ApplyFilter(filter, false);
	}
}

/**
 * @brief A folder in the import tree; its checkbox reflects and drives its children
 * @ingroup editor_assets
 */
public class ImportFolderViewModel : ImportNodeViewModel {
	private readonly ImportTreeState? m_state;

	private Action? m_selectionCallback;

	/**
	 * @brief Scans the folder recursively (folders first, then files) and restores its collapse state
	 * @param path               Folder path
	 * @param parent             Parent, or null for the artwork root
	 * @param allowedExtensions  Extensions some importer takes
	 * @param importedFiles      Files already imported
	 * @param importers          Importers
	 * @param state              Saved UI state
	 */
	public ImportFolderViewModel(
		string path, ImportFolderViewModel? parent,
		List<string> allowedExtensions, HashSet<string> importedFiles,
		List<IAssetImporter> importers, ImportTreeState state)
		: base(path, parent) {
		m_state = state;

		foreach (var dir in Directory.EnumerateDirectories(path))
			Children.Add(new ImportFolderViewModel(dir, this, allowedExtensions, importedFiles, importers, state));
		foreach (var file in Directory.EnumerateFiles(path))
			Children.Add(new ImportFileViewModel(file, this, allowedExtensions, importedFiles, importers, state));

		IsExpanded = !state.GetFolderCollapsed(FullPath);

		UpdateSelectionFromChildren();

		PropertyChanged += (_, e) => {
			if (e.PropertyName == nameof(IsExpanded))
				m_state?.SetFolderCollapsed(FullPath, !IsExpanded);
		};
	}

	public ObservableCollection<ImportNodeViewModel> Children { get; } = [];

	public override Action? SelectionChangedCallback {
		get => m_selectionCallback;
		set {
			m_selectionCallback = value;
			foreach (var child in Children)
				child.SelectionChangedCallback = value;
		}
	}

	public override void ToggleSelection() {
		if (!IsEnabled) return;
		var selectable = SelectableChildren().ToList();
		if (selectable.Count == 0) return;
		var allSelected = selectable.All(c => c.IsSelected == true);
		// Propagates down through the IsSelected setter.
		IsSelected = !allSelected;
	}

	/**
	 * @brief Pushes a checked or unchecked state to the children, then updates the parent; mixed does nothing
	 * @param value  New state
	 */
	protected override void OnSelectionChanged(bool? value) {
		if (value == null) return;
		foreach (var child in SelectableChildren())
			child.IsSelected = value;
		Parent?.UpdateSelectionFromChildren();
	}

	/**
	 * @brief Recomputes this folder's checkbox from its children and walks up to the root
	 *
	 * A folder with nothing selectable is disabled and unchecked. A folder
	 * whose selectable children are all checked but which also holds imported
	 * (unchecked) files shows as mixed, not checked.
	 */
	public void UpdateSelectionFromChildren() {
		var importedCount = Children.Count(c => c is ImportFileViewModel { IsImported: true });
		var selectableChildren = SelectableChildren().ToList();
		var hasSelectable = selectableChildren.Count > 0;
		var hasImported = importedCount > 0;

		if (!hasSelectable && !hasImported) {
			IsEnabled = false;
			UpdateSelectionSilently(false);
			Parent?.UpdateSelectionFromChildren();
			return;
		}

		if (!hasSelectable) {
			IsEnabled = false;
			UpdateSelectionSilently(false);
			Parent?.UpdateSelectionFromChildren();
			return;
		}

		IsEnabled = true;

		var allSelected = selectableChildren.All(c => c.IsSelected == true);
		var noneSelected = selectableChildren.All(c => c.IsSelected != true);

		bool? newState;
		if (allSelected && !hasImported)
			newState = true; // fully checked
		else if (allSelected)
			newState = null; // all selectable checked but imported items force partial
		else if (noneSelected)
			newState = false; // nothing selected
		else
			newState = null; // mixed

		UpdateSelectionSilently(newState);
		Parent?.UpdateSelectionFromChildren();
	}

	/**
	 * @brief Filters children; the folder shows when any child does or when its own name matches, and a matching folder opens
	 * @param filter        Filter text
	 * @param showImported  Show imported files
	 */
	public void ApplyFilter(string filter, bool showImported) {
		var anyVisible = false;
		foreach (var child in Children) {
			if (child is ImportFileViewModel fvm) fvm.ApplyFilter(filter, showImported);
			else if (child is ImportFolderViewModel dvm) dvm.ApplyFilter(filter, showImported);
			if (child.IsVisible) anyVisible = true;
		}

		if (string.IsNullOrWhiteSpace(filter)) {
			IsVisible = anyVisible;
		} else {
			IsVisible = anyVisible || FuzzyMatcher.Matches(Name, filter);
			if (IsVisible) IsExpanded = true;
		}

		BuildNameSegments(filter);
	}

	/**
	 * @brief Filter with imported files hidden
	 * @param filter  Filter text
	 */
	public override void ApplyFilter(string filter) {
		ApplyFilter(filter, false);
	}

	/**
	 * @brief Enabled, writable children that aren't imported files
	 * @return Children the checkbox drives
	 */
	private IEnumerable<ImportNodeViewModel> SelectableChildren() {
		return Children.Where(c => c.IsEnabled && c is not ImportFileViewModel { IsImported: true } && !c.IsReadOnly);
	}
}

/**
 * @brief The full import window
 *
 * Two modes. Tree mode lists everything under the project's `artwork/`
 * folder; checked new files are imported into the destination (optionally
 * mirroring their folder structure), checked imported files are reimported
 * in place. External mode imports one file from anywhere, copying it into
 * artwork first unless "Move to artwork" is off.
 *
 * @ingroup editor_assets
 * @mainthread
 */
public partial class ImportWindowViewModel : ViewModelBase {
	private readonly List<string> m_allowedExtensions;
	private readonly List<IAssetImporter> m_importers;
	private readonly ImportTreeState m_state;
	[ObservableProperty] private string m_artworkDestination = "artwork://";
	[ObservableProperty] private string m_externalSourcePath = string.Empty;

	[ObservableProperty] private bool m_isExternal;
	[ObservableProperty] private bool m_keepFolderStructure;
	[ObservableProperty] private string m_locationPath = "assets://";
	[ObservableProperty] private bool m_moveToArtwork = true;
	[ObservableProperty] private string m_searchText = string.Empty;
	[ObservableProperty] private bool m_showImported;

	private Window? m_window;

	/**
	 * @brief Builds the tree from `artwork/`
	 * @param destination  Destination folder, or null for `assets://`
	 */
	public ImportWindowViewModel(string? destination = null) {
		m_state = ImportTreeState.Load();
		if (destination is not null) m_locationPath = destination;

		m_importers = ImporterRegistry.CreateAll();
		m_allowedExtensions = [];
		foreach (var importer in m_importers)
			m_allowedExtensions.AddRange(importer.SupportedExtensions);

		if (!ProjectContext.IsInitialized) return;

		var importedFiles = LoadImportedFiles();

		var artworkPath = ProjectContext.ArtworkPath;
		if (Directory.Exists(artworkPath)) {
			var rootFolder = new ImportFolderViewModel(artworkPath, null, m_allowedExtensions, importedFiles, m_importers,
				m_state);
			rootFolder.SelectionChangedCallback = OnSelectionChangedInTree;
			ImportNodes.Add(rootFolder);
		}

		ApplyFilter();
		RebuildSettingsCards();
	}

	public ObservableCollection<ImportNodeViewModel> ImportNodes { get; } = [];
	public ObservableCollection<ImporterSettingsCardVM> SettingsCards { get; } = [];

	private void OnSelectionChangedInTree() {
		RebuildSettingsCards();
	}

	/**
	 * @brief Called when the window loads
	 * @param window  The window
	 */
	public void SetWindow(Window window) {
		m_window = window;
	}

	/**
	 * @brief Refilters
	 * @param value  Search text
	 */
	partial void OnSearchTextChanged(string value) {
		ApplyFilter();
	}

	/**
	 * @brief Refilters
	 * @param value  Show imported
	 */
	partial void OnShowImportedChanged(bool value) {
		ApplyFilter();
	}

	private void ApplyFilter() {
		foreach (var node in ImportNodes)
			if (node is ImportFolderViewModel folder) folder.ApplyFilter(SearchText, ShowImported);
			else if (node is ImportFileViewModel file) file.ApplyFilter(SearchText, ShowImported);
	}

	[RelayCommand]
	private void ToggleShowImported() {
		ShowImported = !ShowImported;
	}

	[RelayCommand]
	private void ExpandAll() {
		SetExpandedAll(ImportNodes, true);
	}

	[RelayCommand]
	private void CollapseAll() {
		var keepExpanded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		CollectSelectedParentPaths(ImportNodes, keepExpanded);
		SetExpandedAll(ImportNodes, false, keepExpanded);
	}

	/**
	 * @brief Collects the ancestors of every checked file
	 * @param nodes  Subtree
	 * @param paths  Receives folder paths
	 */
	private static void CollectSelectedParentPaths(IEnumerable<ImportNodeViewModel> nodes, HashSet<string> paths) {
		foreach (var node in nodes)
			if (node is ImportFileViewModel { IsSelected: true } file) {
				var parent = file.Parent;
				while (parent != null) {
					paths.Add(parent.FullPath);
					parent = parent.Parent;
				}
			} else if (node is ImportFolderViewModel folder) {
				CollectSelectedParentPaths(folder.Children, paths);
			}
	}

	/**
	 * @brief Sets IsExpanded on a subtree
	 * @param nodes         Subtree
	 * @param expanded      New state
	 * @param keepExpanded  Paths to leave alone, or null
	 */
	private static void SetExpandedAll(
		IEnumerable<ImportNodeViewModel> nodes, bool expanded,
		HashSet<string>? keepExpanded = null) {
		foreach (var node in nodes) {
			if (keepExpanded == null || !keepExpanded.Contains(node.FullPath))
				node.IsExpanded = expanded;
			if (node is ImportFolderViewModel folder)
				SetExpandedAll(folder.Children, expanded, keepExpanded);
		}
	}

	private void RebuildSettingsCards() {
		var selectedFiles = new List<string>();
		CollectSelectedFilePaths(ImportNodes, selectedFiles);
		SettingsCards.Clear();
		var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		foreach (var importer in m_importers) {
			if (!selectedFiles.Any(path => importer.CanHandle(path))) continue;

			foreach (var settingsImporter in importer.GetAllSettingsImporters())
				if (seenNames.Add(settingsImporter.DisplayName))
					SettingsCards.Add(new ImporterSettingsCardVM(settingsImporter, m_state));
		}
	}

	/**
	 * @brief Checked files that aren't imported yet
	 * @param nodes   Subtree
	 * @param result  Receives paths
	 */
	private static void CollectSelectedFilePaths(IEnumerable<ImportNodeViewModel> nodes, List<string> result) {
		foreach (var node in nodes)
			if (node is ImportFileViewModel { IsSelected: true, IsImported: false } file)
				result.Add(file.FullPath);
			else if (node is ImportFolderViewModel folder)
				CollectSelectedFilePaths(folder.Children, result);
	}

	/**
	 * @brief Extensions of checked new files (unused)
	 * @param nodes   Subtree
	 * @param result  Receives extensions
	 */
	private static void CollectSelectedExtensions(IEnumerable<ImportNodeViewModel> nodes, HashSet<string> result) {
		foreach (var node in nodes)
			if (node is ImportFileViewModel { IsSelected: true, IsImported: false } file)
				result.Add(Path.GetExtension(file.FullPath).ToLowerInvariant());
			else if (node is ImportFolderViewModel folder)
				CollectSelectedExtensions(folder.Children, result);
	}

	/**
	 * @brief Picks the destination folder
	 * @return Completes when the picker closes
	 */
	[RelayCommand]
	private async Task BrowseLocation() {
		if (m_window is null) return;
		var result = await AssetTreePicker.PickFolder(m_window);
		if (result is not null) LocationPath = result;
	}

	/**
	 * @brief Picks the external file, filtered to importable extensions
	 * @return Completes when the picker closes
	 */
	[RelayCommand]
	private async Task BrowseExternalSource() {
		if (m_window is null) return;
		var options = new FilePickerOpenOptions {
			Title = "Select artwork file",
			AllowMultiple = false,
			FileTypeFilter = [
				new FilePickerFileType("Artwork files") {
					Patterns = m_allowedExtensions.Select(ext => "*" + ext).ToList()
				},
				FilePickerFileTypes.All
			]
		};
		var files = await m_window.StorageProvider.OpenFilePickerAsync(options);
		if (files.Count > 0) ExternalSourcePath = files[0].TryGetLocalPath() ?? string.Empty;
	}

	/**
	 * @brief Picks the artwork folder for external files
	 * @return Completes when the picker closes
	 */
	[RelayCommand]
	private async Task BrowseArtworkDestination() {
		if (m_window is null) return;
		var result = await AssetTreePicker.PickArtworkFolder(m_window, "Select Artwork Destination");
		if (result is not null) ArtworkDestination = result;
	}

	/**
	 * @brief Runs the import for the current mode
	 * @return Completes when the progress window closes
	 */
	[RelayCommand]
	private async Task Import() {
		if (IsExternal)
			await ImportExternal();
		else
			await ImportFromTree();
	}

	/**
	 * @brief Imports the checked new files and reimports the checked imported ones, one progress task each
	 * @return Completes when the progress window closes
	 */
	private async Task ImportFromTree() {
		try {
			var destDir = ProjectContext.Resolve(LocationPath);
			Directory.CreateDirectory(destDir);
		} catch {
			/* ignore */
		}

		var (freshFiles, reimportFiles) = GetSelectedFiles(ImportNodes);
		if (freshFiles.Count == 0 && reimportFiles.Count == 0) return;

		var tasks = new List<LoaderTask>();

		// New files go to the destination, or with "keep folder structure" to
		// the same relative folder below it as below their deepest common folder.
		var baseDir = ProjectContext.Resolve(LocationPath);
		var commonDir = KeepFolderStructure ? CommonDirectory(freshFiles) : null;
		foreach (var file in freshFiles) {
			var fileDir = commonDir is null
				? baseDir
				: Path.GetFullPath(Path.Combine(baseDir, Path.GetRelativePath(commonDir, Path.GetDirectoryName(file)!)));
			tasks.Add(LoaderTask.DoWithProgress(
				Path.GetFileName(file),
				(log, progress) => ImportSingleFile(file, fileDir, log, progress)));
		}

		// Imported files reimport where their outputs already are; the
		// destination doesn't apply to them.
		foreach (var file in reimportFiles) {
			var sourceVirtual = ProjectContext.ToVirtual(file);
			if (sourceVirtual is null) continue;
			var captured = sourceVirtual;
			tasks.Add(LoaderTask.DoWithProgress(
				Path.GetFileName(file),
				(log, progress) => AssetDatabase.Reimport(captured, log, progress)));
		}

		await RunImportTasks(tasks);
	}

	/**
	 * @brief Imports the one external file
	 * @return Completes when the progress window closes
	 */
	private async Task ImportExternal() {
		if (string.IsNullOrWhiteSpace(ExternalSourcePath) || !File.Exists(ExternalSourcePath)) {
			await App.Modals.ShowError("No file selected", "Please select a source file to import.");
			return;
		}

		var realSourcePath = ExternalSourcePath;

		if (MoveToArtwork) {
			var artworkDir = ProjectContext.Resolve(ArtworkDestination);
			Directory.CreateDirectory(artworkDir);
			var destFileName = Path.GetFileName(ExternalSourcePath);
			var artworkDest = Path.Combine(artworkDir, destFileName);
			File.Copy(ExternalSourcePath, artworkDest, true);
			realSourcePath = artworkDest;
		}

		var task = LoaderTask.DoWithProgress(Path.GetFileName(realSourcePath), async (log, progress) => {
			if (MoveToArtwork) {
				await ImportSingleFile(realSourcePath, ProjectContext.Resolve(LocationPath), log, progress);
			} else {
				log("Note: source is outside the project — reimport won't be available.");
				await ImportSingleFileAbsolute(realSourcePath, log, progress);
			}
		});
		await RunImportTasks([task]);
	}

	/**
	 * @brief Shows the progress window, rebuilds the asset database at the end and closes the import window
	 * @param tasks  Tasks
	 * @return Completes when done
	 */
	private async Task RunImportTasks(IEnumerable<LoaderTask> tasks) {
		var vm = new LoaderViewModel(tasks) {
			OnComplete = async () => {
				AssetDatabase.RebuildAssetDatabase();
				ProjectContext.RaiseAssetsChanged();
				await Task.CompletedTask;
			}
		};
		var loader = new SimpleLoaderWindow(vm);
		await loader.ShowDialog(m_window!);
		m_window!.Close();
	}

	[RelayCommand]
	private void Cancel() {
		m_window?.Close();
	}


	/**
	 * @brief Imports one tracked artwork file, skipping it when its hash matches the last import; errors show a dialog
	 * @param realSourcePath  Source inside the project
	 * @param destDir         Real destination folder
	 * @param log             Log sink
	 * @param progress        Progress sink
	 * @return Completes when done
	 */
	private async Task ImportSingleFile(
		string realSourcePath, string destDir, Action<string> log, Action<double>? progress = null) {
		try {
			var sourceVirtual = ProjectContext.ToVirtual(realSourcePath)
				?? throw new InvalidOperationException(
					$"File is outside artwork path: {realSourcePath}");
			log("Checking if up to date...");
			var hash = AssetDatabase.ComputeHash(realSourcePath);
			if (AssetDatabase.IsUpToDate(sourceVirtual, hash)) {
				log("Already up to date, skipping.");
				return;
			}

			var importer = m_importers.First(i => i.CanHandle(realSourcePath));
			var outputs = await ArtworkImport.RunAsync(importer, realSourcePath, sourceVirtual, destDir,
				AssetDatabase.GetArtworkOutputs(sourceVirtual), log, progress);
			if (outputs is null) return;
			AssetDatabase.UpdateArtworkDatabase(sourceVirtual, hash, outputs);
			log("Done.");
		} catch (Exception ex) {
			log($"ERROR: {ex.Message}");
			await App.Modals.ShowError("Import Failed",
				$"Could not import {Path.GetFileName(realSourcePath)}:\n{ex.Message}");
		}
	}

	/**
	 * @brief Imports a file from outside the project, untracked (no reimport)
	 * @param realSourcePath  Source file
	 * @param log             Log sink
	 * @param progress        Progress sink
	 * @return Completes when done
	 */
	private async Task ImportSingleFileAbsolute(
		string realSourcePath, Action<string> log, Action<double>? progress = null) {
		try {
			var ext = Path.GetExtension(realSourcePath).ToLowerInvariant();
			var importer = m_importers.First(i => i.CanHandle(realSourcePath));
			var destDir = ProjectContext.Resolve(LocationPath);
			// Made-up virtual path so importers have a source to record.
			var fakeVirtual = "artwork://" + Path.GetFileName(realSourcePath);
			var ctx = new ImportContext { DestDir = destDir, SourceVirtualPath = fakeVirtual };
			await importer.Import(realSourcePath, ctx, log, progress);
			log("Done (untracked).");
		} catch (Exception ex) {
			log($"ERROR: {ex.Message}");
			await App.Modals.ShowError("Import Failed",
				$"Could not import {Path.GetFileName(realSourcePath)}:\n{ex.Message}");
		}
	}

	/**
	 * @brief Absolute paths of every artwork file the database knows
	 * @return Paths, case-insensitive
	 */
	private static HashSet<string> LoadImportedFiles() {
		var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		AssetStore.Sync();
		foreach (var artwork in AssetStore.AllArtwork())
			result.Add(Path.GetFullPath(ProjectContext.Resolve(artwork.Uri)));
		return result;
	}

	/**
	 * @brief Deepest folder containing all files
	 * @param files  Files
	 * @return Folder, or null for none (different drives)
	 */
	private static string? CommonDirectory(IReadOnlyList<string> files) {
		if (files.Count == 0) return null;
		var common = Path.GetDirectoryName(files[0])!;
		foreach (var file in files.Skip(1))
			while (!IsInside(common, Path.GetDirectoryName(file)!)) {
				var parent = Path.GetDirectoryName(common);
				if (parent is null) return null;
				common = parent;
			}

		return common;
	}

	/**
	 * @brief Whether @p path is @p folder or below it
	 * @param folder  Folder
	 * @param path    Path
	 * @return Containment
	 */
	private static bool IsInside(string folder, string path) {
		var relative = Path.GetRelativePath(folder, path);
		return relative == "." || (!relative.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(relative));
	}

	/**
	 * @fn GetSelectedFiles(IEnumerable<ImportNodeViewModel> nodes)
	 * @brief Checked files, split into new and already imported
	 * @param nodes  Subtree
	 * @return New files and files to reimport
	 */
	private static (List<string> fresh, List<string> reimport) GetSelectedFiles(IEnumerable<ImportNodeViewModel> nodes) {
		var fresh = new List<string>();
		var reimport = new List<string>();
		foreach (var node in nodes)
			if (node is ImportFileViewModel { IsSelected: true } file) {
				if (file.IsImported) reimport.Add(file.FullPath);
				else fresh.Add(file.FullPath);
			} else if (node is ImportFolderViewModel folder) {
				var (f, r) = GetSelectedFiles(folder.Children);
				fresh.AddRange(f);
				reimport.AddRange(r);
			}

		return (fresh, reimport);
	}
}
