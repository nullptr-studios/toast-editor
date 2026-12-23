/**
 * @file AssetBrowserViewModel.cs
 * @author Xein
 * @date 05 Jun 2026
 * @brief View model of the asset browser panel: folder tree, card grid, search, filters, tags and file operations
 * @ingroup editor_assets
 */

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using Dock.Model.Mvvm.Controls;
using editor.Assets.Importers;
using editor.Assets.Types;
using editor.Components.Modals;
using editor.Engine;
using editor.Git;
using editor.Workspace;
using Lucide.Avalonia;
using editor.Components.Elements;

namespace editor.Assets;

/**
 * @brief One segment of the path bar above the card grid
 * @ingroup editor_assets
 */
public sealed class BreadcrumbItem {
	/**
	 * @brief Creates a segment
	 * @param label     Text shown, the folder name or `assets://` for a root
	 * @param navigate  Run when the segment is clicked
	 * @param isLast    True for the current folder; the view drops the trailing chevron
	 * @param folder    Folder the segment stands for, used as a drop target
	 */
	public BreadcrumbItem(string label, Action navigate, bool isLast, AssetFolder? folder = null) {
		Folder = folder;
		Label = label;
		IsLast = isLast;
		Navigate = new RelayCommand(navigate);
	}

	public AssetFolder? Folder { get; }
	public string Label { get; }
	public bool IsLast { get; }
	public ICommand Navigate { get; }
}

/**
 * @brief Everything behind the asset browser dock panel
 *
 * The browser shows one root folder per content database in the project
 * (`assets://` and any others the manifest lists), plus `core://`, one
 * `core://<mount>/` per extension asset folder and `cache://` when the
 * matching settings in AssetBrowserSettings are on. The left side is the
 * folder tree (or the tag list), the right side a grid of cards for the
 * selected folder or for the search results.
 *
 * Nothing here keeps its own index of files. Every operation moves or writes
 * files on disk (asset plus its `.meta` sidecar) and then calls
 * AssetDatabase.RebuildAssetDatabase(). The rebuild raises
 * AssetDatabase.ReloadedDatabase, and OnDatabaseReloaded() rebuilds the
 * whole folder tree from disk on the UI thread.
 *
 * Write rules: you can only change things under a content database of the
 * project. `core://`, extension mounts and `cache://` are read-only, and
 * files locked by somebody else in git (LFS locks) can't be moved, renamed or
 * deleted.
 *
 * There's one instance per main window; #Current points at the latest.
 *
 * @ingroup editor_assets
 * @mainthread
 * @see @ref editor_assets
 */
public class AssetBrowserViewModel : Tool, INotifyPropertyChanged, IDisposable {
	private static HashSet<string> s_assetExts => AssetTypeRegistry.Extensions;

	private static readonly HashSet<string> s_reservedNames = ["root", "world", "global"];
	private readonly List<IRelayCommand> m_actionCommands = [];

	private readonly HashSet<object> m_selectedItems = [];

	private readonly AssetTypeFilter m_unknownFilter;
	private readonly GitService? m_git;
	private ClipMode m_clipMode;
	private List<string> m_clipPaths = [];
	private string? m_preSearchFolderPath;
	private string? m_refreshTargetPath;
	private string m_searchText = "";
	private int m_selectedCount;
	private object? m_anchor;
	private AssetFolder? m_selectedFolder;

	private IReadOnlyList<string> m_loadedHiddenPatterns = [];
	private bool m_loadedShowCache;
	private bool m_loadedShowCore;
	private bool m_updatingTagFilters;

	/**
	 * @brief Builds the type filters from AssetTypeRegistry, the commands and the folder tree
	 *
	 * The type filter list is fixed at construction. An asset type an extension
	 * registers later only shows up in the filter popup after the panel is
	 * recreated.
	 */
	public AssetBrowserViewModel() {
		Current = this;
		NodeThumbnails.Updated += OnThumbnailUpdated;
		ThumbnailService.Updated += OnThumbnailUpdated;

		// Filters: one per registered type (project settings excluded, it's a
		// singleton nobody filters for) plus "unknown". Categorized types go into
		// groups, the rest sit at the top level of the filter tree.
		m_unknownFilter = new AssetTypeFilter(null);
		var filters = AssetTypeRegistry.All
			.Where(a => a is not ProjectSettingsAsset)
			.Select(a => new AssetTypeFilter(a))
			.Append(m_unknownFilter)
			.OrderBy(f => f.Label, StringComparer.OrdinalIgnoreCase)
			.ThenBy(f => f.Label, StringComparer.Ordinal)
			.ToList();
		Filters = new ObservableCollection<AssetTypeFilter>(filters);
		RootFilters = new ObservableCollection<AssetTypeFilter>(filters.Where(f =>
			string.IsNullOrWhiteSpace(f.Definition?.Category)));
		FilterGroups = new ObservableCollection<AssetTypeFilterGroup>(filters
			.Where(f => !string.IsNullOrWhiteSpace(f.Definition?.Category))
			.GroupBy(f => f.Definition!.Category)
			.OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
			.ThenBy(g => g.Key, StringComparer.Ordinal)
			.Select(g => new AssetTypeFilterGroup(g.Key, g)));
		FilterTreeItems = new ObservableCollection<object>(
			FilterGroups.Cast<object>().Concat(RootFilters));
		foreach (var f in Filters)
			f.PropertyChanged += OnFilterChanged;

		// Commands that depend on selection or folder go through Track() so a
		// selection change can refresh their CanExecute in one sweep.
		RefreshCommand = new RelayCommand(Refresh);
		ExpandAllCommand = new RelayCommand(() => SetAllExpanded(true));
		CollapseAllCommand = new RelayCommand(() => SetAllExpanded(false));
		CreateFolderCommand = Track(new AsyncRelayCommand<object>(CreateFolder, CanCreateFolder));
		RenameCommand = Track(new AsyncRelayCommand<object>(RenameAsync, CanRename));
		DeleteCommand = Track(new AsyncRelayCommand<object>(DeleteAsync, CanDelete));
		CopyCommand = Track(new RelayCommand<object>(Copy, CanCopy));
		CutCommand = Track(new RelayCommand<object>(Cut, CanCut));
		PasteCommand = Track(new RelayCommand(Paste, CanPaste));
		DuplicateCommand = Track(new AsyncRelayCommand<object>(DuplicateAsync, CanDuplicate));
		NewNodeCommand =
			Track(new AsyncRelayCommand(() => CreatePrefab("Node", "toast::Node"), () => CanWriteToSelectedFolder));
		NewNode3DCommand =
			Track(new AsyncRelayCommand(() => CreatePrefab("Node3D", "toast::Node3D"), () => CanWriteToSelectedFolder));
		NewNodeGenericCommand = Track(new AsyncRelayCommand(CreateGenericPrefab, () => CanWriteToSelectedFolder));
		NewAssetCommand = Track(new AsyncRelayCommand<object>(o => CreateNewAsset(o as BaseAsset),
			o => o is BaseAsset && CanWriteToSelectedFolder));
		ReimportCommand = Track(new AsyncRelayCommand<object>(ReimportAsync, CanReimport));
		LockCommand = Track(new AsyncRelayCommand<object>(LockAsync, p => GetFileTargets(p).Any(f => f.CanLock)));
		UnlockCommand = Track(new AsyncRelayCommand<object>(UnlockAsync, p => GetFileTargets(p).Any(f => f.CanUnlock)));
		SyncTagFilters();
		CaptureFolderSettings();
		LoadFolders();

		// auto-reload whenever the asset database changes
		AssetDatabase.ReloadedDatabase += OnDatabaseReloaded;
		AssetBrowserSettings.Changed += OnSettingsChanged;

		m_git = GitService.Current;
		if (m_git is not null) {
			m_git.StatusChanged += OnGitChanged;
			m_git.LocksChanged += OnGitChanged;
		}
	}

	public static AssetBrowserViewModel? Current { get; private set; }

	public IReadOnlySet<object> SelectedItems => m_selectedItems;

	/**
	 * @brief Folder shown in the grid, setting it clears the selection and expands the tree down to it
	 *
	 * Setting null picks a fallback instead: `assets://` if it exists, else the
	 * first writable root, else the first root.
	 */
	public AssetFolder? SelectedFolder {
		get => m_selectedFolder;
		set {
			if (value is null) {
				value = FindFallbackFolder();
				if (value is null) return;
				if (ReferenceEquals(m_selectedFolder, value)) {
					Notify();
					return;
				}
			}

			if (ReferenceEquals(m_selectedFolder, value)) return;
			ClearSelection();
			m_selectedFolder = value;
			if (value is not null) ExpandToFolder(value);
			Notify();
			RefreshCurrentItems();
			Notify(nameof(BreadcrumbItems));
			Notify(nameof(CanWriteToSelectedFolder));
			NotifyActionStateChanged();
		}
	}

	public ObservableCollection<AssetFolder> Folders { get; } = [];

	public ObservableCollection<AssetTypeFilter> Filters { get; }
	public ObservableCollection<AssetTypeFilter> RootFilters { get; }
	public ObservableCollection<AssetTypeFilterGroup> FilterGroups { get; }
	public ObservableCollection<object> FilterTreeItems { get; }
	public bool CanWriteToSelectedFolder => CanWriteToFolder(m_selectedFolder);

	/**
	 * @brief Search box text
	 *
	 * A non-empty search shows matching files from every root (or only the
	 * current folder when AssetBrowserSettings.SearchScope says so) instead of
	 * the folder content. Besides fuzzy name text it understands
	 * `Type=<DisplayName>` and `Tag=name` / `Tag="two words"` terms. Clearing
	 * it goes back to the folder that was open when the search started.
	 */
	public string SearchText {
		get => m_searchText;
		set {
			if (!string.IsNullOrWhiteSpace(value) && string.IsNullOrWhiteSpace(m_searchText))
				m_preSearchFolderPath = m_selectedFolder?.Filepath;

			m_searchText = value;

			if (string.IsNullOrWhiteSpace(value) && m_preSearchFolderPath is not null) {
				m_selectedFolder = FindByPath(Folders, m_preSearchFolderPath) ?? FindFallbackFolder();
				m_preSearchFolderPath = null;
				if (m_selectedFolder is not null) ExpandToFolder(m_selectedFolder);
				Notify(nameof(SelectedFolder));
				Notify(nameof(BreadcrumbItems));
			}

			Notify();
			RefreshCurrentItems();
			Notify(nameof(CanWriteToSelectedFolder));
			NotifyActionStateChanged();
		}
	}

	public bool? FilterAll {
		get {
			var all = Filters.All(f => f.IsEnabled);
			var none = Filters.All(f => !f.IsEnabled);
			return all ? true : none ? false : null;
		}
		set {
			var v = value ?? FilterAll != true;
			foreach (var f in Filters)
				f.IsEnabled = v;
		}
	}

	public ObservableCollection<AssetTagFilter> TagFilters { get; } = [];
	private bool m_showTagsView;
	private AssetTag? m_selectedTag;
	public ObservableCollection<AssetTag> Tags => AssetBrowserSettings.Tags;
	public bool ShowTagsView => m_showTagsView;
	public bool ShowFoldersView => !m_showTagsView;
	public string SidebarTitle => m_showTagsView ? "Tags" : "Folders";
	public IRelayCommand ToggleTagsViewCommand => new RelayCommand(() => {
		m_showTagsView = !m_showTagsView;
		if (!m_showTagsView) SelectedTag = null;
		Notify(nameof(ShowTagsView));
		Notify(nameof(ShowFoldersView));
		Notify(nameof(SidebarTitle));
	});

	public AssetTag? SelectedTag {
		get => m_selectedTag;
		set {
			if (m_selectedTag == value) return;
			m_selectedTag = value;
			Notify();
			SearchText = value is null ? "" : $"Tag=\"{value.Name}\"";
		}
	}

	public bool HasTags => AssetBrowserSettings.Tags.Count > 0;

	public bool? TagFilterAll {
		get {
			var all = TagFilters.All(f => f.IsEnabled);
			var none = TagFilters.All(f => !f.IsEnabled);
			return all ? true : none ? false : null;
		}
		set {
			var v = value ?? TagFilterAll != true;
			m_updatingTagFilters = true;
			foreach (var f in TagFilters)
				f.IsEnabled = v;
			m_updatingTagFilters = false;
			Notify(nameof(TagFilterAll));
			RefreshCurrentItems();
		}
	}

	public bool ShowTags => AssetBrowserSettings.ShowTags;
	public bool ShowTypeBadge => AssetBrowserSettings.ShowTypeBadge;

	public double CardWidth => AssetBrowserSettings.CardSize switch {
		AssetCardSize.Small => 105,
		AssetCardSize.Large => 170,
		_ => 130
	};

	public double CardHeight => AssetBrowserSettings.CardSize switch {
		AssetCardSize.Small => 140,
		AssetCardSize.Large => 215,
		_ => 170
	};

	public double PreviewHeight => AssetBrowserSettings.CardSize switch {
		AssetCardSize.Small => 80,
		AssetCardSize.Large => 150,
		_ => 110
	};

	public double PreviewIconSize => AssetBrowserSettings.CardSize switch {
		AssetCardSize.Small => 38,
		AssetCardSize.Large => 68,
		_ => 52
	};

	public IReadOnlyList<BreadcrumbItem> BreadcrumbItems {
		get {
			if (m_selectedFolder is null) return [];
			var chain = new List<AssetFolder>();
			for (var f = m_selectedFolder; f is not null; f = f.Parent)
				chain.Insert(0, f);
			return chain.Select((f, i) => new BreadcrumbItem(
				f.Name,
				() => SelectedFolder = f,
				i == chain.Count - 1,
				f
			)).ToList();
		}
	}

	public ObservableCollection<object> CurrentItems { get; } = [];

	public string ItemCount => $"{CurrentItems.Count} items ({m_selectedCount} selected)";

	public ICommand RefreshCommand { get; }
	public ICommand ExpandAllCommand { get; }
	public ICommand CollapseAllCommand { get; }
	public ICommand CreateFolderCommand { get; }
	public ICommand RenameCommand { get; }
	public ICommand DeleteCommand { get; }
	public ICommand CopyCommand { get; }
	public ICommand CutCommand { get; }
	public ICommand PasteCommand { get; }
	public ICommand DuplicateCommand { get; }
	public ICommand NewNodeCommand { get; }
	public ICommand NewNode3DCommand { get; }
	public ICommand NewNodeGenericCommand { get; }
	public ICommand NewAssetCommand { get; }
	public ICommand ReimportCommand { get; }
	public ICommand LockCommand { get; }
	public ICommand UnlockCommand { get; }

	public ICommand ManageTagsCommand { get; } = new RelayCommand(() =>
		MainWindowViewModel.Current?.OpenProjectSettingsAt(SettingsTab.Editor,
			ProjectSettingsViewModel.AssetBrowserCategory));

	public void Dispose() {
		NodeThumbnails.Updated -= OnThumbnailUpdated;
		ThumbnailService.Updated -= OnThumbnailUpdated;
		AssetDatabase.ReloadedDatabase -= OnDatabaseReloaded;
		AssetBrowserSettings.Changed -= OnSettingsChanged;
		if (m_git is not null) {
			m_git.StatusChanged -= OnGitChanged;
			m_git.LocksChanged -= OnGitChanged;
		}
		foreach (var filter in Filters) filter.PropertyChanged -= OnFilterChanged;
		foreach (var filter in TagFilters) {
			filter.PropertyChanged -= OnTagFilterChanged;
			filter.Detach();
		}
		if (ReferenceEquals(Current, this)) Current = null;
		GC.SuppressFinalize(this);
	}

	/**
	 * @brief Reloads the thumbnail of every card with @p uid, called from any thread
	 * @param uid  Asset UID
	 */
	private void OnThumbnailUpdated(string uid) {
		Dispatcher.UIThread.Post(() => {
			foreach (var folder in Folders)
			foreach (var file in GetAllFiles(folder))
				if (file.Uid == uid) file.RefreshThumbnail();
		});
	}

	public new event PropertyChangedEventHandler? PropertyChanged;

	public event Action<object>? ItemRevealed;

	/**
	 * @brief Clears the search, opens the folder holding @p uid and selects its card
	 * @param uid  Asset UID, does nothing if no file in the tree has it
	 */
	public void RevealAsset(string uid) {
		foreach (var root in Folders)
		foreach (var file in GetAllFiles(root)) {
			if (file.Uid != uid) continue;
			SearchText = "";
			SelectedFolder = FindParentFolder(root, file);
			var card = CurrentItems.OfType<AssetFile>().FirstOrDefault(f => f.Uid == uid);
			if (card is null) return;
			SelectItem(card, KeyModifiers.None);
			ItemRevealed?.Invoke(card);
			return;
		}
	}

	/**
	 * @brief Applies a click to the selection, explorer style
	 *
	 * Plain click selects only @p item. Ctrl toggles it. Shift selects the range
	 * from the anchor to @p item, and Ctrl+Shift adds that range to the selection.
	 *
	 * @param item       AssetFile or AssetFolder from #CurrentItems
	 * @param modifiers  Keyboard modifiers of the click
	 */
	public void SelectItem(object item, KeyModifiers modifiers) {
		// Range selection needs both the anchor and the item in the current grid;
		// if the anchor scrolled out (folder change, search) we fall through to a
		// plain click.
		var range = modifiers.HasFlag(KeyModifiers.Shift) && m_anchor is not null;
		var anchorIndex = range ? CurrentItems.IndexOf(m_anchor!) : -1;
		var itemIndex = CurrentItems.IndexOf(item);

		if (anchorIndex >= 0 && itemIndex >= 0) {
			if (!modifiers.HasFlag(KeyModifiers.Control)) ClearSelectionState();
			var (from, to) = (Math.Min(anchorIndex, itemIndex), Math.Max(anchorIndex, itemIndex));
			for (var i = from; i <= to; i++)
				if (m_selectedItems.Add(CurrentItems[i])) SetIsSelected(CurrentItems[i], true);
		} else if (modifiers.HasFlag(KeyModifiers.Control)) {
			if (m_selectedItems.Remove(item)) {
				SetIsSelected(item, false);
			} else {
				m_selectedItems.Add(item);
				SetIsSelected(item, true);
			}

			m_anchor = item;
		} else {
			ClearSelectionState();
			m_selectedItems.Add(item);
			SetIsSelected(item, true);
			m_anchor = item;
		}

		SelectionChanged();
	}

	public void SelectAll() {
		foreach (var item in CurrentItems)
			if (m_selectedItems.Add(item)) SetIsSelected(item, true);
		SelectionChanged();
	}

	/**
	 * @brief Replaces the selection; used by the rubber-band drag
	 * @param items  New selection
	 * @param keep   Items to leave selected even if not in @p items (the Ctrl-drag starting set)
	 */
	public void SetSelection(IReadOnlyCollection<object> items, IReadOnlyCollection<object>? keep = null) {
		foreach (var prev in m_selectedItems.ToList()) {
			if (items.Contains(prev) || keep?.Contains(prev) == true) continue;
			m_selectedItems.Remove(prev);
			SetIsSelected(prev, false);
		}

		foreach (var item in items)
			if (m_selectedItems.Add(item)) SetIsSelected(item, true);
		SelectionChanged();
	}

	public void ClearSelection() {
		ClearSelectionState();
		m_anchor = null;
		SelectionChanged();
	}

	private void ClearSelectionState() {
		foreach (var item in m_selectedItems)
			SetIsSelected(item, false);
		m_selectedItems.Clear();
	}

	private void SelectionChanged() {
		m_selectedCount = m_selectedItems.Count;
		Notify(nameof(ItemCount));
		NotifyActionStateChanged();
	}

	/**
	 * @brief Paths a drag that starts on @p pressed carries
	 *
	 * Dragging a selected card drags the whole selection; dragging an
	 * unselected one drags only that card. Files contribute the asset path
	 * (without `.meta`), folders their directory.
	 *
	 * @param pressed  Card under the pointer
	 * @return Real paths to put on the drag
	 */
	public IReadOnlyList<string> DragPaths(object pressed) {
		var items = m_selectedItems.Contains(pressed) ? m_selectedItems.ToList() : [pressed];
		return items.Select(i => i switch {
			AssetFile f => f.AssetPath, // also copy the asset bruh
			AssetFolder d => d.Filepath,
			_ => null
		}).OfType<string>().ToList();
	}

	/**
	 * @brief Checks whether dropping @p paths on @p target would move anything
	 *
	 * False if any path is read-only, locked by someone else, a database root,
	 * the target itself or one of its parents, or if every path already lives
	 * in @p target.
	 *
	 * @param paths   Real paths from DragPaths()
	 * @param target  Drop folder
	 * @return True when the drop is allowed
	 */
	public bool CanMoveItems(IReadOnlyCollection<string> paths, AssetFolder target) {
		if (paths.Count == 0 || !CanWriteToFolder(target)) return false;
		var targetDir = Path.GetFullPath(target.Filepath).TrimEnd(Path.DirectorySeparatorChar);
		var anyMoves = false;

		// One bad path vetoes the whole drop, so the user never gets half a move.
		// anyMoves stays false when everything already lives in the target, which
		// turns the drop cursor off for a no-op drag.
		foreach (var path in paths) {
			var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
			if (!IsEditablePath(full) || IsLockedByOthersPath(full)) return false;

			if (Directory.Exists(full)) {
				if (ProjectContext.IsDatabaseRoot(full)) return false;
				// a folder can't go into itself or anything below it
				if (targetDir.Equals(full, StringComparison.OrdinalIgnoreCase) ||
				    targetDir.StartsWith(full + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
					return false;
			} else if (!File.Exists(full)) {
				return false;
			}

			var parent = Path.GetDirectoryName(full);
			if (!string.Equals(parent, targetDir, StringComparison.OrdinalIgnoreCase)) anyMoves = true;
		}

		return anyMoves;
	}

	/**
	 * @brief Moves files (with their `.meta`) and folders into @p target, then rebuilds the database
	 *
	 * Never overwrites: an item whose name already exists in the target is
	 * skipped. Failures are skipped silently too, with no message, so a file
	 * held open by another program just stays where it was.
	 *
	 * @param paths   Real paths from DragPaths()
	 * @param target  Destination folder
	 */
	public void MoveItems(IReadOnlyCollection<string> paths, AssetFolder target) {
		if (!CanMoveItems(paths, target)) return;
		var targetDir = Path.GetFullPath(target.Filepath);

		foreach (var path in paths) {
			var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
			var dest = Path.Combine(targetDir, Path.GetFileName(full));
			if (string.Equals(full, dest, StringComparison.OrdinalIgnoreCase)) continue;
			if (File.Exists(dest) || Directory.Exists(dest)) continue; // never overwrite

			try {
				if (Directory.Exists(full)) {
					Directory.Move(full, dest);
				} else {
					File.Move(full, dest, false);
					if (File.Exists(full + ".meta")) File.Move(full + ".meta", dest + ".meta", false);
				}
			} catch {
				/* leave it silently :) */
			}
		}

		ClearSelection();
		AssetDatabase.RebuildAssetDatabase();
		Refresh();
	}

	/**
	 * @brief Files the tag submenu of a right-clicked card applies to
	 * @param clicked  Card that was right-clicked
	 * @return The taggable part of the selection if @p clicked is in it, otherwise just @p clicked
	 */
	public IReadOnlyList<AssetFile> TagTargets(AssetFile clicked) {
		if (!m_selectedItems.Contains(clicked)) return clicked.CanTag ? [clicked] : [];
		return m_selectedItems.OfType<AssetFile>().Where(f => f.CanTag).ToList();
	}

	/**
	 * @brief Adds or removes @p tag on each file by rewriting the `tags` list in its `.meta`
	 *
	 * Tag ids that no longer exist in the project settings are dropped from
	 * the file while we're at it.
	 *
	 * @param files    Files to change; untaggable ones are skipped
	 * @param tag      Tag to set
	 * @param enabled  True to add, false to remove
	 */
	public void SetTag(IReadOnlyCollection<AssetFile> files, AssetTag tag, bool enabled) {
		var changed = false;
		foreach (var file in files) {
			if (!file.CanTag) continue;
			var ids = file.TagIds.ToList();
			if (enabled == ids.Contains(tag.Id)) continue;
			if (enabled) ids.Add(tag.Id);
			else ids.Remove(tag.Id);
			ids.RemoveAll(id => AssetBrowserSettings.ById(id) is null);
			changed |= file.WriteTags(ids);
		}

		if (!changed) return;
		RecountTags();
		if (TagFilterAll != true || ParseSearch(m_searchText).Tags.Count > 0)
			RefreshCurrentItems();
	}

	/**
	 * @brief Sets the IsSelected flag the card template binds to
	 * @param item      Card
	 * @param selected  New state
	 */
	private static void SetIsSelected(object item, bool selected) {
		switch (item) {
			case AssetFile f: f.IsSelected = selected; break;
			case AssetFolder d: d.IsSelected = selected; break;
		}
	}

	/**
	 * @brief Backs #CreateFolderCommand
	 * @param param  Parent folder, or null for the selected folder
	 * @return Task of the modal
	 */
	private async Task CreateFolder(object? param) {
		var parent = param as AssetFolder ?? m_selectedFolder;
		if (!CanWriteToFolder(parent)) return;
		var window = ActiveWindow();
		if (window is null) return;
		var name = await new NewFolderModal().ShowDialog<string?>(window);
		if (string.IsNullOrEmpty(name)) return;
		var parentPath = parent!.Filepath;
		Directory.CreateDirectory(Path.Combine(parentPath, name));
		m_refreshTargetPath = parentPath;
		Refresh();
	}

	/**
	 * @brief Backs #ReimportCommand: runs AssetDatabase.Reimport() for the asset's source in a loader window
	 * @param param  AssetFile, or null for the first selected file
	 * @return Task that finishes when the loader window closes
	 */
	private async Task ReimportAsync(object? param) {
		var file = param as AssetFile ?? m_selectedItems.OfType<AssetFile>().FirstOrDefault();
		if (file is null || !IsEditable(file)) return;

		var header = MetaFile.ReadHeader(file.Filepath);
		if (header?.Source is not { } sourceVirtual) {
			await App.Modals.ShowError("Cannot reimport",
				"This asset has no import source — it was not imported from an artwork file.");
			return;
		}

		var task = LoaderTask.DoWithProgress(
			$"Reimport {file.Name}",
			(log, progress) => AssetDatabase.Reimport(sourceVirtual, log, progress));

		var vm = new LoaderViewModel([task]) {
			OnComplete = async () => {
				AssetDatabase.RebuildAssetDatabase();
				ProjectContext.RaiseAssetsChanged();
				await Task.CompletedTask;
			}
		};

		var owner = ActiveWindow();
		if (owner is null) return;
		await new SimpleLoaderWindow(vm).ShowDialog(owner);
	}

	/**
	 * @brief Handles files dropped from outside the editor (Explorer, Finder)
	 *
	 * Files are sorted by extension. Ones an importer claims (see
	 * ImporterRegistry.SourceExtensions, e.g. `.png`, `.fbx`) go to the compact
	 * import window, which writes into `artwork/` and produces assets in the
	 * target folder. Files that already are Toast Engine assets are copied in as they
	 * are and get a fresh `.meta` with a new UID. Everything else is ignored
	 * without a message.
	 *
	 * @param paths   Dropped real paths
	 * @param target  Folder the files were dropped on; null for the selected folder
	 * @return Task that finishes after the import window closes
	 */
	public async Task HandleDroppedFilesAsync(IReadOnlyList<string> paths, AssetFolder? target = null) {
		if (target is not null && CanWriteToFolder(target)) SelectedFolder = target;
		if (!ProjectContext.IsInitialized || !CanWriteToSelectedFolder) return;

		// Sort the drop into two buckets by extension. Importer extensions win
		// over asset extensions, so a format both claim goes through the importer.
		var artworkFiles = new List<string>();
		var assetFiles = new List<string>();

		foreach (var path in paths) {
			var ext = Path.GetExtension(path).ToLowerInvariant();
			if (ImporterRegistry.SourceExtensions.Contains(ext))
				artworkFiles.Add(path);
			else if (s_assetExts.Contains(ext))
				assetFiles.Add(path);
			// unknown: ignore
		}

		// Ready-made assets: copy them in next to a fresh .meta. A copied asset
		// always gets a new UID, even if it came from another Toast Engine project with
		// its own .meta, because two projects' UIDs can collide.
		if (assetFiles.Count > 0) {
			var destDir = m_selectedFolder!.Filepath;
			foreach (var src in assetFiles) {
				// compound extensions like .strings.bank name another type
				var ext = AssetTypeRegistry.GetExtension(Path.GetFileName(src)).ToLowerInvariant();
				var definition = AssetTypeRegistry.ByExtension(ext);
				if (definition is null) continue;
				var dest = UniqueDestPath(Path.Combine(destDir, Path.GetFileName(src)));
				try {
					File.Copy(src, dest, false);
					MetaFile.Write(dest, new MetaHeader { Uid = UidGenerator.Generate(), Type = definition.Type });
				} catch {
					/* skip unreadable files */
				}
			}

			AssetDatabase.RebuildAssetDatabase();
			Refresh();
		}

		// Source files: the compact import window copies them into artwork/,
		// asks for importer settings and runs the engine importer. It writes the
		// outputs itself, so we only refresh once it closes.
		if (artworkFiles.Count > 0) {
			var owner = ActiveWindow();
			if (owner is null) return;

			var destDir = m_selectedFolder!.Filepath;
			var destVirtual = ProjectContext.ToVirtual(destDir) ?? "assets://";
			var vm = new CompactImportWindowViewModel(artworkFiles, destVirtual);
			await new CompactImportWindow(vm).ShowDialog(owner);
			Refresh();
		}
	}

	/**
	 * @brief Backs #RenameCommand
	 * @param param  Item to rename, or null for the single selected item
	 * @return Task of the modal
	 */
	private async Task RenameAsync(object? param) {
		if (!CanRename(param)) return;
		var target = param ?? m_selectedItems.FirstOrDefault();
		switch (target) {
			case AssetFile file:
				await RenameFile(file);
				break;
			case AssetFolder folder:
				await RenameFolder(folder);
				break;
		}
	}

	/**
	 * @brief Asks for a new name and renames the asset and its `.meta`
	 *
	 * The UID stays, so references from other assets survive. The extension
	 * (including compound ones like `.strings.bank`) is kept; the user only
	 * types the stem.
	 *
	 * @param file  File card to rename
	 * @return Task of the modal
	 */
	private async Task RenameFile(AssetFile file) {
		if (!IsEditable(file)) return;
		var window = ActiveWindow();
		if (window is null) return;
		var newName = await new RenameModal(file.Name).ShowDialog<string?>(window);
		if (string.IsNullOrEmpty(newName) || newName == file.Name) return;
		var stem = Path.GetFileNameWithoutExtension(newName);
		if (s_reservedNames.Contains(stem)) {
			await App.Modals.ShowWarning("Reserved Name",
				$"'{stem}' is a reserved keyword and cannot be used as an asset name.");
			return;
		}

		var metaPath = file.Filepath;
		var oldAssetPath = metaPath[..^5];
		var assetExt = AssetTypeRegistry.GetExtension(Path.GetFileName(oldAssetPath));
		var dir = Path.GetDirectoryName(oldAssetPath)!;
		var newAssetPath = Path.Combine(dir, newName + assetExt);
		var newMetaPath = newAssetPath + ".meta";

		try {
			File.Move(oldAssetPath, newAssetPath, false);
			File.Move(metaPath, newMetaPath, false);
		} catch (Exception ex) {
			await App.Modals.ShowError("Rename failed", ex.Message);
			return;
		}

		AssetDatabase.RebuildAssetDatabase();
	}

	/**
	 * @brief Asks for a new name and renames the directory
	 * @param folder  Folder to rename
	 * @return Task of the modal
	 */
	private async Task RenameFolder(AssetFolder folder) {
		if (!IsEditable(folder)) return;
		var window = ActiveWindow();
		if (window is null) return;
		var newName = await new RenameModal(folder.Name).ShowDialog<string?>(window);
		if (string.IsNullOrEmpty(newName) || newName == folder.Name) return;
		if (s_reservedNames.Contains(newName)) {
			await App.Modals.ShowWarning("Reserved Name",
				$"'{newName}' is a reserved keyword and cannot be used as a folder name.");
			return;
		}

		var dir = Path.GetDirectoryName(folder.Filepath)!;
		var newPath = Path.Combine(dir, newName);

		try {
			Directory.Move(folder.Filepath, newPath);
		} catch (Exception ex) {
			await App.Modals.ShowError("Rename failed", ex.Message);
			return;
		}

		m_refreshTargetPath = newPath;
		AssetDatabase.RebuildAssetDatabase();
	}

	/**
	 * @brief Backs #DeleteCommand
	 *
	 * Deleting a file also deletes the cache outputs an artwork import made for
	 * it (AssetDatabase.RemoveArtworkOutputs()). Deleting a folder does that for
	 * every `.meta` below it first. Files go through AssetDatabase.TryDelete(),
	 * which doesn't use the recycle bin.
	 *
	 * @param param  Item to delete, or null for the selection
	 * @return Task of the confirmation modal
	 */
	private async Task DeleteAsync(object? param) {
		if (!CanDelete(param)) return;
		var targets = param is { } p
			? new List<object> { p }
			: m_selectedItems.ToList();

		if (targets.Count == 0) return;

		var label = targets.Count == 1
			? targets[0] switch {
				AssetFile f => $"\"{f.Name}\"",
				AssetFolder d => $"folder \"{d.Name}\" and all its contents",
				_ => "the selected item"
			}
			: $"{targets.Count} items";

		if (AssetBrowserSettings.ConfirmDelete) {
			var window = ActiveWindow();
			if (window is null) return;
			var confirmed = await new MessageModal(new ModalConfig(
				"Delete", $"Delete {label}? This cannot be undone.",
				ModalButtons.OkCancel,
				LucideIconKind.Shredder,
				new SolidColorBrush(Color.Parse("#d04040")),
				"Delete",
				OkIcon: LucideIconKind.Shredder
			)).ShowDialog<bool?>(window) == true;
			if (!confirmed) return;
		}

		// Delete each target. The editability check runs again per item because
		// a lock can arrive between the confirmation and here. Cache outputs of
		// artwork imports go first, while the .meta that names their UID still
		// exists.
		foreach (var t in targets)
			switch (t) {
				case AssetFile file when IsEditable(file):
					if (file.Uid is { } uid)
						AssetDatabase.RemoveArtworkOutputs(uid);
					var assetPath = file.Filepath[..^5];
					AssetDatabase.TryDelete(assetPath);
					AssetDatabase.TryDelete(file.Filepath);
					break;
				case AssetFolder folder when IsEditable(folder):
					try {
						var uids = new List<string>();
						foreach (var meta in MetaFile.FindAll(folder.Filepath))
							if (MetaFile.ReadHeader(meta)?.Uid is { } folderUid)
								uids.Add(folderUid);
						AssetDatabase.RemoveArtworkOutputs(uids);
						AssetDatabase.DeleteDirectory(folder.Filepath);
					} catch {
						/* ignore */
					}

					break;
			}

		AssetDatabase.RebuildAssetDatabase();
	}

	/**
	 * @brief Asset paths (`.meta` stripped) of the editable files in @p items
	 * @param items  Cards
	 * @return Real paths
	 */
	private static List<string> ClipboardPathsOf(IEnumerable<object> items) {
		return items.OfType<AssetFile>().Where(IsEditable).Select(f => f.Filepath[..^5]).ToList();
	}

	/**
	 * @brief Backs #CopyCommand, fills only the browser's own clipboard, not the OS one
	 * @param param  Item, or null for the selection
	 */
	private void Copy(object? param) {
		if (!CanCopy(param)) return;
		m_clipPaths = ClipboardPathsOf(GetTargets(param));
		m_clipMode = ClipMode.Copy;
		NotifyActionStateChanged();
	}

	/**
	 * @brief Backs #CutCommand
	 * @param param  Item, or null for the selection
	 */
	private void Cut(object? param) {
		if (!CanCut(param)) return;
		m_clipPaths = ClipboardPathsOf(GetTargets(param));
		m_clipMode = ClipMode.Cut;
		NotifyActionStateChanged();
	}

	private void Paste() {
		if (!CanPaste()) return;
		var dest = m_selectedFolder!.Filepath;

		if (!ProjectContext.IsUnderContentDatabase(dest) && !ProjectContext.IsDatabaseRoot(dest)) return;

		// The clipboard holds asset paths, the .meta rides along. Errors are
		// swallowed per file, so a partial paste leaves no message.
		foreach (var src in m_clipPaths) {
			if (!File.Exists(src)) continue;
			var srcMeta = src + ".meta";
			var fileName = Path.GetFileName(src);
			var dstAsset = Path.Combine(dest, fileName);
			var dstMeta = dstAsset + ".meta";

			if (m_clipMode == ClipMode.Cut) {
				// move, keep UID
				try {
					File.Move(src, dstAsset, false);
					if (File.Exists(srcMeta)) File.Move(srcMeta, dstMeta, false);
				} catch { }
			} else {
				// copy, new UID
				dstAsset = UniqueDestPath(dstAsset);
				dstMeta = dstAsset + ".meta";
				try {
					File.Copy(src, dstAsset);
					CopyMetaWithNewUid(srcMeta, dstMeta);
				} catch { }
			}
		}

		if (m_clipMode == ClipMode.Cut) {
			m_clipPaths.Clear();
			m_clipMode = ClipMode.None;
		}

		AssetDatabase.RebuildAssetDatabase();
		NotifyActionStateChanged();
	}

	/**
	 * @brief Backs #DuplicateCommand
	 * @param param  Item, or null for the selection
	 * @return Completed task; nothing here awaits
	 */
	private async Task DuplicateAsync(object? param) {
		if (!CanDuplicate(param)) return;
		var files = GetTargets(param).OfType<AssetFile>().ToList();
		if (files.Count == 0) return;
		foreach (var file in files) {
			if (!IsEditable(file)) continue;
			var src = file.Filepath[..^5];
			var srcMeta = file.Filepath;
			var dir = Path.GetDirectoryName(src)!;
			var filename = Path.GetFileName(src);
			var ext = AssetTypeRegistry.GetExtension(filename);
			var stem = filename[..^ext.Length];
			var dst = UniqueDestPath(Path.Combine(dir, stem + ext));
			var dstMeta = dst + ".meta";
			try {
				File.Copy(src, dst);
				CopyMetaWithNewUid(srcMeta, dstMeta);
			} catch { }
		}

		AssetDatabase.RebuildAssetDatabase();
	}

	/**
	 * @brief Backs #NewNodeGenericCommand: picks a type in NodeTypeTree, then CreatePrefab()
	 * @return Task of the modals
	 */
	private async Task CreateGenericPrefab() {
		if (!CanWriteToSelectedFolder) return;
		var window = ActiveWindow();
		if (window is null) return;
		var popup = new NodeTypeTree();
		var type = await popup.ShowDialog<string?>(window);
		if (type is null) return;

		var defaultName = type[(type.LastIndexOf(':') + 1)..];
		await CreatePrefab(defaultName, type);
	}

	/**
	 * @brief Asks for a name and has the engine write a new `.tnode` prefab with a @p nodeType root
	 * @param defaultName  Name the modal starts with
	 * @param nodeType     Qualified node type, e.g. `toast::Node3D`
	 * @return Task of the modal
	 */
	private async Task CreatePrefab(string defaultName, string nodeType) {
		if (!CanWriteToSelectedFolder) return;
		var window = ActiveWindow();
		if (window is null) return;
		var name = await new RenameModal(defaultName).ShowDialog<string?>(window);
		if (string.IsNullOrEmpty(name)) return;

		var dest = m_selectedFolder!.Filepath;
		var path = UniqueDestPath(Path.Combine(dest, name + ".tnode"));
		try {
			ToastEngine.CreateTNode(path, nodeType);
			MetaFile.Write(path,
				new MetaHeader { Uid = UidGenerator.Generate(), Type = AssetTypeRegistry.ByExtension(".tnode")!.Type });
		} catch (Exception ex) {
			await App.Modals.ShowError("Create failed", ex.Message);
			return;
		}

		AssetDatabase.RebuildAssetDatabase();
	}

	/**
	 * @brief Asks for a name, calls BaseAsset.CreateAsync() and writes the `.meta`
	 * @param def  Asset type picked in the New menu
	 * @return Task of the modal and the create
	 */
	private async Task CreateNewAsset(BaseAsset? def) {
		if (def is null || !CanWriteToSelectedFolder) return;
		var window = ActiveWindow();
		if (window is null) return;
		var name = await new RenameModal("New" + def.DisplayName).ShowDialog<string?>(window);
		if (string.IsNullOrEmpty(name)) return;

		var dest = m_selectedFolder!.Filepath;
		var path = UniqueDestPath(Path.Combine(dest, name + def.Extension));
		try {
			await def.CreateAsync(path);
			MetaFile.Write(path, new MetaHeader { Uid = UidGenerator.Generate(), Type = def.Type });
		} catch (Exception ex) {
			await App.Modals.ShowError("Create failed", ex.Message);
			return;
		}

		AssetDatabase.RebuildAssetDatabase();
	}

	/**
	 * @brief Moves the asset with @p uid into @p target; used when an asset is dragged in from another panel
	 * @param uid     Asset UID
	 * @param target  Destination folder
	 */
	public void MoveAsset(string uid, AssetFolder target) {
		if (!CanMoveAsset(uid, target)) return;
		if (!AssetDatabase.TryResolve(uid, out var virtualPath, out _)) return;
		var realPath = ProjectContext.Resolve(virtualPath);
		if (!File.Exists(realPath)) return;

		var fileName = Path.GetFileName(realPath);
		var dstAsset = Path.Combine(target.Filepath, fileName);
		var dstMeta = dstAsset + ".meta";
		var srcMeta = realPath + ".meta";

		try {
			if (dstAsset == realPath) return;
			File.Move(realPath, dstAsset, false);
			if (File.Exists(srcMeta)) File.Move(srcMeta, dstMeta, false);
		} catch { }

		AssetDatabase.RebuildAssetDatabase();
	}

	/**
	 * @brief Returns @p path, or a numbered variant if it exists: `Rock.tmat` becomes `Rock 2.tmat`, `Rock2.tmat` becomes `Rock3.tmat`
	 * @param path  Wanted path
	 * @return A path that doesn't exist yet
	 */
	private static string UniqueDestPath(string path) {
		if (!File.Exists(path)) return path;
		var dir = Path.GetDirectoryName(path)!;
		var name = Path.GetFileName(path);
		var ext = AssetTypeRegistry.GetExtension(name);
		var stem = name[..^ext.Length];
		var m = Regex.Match(stem, @"^(.*?)(\d+)$");
		string prefix;
		int next;
		if (m.Success) {
			prefix = m.Groups[1].Value;
			next = int.Parse(m.Groups[2].Value) + 1;
		} else {
			prefix = stem + " ";
			next = 2;
		}

		for (var i = next;; i++) {
			var candidate = Path.Combine(dir, $"{prefix}{i}{ext}");
			if (!File.Exists(candidate)) return candidate;
		}
	}

	/**
	 * @brief Writes a `.meta` with the header of @p srcMeta and a new UID
	 *
	 * Only the header carries over. Anything else the source `.meta` held is
	 * not copied.
	 *
	 * @param srcMeta  Source `.meta` path
	 * @param dstMeta  Destination `.meta` path
	 */
	private static void CopyMetaWithNewUid(string srcMeta, string dstMeta) {
		var header = MetaFile.ReadHeader(srcMeta);
		if (header is null) return;
		MetaFile.Write(dstMeta[..^5], header with { Uid = UidGenerator.Generate() });
	}

	/**
	 * @brief Command target list: the parameter alone, or the selection
	 * @param param  Command parameter
	 * @return Targets
	 */
	private IReadOnlyList<object> GetTargets(object? param) {
		return param is { } p ? new List<object> { p } : m_selectedItems.ToList();
	}

	/**
	 * @brief True when @p folder is a project content database or inside one, and not under `core://`
	 * @param folder  Folder to check
	 * @return Whether new files may be written there
	 */
	public bool CanWriteToFolder(AssetFolder? folder) {
		if (folder is null || !ProjectContext.IsInitialized || ProjectContext.IsUnderCore(folder.Filepath)) return false;
		return ProjectContext.IsDatabaseRoot(folder.Filepath) ||
			ProjectContext.IsUnderContentDatabase(folder.Filepath);
	}

	/**
	 * @brief True when the type has an editor and the file isn't in `core://`
	 * @param file  Card
	 * @return Whether double-click opens an editor
	 */
	public bool CanOpenForEditing(AssetFile file) {
		return file.Definition?.CanBeEdited == true && !ProjectContext.IsUnderCore(file.Filepath);
	}

	/**
	 * @brief Checks MoveAsset() would succeed
	 * @param uid     Asset UID
	 * @param target  Destination folder
	 * @return True if allowed
	 */
	public bool CanMoveAsset(string uid, AssetFolder target) {
		if (!CanWriteToFolder(target) || !AssetDatabase.TryResolve(uid, out var virtualPath, out _)) return false;
		var source = ProjectContext.Resolve(virtualPath);
		return File.Exists(source) && IsEditablePath(source) && !IsLockedByOthersPath(source);
	}

	/**
	 * @brief True if someone else holds a git lock on the file, or on any file inside the folder
	 * @param path  Real path
	 * @return Lock state
	 */
	private bool IsLockedByOthersPath(string path) {
		if (File.Exists(path)) return m_git?.GetLock(path) is { OwnedByMe: false };
		return FindByPath(Folders, path) is { } folder && HasLockedByOthers(folder);
	}

	/**
	 * @brief True if any file below @p folder is locked by someone else
	 * @param folder  Folder
	 * @return Lock state
	 */
	private static bool HasLockedByOthers(AssetFolder folder) {
		return GetAllFiles(folder).Any(f => f.IsLockedByOthers);
	}

	/**
	 * @brief CanExecute of #CreateFolderCommand
	 * @param param  Folder or null
	 * @return True if writable
	 */
	private bool CanCreateFolder(object? param) {
		return CanWriteToFolder(param as AssetFolder ?? m_selectedFolder);
	}

	/**
	 * @brief CanExecute of #RenameCommand: exactly one editable target
	 * @param param  Item or null
	 * @return Whether it runs
	 */
	private bool CanRename(object? param) {
		var targets = GetTargets(param);
		return targets.Count == 1 && targets[0] switch {
			AssetFile file => IsEditable(file),
			AssetFolder folder => IsEditable(folder),
			_ => false
		};
	}

	/**
	 * @brief CanExecute of #DeleteCommand: every target editable
	 * @param param  Item or null
	 * @return Whether it runs
	 */
	private bool CanDelete(object? param) {
		var targets = GetTargets(param);
		return targets.Count > 0 && targets.All(target => target switch {
			AssetFile file => IsEditable(file),
			AssetFolder folder => IsEditable(folder),
			_ => false
		});
	}

	/**
	 * @brief CanExecute of #CopyCommand: files only, read-only ones allowed
	 * @param param  Item or null
	 * @return Whether it runs
	 */
	private bool CanCopy(object? param) {
		var targets = GetTargets(param);
		return targets.Count > 0 && targets.All(target => target is AssetFile);
	}

	/**
	 * @brief CanExecute of #CutCommand: editable files only
	 * @param param  Item or null
	 * @return Whether it runs
	 */
	private bool CanCut(object? param) {
		var targets = GetTargets(param);
		return targets.Count > 0 && targets.All(target => target is AssetFile file && IsEditable(file));
	}

	/**
	 * @brief CanExecute of #PasteCommand
	 * @return True with a non-empty clipboard and a writable folder
	 */
	private bool CanPaste() {
		return m_clipMode != ClipMode.None && m_clipPaths.Count > 0 && CanWriteToSelectedFolder;
	}

	/**
	 * @brief CanExecute of #DuplicateCommand
	 * @param param  Item or null
	 * @return Whether it runs
	 */
	private bool CanDuplicate(object? param) {
		var targets = GetTargets(param);
		return targets.Count > 0 && targets.All(target => target is AssetFile file && IsEditable(file));
	}

	/**
	 * @brief CanExecute of #ReimportCommand, true for one editable file; whether it has a source is only checked on run
	 * @param param  Item or null
	 * @return Whether it runs
	 */
	private bool CanReimport(object? param) {
		var targets = GetTargets(param);
		return targets.Count == 1 && targets[0] is AssetFile file && IsEditable(file);
	}

	/**
	 * @brief True for paths inside a project content database and outside `core://`
	 * @param path  Real path
	 * @return Writability
	 */
	private static bool IsEditablePath(string path) {
		return ProjectContext.IsInitialized &&
			!ProjectContext.IsUnderCore(path) &&
			ProjectContext.IsUnderContentDatabase(path);
	}

	/**
	 * @brief Writable path and not locked by someone else
	 * @param file  Card
	 * @return Editability
	 */
	private static bool IsEditable(AssetFile file) {
		return IsEditablePath(file.Filepath) && !file.IsLockedByOthers;
	}

	private void OnGitChanged() {
		foreach (var root in Folders) NotifyGitChanged(root);
		NotifyActionStateChanged();
	}

	/**
	 * @brief Tells @p folder and everything below it to re-read git state
	 * @param folder  Subtree root
	 */
	private static void NotifyGitChanged(AssetFolder folder) {
		folder.NotifyGitChanged();
		foreach (var file in folder.Files) file.NotifyGitChanged();
		foreach (var sub in folder.SubFolders) NotifyGitChanged(sub);
	}

	/**
	 * @brief File targets of a command
	 * @param param  Item or null
	 * @return Files only
	 */
	private List<AssetFile> GetFileTargets(object? param) {
		return GetTargets(param).OfType<AssetFile>().ToList();
	}

	/**
	 * @brief Backs #LockCommand; stops at the first failure and shows it
	 * @param param  Item or null
	 * @return Task of the git calls
	 */
	private async Task LockAsync(object? param) {
		if (m_git is null) return;
		foreach (var file in GetFileTargets(param).Where(f => f.CanLock)) {
			var result = await m_git.LockAsync(file.AssetPath);
			if (result.Ok) continue;
			await App.Modals.ShowError("Cannot lock " + file.Name, result.Message);
			break;
		}
	}

	/**
	 * @brief Backs #UnlockCommand; never forces
	 * @param param  Item or null
	 * @return Task of the git calls
	 */
	private async Task UnlockAsync(object? param) {
		if (m_git is null) return;
		foreach (var file in GetFileTargets(param).Where(f => f.CanUnlock)) {
			var result = await m_git.UnlockAsync(file.AssetPath, false);
			if (result.Ok) continue;
			await App.Modals.ShowError("Cannot unlock " + file.Name, result.Message);
			break;
		}
	}

	/**
	 * @brief Editable folder: writable, not a database root, nothing inside locked by others
	 * @param folder  Folder
	 * @return Editability
	 */
	private static bool IsEditable(AssetFolder folder) {
		return IsEditablePath(folder.Filepath) && !ProjectContext.IsDatabaseRoot(folder.Filepath) &&
			!HasLockedByOthers(folder);
	}

	/**
	 * @brief Registers a command for CanExecute refreshes
	 * @tparam T      Command type
	 * @param command Command to track
	 * @return @p command, so it can be assigned inline
	 */
	private T Track<T>(T command) where T : IRelayCommand {
		m_actionCommands.Add(command);
		return command;
	}

	private void NotifyActionStateChanged() {
		foreach (var command in m_actionCommands)
			command.NotifyCanExecuteChanged();
	}

	/**
	 * @brief Window to parent modals to: the active one, else the first
	 * @return Window, or null outside a desktop lifetime
	 */
	private static Window? ActiveWindow() {
		if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime d)
			return d.Windows.FirstOrDefault(w => w.IsActive) ?? d.Windows.FirstOrDefault();
		return null;
	}

	/**
	 * @brief Finds the folder holding @p file below @p folder
	 * @param folder  Subtree root
	 * @param file    Card to look for
	 * @return Parent, or null
	 */
	private static AssetFolder? FindParentFolder(AssetFolder folder, AssetFile file) {
		if (folder.Files.Contains(file)) return folder;
		foreach (var sub in folder.SubFolders)
			if (FindParentFolder(sub, file) is { } found)
				return found;
		return null;
	}

	private void OnDatabaseReloaded() {
		Dispatcher.UIThread.Post(Refresh);
	}

	/**
	 * @brief Refreshes the grid when a type filter is toggled
	 * @param sender  Filter
	 * @param e       Changed property
	 */
	private void OnFilterChanged(object? sender, PropertyChangedEventArgs e) {
		if (e.PropertyName != nameof(AssetTypeFilter.IsEnabled)) return;
		Notify(nameof(FilterAll));
		RefreshCurrentItems();
	}

	/**
	 * @brief Refreshes the grid when a tag filter is toggled
	 * @param sender  Filter
	 * @param e       Changed property
	 */
	private void OnTagFilterChanged(object? sender, PropertyChangedEventArgs e) {
		if (m_updatingTagFilters || e.PropertyName != nameof(AssetTagFilter.IsEnabled)) return;
		Notify(nameof(TagFilterAll));
		RefreshCurrentItems();
	}

	private void OnSettingsChanged() {
		SyncTagFilters();
		Notify(nameof(ShowTags));
		Notify(nameof(ShowTypeBadge));
		Notify(nameof(CardWidth));
		Notify(nameof(CardHeight));
		Notify(nameof(PreviewHeight));
		Notify(nameof(PreviewIconSize));

		if (m_loadedShowCore != AssetBrowserSettings.ShowCore ||
		    m_loadedShowCache != AssetBrowserSettings.ShowCache ||
		    !m_loadedHiddenPatterns.SequenceEqual(AssetBrowserSettings.HiddenPatterns)) {
			CaptureFolderSettings();
			Refresh();
			return;
		}

		foreach (var file in CurrentItems.OfType<AssetFile>())
			file.NotifyTagsChanged();
		RecountTags();
		RefreshCurrentItems();
	}

	private void CaptureFolderSettings() {
		m_loadedShowCore = AssetBrowserSettings.ShowCore;
		m_loadedShowCache = AssetBrowserSettings.ShowCache;
		m_loadedHiddenPatterns = AssetBrowserSettings.HiddenPatterns;
	}

	private void SyncTagFilters() {
		var previous = new Dictionary<string, bool>();
		foreach (var filter in TagFilters) {
			previous[filter.Tag?.Id ?? ""] = filter.IsEnabled;
			filter.PropertyChanged -= OnTagFilterChanged;
			filter.Detach();
		}

		TagFilters.Clear();
		foreach (var tag in AssetBrowserSettings.Tags.Cast<AssetTag?>().Append(null)) {
			var filter = new AssetTagFilter(tag) { IsEnabled = previous.GetValueOrDefault(tag?.Id ?? "", true) };
			filter.PropertyChanged += OnTagFilterChanged;
			TagFilters.Add(filter);
		}

		Notify(nameof(HasTags));
		Notify(nameof(TagFilterAll));
	}

	private void RecountTags() {
		var tags = AssetBrowserSettings.Tags;
		if (tags.Count == 0) return;

		var counts = new Dictionary<string, int>();
		foreach (var root in Folders)
		foreach (var file in GetAllFiles(root))
		foreach (var id in file.TagIds)
			counts[id] = counts.GetValueOrDefault(id) + 1;

		foreach (var tag in tags)
			tag.AssetCount = counts.GetValueOrDefault(tag.Id);
	}

	private void RefreshCurrentItems() {
		// Two modes. With search text, flatten every file in scope (all roots, or
		// the current folder's subtree) and filter by type filter, tag filter,
		// Type= and Tag= terms, then fuzzy name match; folders never show. Without
		// it, list the selected folder's subfolders and files. Type and tag
		// filters only hide files, never folders.
		var isTagVisible = BuildTagVisibility();
		IEnumerable<object> items;
		if (!string.IsNullOrWhiteSpace(m_searchText)) {
			var search = ParseSearch(m_searchText);
			var scope = AssetBrowserSettings.SearchScope == AssetSearchScope.CurrentFolder && m_selectedFolder is not null
				? GetAllFiles(m_selectedFolder)
				: Folders.SelectMany(GetAllFiles);
			var files = scope
				.Where(f => IsTypeVisible(f.Definition) && isTagVisible(f))
				.Where(f => search.Type is null || f.Definition == search.Type)
				.Where(f => search.Tags.Count == 0 || MatchesTagTerms(f, search.Tags))
				.Where(f => string.IsNullOrEmpty(search.Text) ||
					FuzzyMatcher.Matches(f.Name, search.Text));
			items = SortFiles(files).Cast<object>();
		} else if (m_selectedFolder is not null) {
			var files = m_selectedFolder.Files.Where(f => IsTypeVisible(f.Definition) && isTagVisible(f));
			items = SortEntries(m_selectedFolder.SubFolders, files);
		} else {
			items = [];
		}

		CurrentItems.Clear();
		foreach (var item in items)
			CurrentItems.Add(item);

		Notify(nameof(ItemCount));
	}

	/**
	 * @brief Raises #PropertyChanged
	 * @param name  Property name; the caller's by default
	 */
	private void Notify([CallerMemberName] string? name = null) {
		PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
	}

	/**
	 * @brief Expands or collapses the whole tree
	 * @param expanded  New state
	 */
	private void SetAllExpanded(bool expanded) {
		foreach (var root in Folders)
			SetExpandedRecursive(root, expanded);
	}

	/**
	 * @brief Sets IsExpanded on @p folder and every subfolder
	 * @param folder    Subtree root
	 * @param expanded  New state
	 */
	private static void SetExpandedRecursive(AssetFolder folder, bool expanded) {
		folder.IsExpanded = expanded;
		foreach (var sub in folder.SubFolders)
			SetExpandedRecursive(sub, expanded);
	}

	/**
	 * @brief Expands @p folder and all its parents so it's visible
	 * @param folder  Folder to reveal
	 */
	private static void ExpandToFolder(AssetFolder folder) {
		folder.IsExpanded = true;
		for (var f = folder.Parent; f is not null; f = f.Parent)
			f.IsExpanded = true;
	}

	/**
	 * @brief Rebuilds the folder tree from disk
	 *
	 * Roots: one per entry of ProjectContext.Databases, then `core://` and
	 * `core://<mount>/` when ShowCore is on, then `cache://` (listing raw files,
	 * since nothing there has a `.meta`) when ShowCache is on. Without a project
	 * (the XAML designer) it builds a placeholder `assets://` tree. Each
	 * AssetFolder scans its directory in its constructor, so this does all the
	 * disk IO on the UI thread.
	 */
	private void LoadFolders() {
		// The old tree is thrown away wholesale, selection included. Cards are
		// new objects after every rebuild, so nothing may hold on to an AssetFile
		// across a database reload.
		m_selectedItems.Clear();
		m_selectedCount = 0;
		Folders.Clear();
		var roots = new List<AssetFolder>();

		if (ProjectContext.IsInitialized) {
			foreach (var db in ProjectContext.Databases) {
				var dbPath = Path.Combine(ProjectContext.ProjectPath, db);
				roots.Add(new AssetFolder(dbPath) { Name = db + "://" });
			}

			if (AssetBrowserSettings.ShowCore) {
				roots.Add(new AssetFolder(ProjectContext.CorePath) { Name = "core://" });
				// what every extension ships next to its library
				foreach (var (mountName, folder) in ProjectContext.CoreMounts)
					roots.Add(new AssetFolder(folder) { Name = $"core://{mountName}/" });
			}

			// cache:// - everything the engine generates rather than the project authors
			if (AssetBrowserSettings.ShowCache && Directory.Exists(ProjectContext.CachePath))
				roots.Add(new AssetFolder(ProjectContext.CachePath, listRawFiles: true) { Name = "cache://" });
		} else {
			var fallbackPath = Path.Combine(Environment.CurrentDirectory, "assets");
			var fallbackFolder = AssetFolder.Placeholder("assets://", fallbackPath);
			fallbackFolder.IsExpanded = true;
			if (Design.IsDesignMode) {
				var demoFolder = AssetFolder.Placeholder(
					"Demo Folder",
					Path.Combine(fallbackPath, "Demo Folder"),
					fallbackFolder);
				fallbackFolder.SubFolders.Add(demoFolder);
				fallbackFolder.Files.Add(new AssetFile(Path.Combine(fallbackPath, "Demo Asset.tmat.meta")));
			}
			roots.Add(fallbackFolder);
		}

		foreach (var root in roots
			         .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
			         .ThenBy(f => f.Name, StringComparer.Ordinal)) {
			Folders.Add(root);
			SetOwnerRecursive(root);
		}

		// Put the user back where they were: the folder Refresh() or a rename
		// asked for, matched by path since the objects are new.
		AssetFolder? restored = null;
		if (m_refreshTargetPath is not null)
			restored = FindByPath(Folders, m_refreshTargetPath);
		m_refreshTargetPath = null;

		m_selectedFolder = restored ?? FindFallbackFolder();
		if (m_selectedFolder is not null) ExpandToFolder(m_selectedFolder);

		RecountTags();
		Notify(nameof(SelectedFolder));
		RefreshCurrentItems();
		Notify(nameof(BreadcrumbItems));
		Notify(nameof(CanWriteToSelectedFolder));
		NotifyActionStateChanged();
	}

	private void Refresh() {
		m_refreshTargetPath ??= m_selectedFolder?.Filepath;
		LoadFolders();
	}

	/**
	 * @brief Points every folder and file below @p folder at this view model
	 * @param folder  Subtree root
	 */
	private void SetOwnerRecursive(AssetFolder folder) {
		folder.Owner = this;
		foreach (var file in folder.Files) file.Owner = this;
		foreach (var sub in folder.SubFolders) SetOwnerRecursive(sub);
	}

	/**
	 * @brief Depth-first search by directory, case-insensitive
	 * @param folders  Roots to search
	 * @param path     Real directory
	 * @return Folder, or null
	 */
	private static AssetFolder? FindByPath(IEnumerable<AssetFolder> folders, string path) {
		foreach (var f in folders) {
			if (string.Equals(f.Filepath, path, StringComparison.OrdinalIgnoreCase)) return f;
			var found = FindByPath(f.SubFolders, path);
			if (found is not null) return found;
		}

		return null;
	}

	/**
	 * @brief Folder to show when none is selected: `assets://`, else the first writable root, else the first root
	 * @return Folder, or null with no roots
	 */
	private AssetFolder? FindFallbackFolder() {
		if (ProjectContext.IsInitialized) {
			var assets = FindByPath(Folders, ProjectContext.AssetsPath);
			if (assets is not null) return assets;
		}

		return Folders.FirstOrDefault(CanWriteToFolder) ?? Folders.FirstOrDefault();
	}

	/**
	 * @brief Every file in @p folder and below, lazily
	 * @param folder  Subtree root
	 * @return Files
	 */
	private static IEnumerable<AssetFile> GetAllFiles(AssetFolder folder) {
		foreach (var file in folder.Files)
			yield return file;
		foreach (var sub in folder.SubFolders)
		foreach (var file in GetAllFiles(sub))
			yield return file;
	}

	/**
	 * @brief Splits the search box text into free text, a `Type=` filter and `Tag=` terms
	 *
	 * `Type=` matches BaseAsset.DisplayName without spaces (a single `\w+`
	 * word), so a type like "Haptic Effect" can't be typed. An unknown type
	 * name gives a null type filter, which means no type filtering.
	 *
	 * @param query  Raw search text
	 * @return The parsed query
	 */
	private static SearchQuery ParseSearch(string query) {
		var text = query;
		BaseAsset? typeFilter = null;
		var match = Regex.Match(query, @"Type=(\w+)", RegexOptions.IgnoreCase);
		if (match.Success) {
			typeFilter = AssetTypeRegistry.All
				.FirstOrDefault(a => a.DisplayName.Equals(match.Groups[1].Value, StringComparison.OrdinalIgnoreCase));
			text = text.Replace(match.Value, "");
		}

		var tags = new List<string>();
		foreach (Match tagMatch in Regex.Matches(query, "Tag=(?:\"([^\"]*)\"|(\\S+))", RegexOptions.IgnoreCase)) {
			var name = tagMatch.Groups[1].Success ? tagMatch.Groups[1].Value : tagMatch.Groups[2].Value;
			if (name.Length > 0) tags.Add(name);
			text = text.Replace(tagMatch.Value, "");
		}

		return new SearchQuery(Regex.Replace(text, @"\s+", " ").Trim(), typeFilter, tags);
	}

	/**
	 * @brief True when @p file carries every tag named in @p terms (AND)
	 * @param file   Card
	 * @param terms  Tag names
	 * @return Match
	 */
	private static bool MatchesTagTerms(AssetFile file, IReadOnlyList<string> terms) {
		if (file.TagIds.Count == 0) return false;
		foreach (var term in terms)
			if (AssetBrowserSettings.ByName(term) is not { } tag || !file.TagIds.Contains(tag.Id))
				return false;
		return true;
	}

	/**
	 * @brief Type filter test, types registered after construction have no filter and always show
	 * @param def  Type, null for unknown
	 * @return Visibility
	 */
	private bool IsTypeVisible(BaseAsset? def) {
		if (def is null) return m_unknownFilter.IsEnabled;
		return Filters.FirstOrDefault(f => f.Definition == def)?.IsEnabled ?? true;
	}

	/**
	 * @brief Builds the tag filter predicate: a file shows if any of its tags is on (OR), or if it's untagged and
	 * "Untagged" is on
	 * @return Predicate
	 */
	private Func<AssetFile, bool> BuildTagVisibility() {
		if (!HasTags || TagFilters.All(f => f.IsEnabled)) return _ => true;

		var showUntagged = TagFilters.FirstOrDefault(f => f.IsUntagged)?.IsEnabled ?? true;
		var enabled = TagFilters.Where(f => f is { IsUntagged: false, IsEnabled: true })
			.Select(f => f.Tag!.Id)
			.ToHashSet();
		return file => {
			var tags = file.Tags;
			return tags.Count == 0 ? showUntagged : tags.Any(t => enabled.Contains(t.Id));
		};
	}

	/**
	 * @brief Sorts by AssetBrowserSettings.SortBy: name, type then name, or newest first
	 * @param files  Files
	 * @return Sorted files
	 */
	private static IEnumerable<AssetFile> SortFiles(IEnumerable<AssetFile> files) {
		return AssetBrowserSettings.SortBy switch {
			AssetSortBy.Type => files
				.OrderBy(f => f.Definition?.DisplayName ?? "￿", StringComparer.OrdinalIgnoreCase)
				.ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
				.ThenBy(f => f.Name, StringComparer.Ordinal),
			AssetSortBy.Modified => files
				.OrderByDescending(f => f.ModifiedAt, StringComparer.Ordinal)
				.ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase),
			_ => files
				.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
				.ThenBy(f => f.Name, StringComparer.Ordinal)
		};
	}

	/**
	 * @brief Folders by name and sorted files, folders first unless FoldersFirst is off
	 * @param folders  Subfolders
	 * @param files    Files
	 * @return Grid items
	 */
	private static IEnumerable<object> SortEntries(IEnumerable<AssetFolder> folders, IEnumerable<AssetFile> files) {
		var sortedFolders = folders
			.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
			.ThenBy(f => f.Name, StringComparer.Ordinal)
			.ToList();
		var sortedFiles = SortFiles(files).Cast<object>();
		return AssetBrowserSettings.FoldersFirst
			? sortedFolders.Cast<object>().Concat(sortedFiles)
			: sortedFiles.Concat(sortedFolders);
	}

	/**
	 * @brief Parsed search box text
	 * @param Text  Free text, fuzzy-matched against file names
	 * @param Type  Type from `Type=`, or null
	 * @param Tags  Tag names from `Tag=` terms
	 * @return The new query record
	 */
	private sealed record SearchQuery(string Text, BaseAsset? Type, IReadOnlyList<string> Tags);

	private enum ClipMode { None/**< Empty. */, Copy/**< Paste copies with new UIDs. */, Cut/**< Paste moves and keeps UIDs. */ }
}
