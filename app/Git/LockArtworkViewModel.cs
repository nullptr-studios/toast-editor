/**
 * @file LockArtworkViewModel.cs
 * @author Xein
 * @date 10 Oct 2026
 * @brief View model of the Lock Artwork window: a checkable folder tree of unlocked, lockable files under `artwork/`
 * @ingroup editor_git
 */

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using editor.Assets;
using editor.Components.Elements;

namespace editor.Git;

/**
 * @brief A file in the Lock Artwork tree, with a checkbox
 * @ingroup editor_git
 */
public partial class ArtworkRow : GitFileRow {
	[ObservableProperty] private bool m_isChecked;

	/**
	 * @brief Makes the row
	 * @param path  File path
	 * @param git   Git service, for the status badge
	 */
	public ArtworkRow(string path, GitService git) : base(path, git.RepoRoot, git.GetAssetStatus(path)) { }
	public bool IsExpanded { get; set; }
}

/**
 * @brief A folder in the Lock Artwork tree with a tri-state checkbox over every file below it
 * @ingroup editor_git
 */
public partial class ArtworkFolder : ObservableObject {
	private readonly Action<ArtworkFolder> m_expandedChanged;
	[ObservableProperty] private bool m_isExpanded;

	/**
	 * @brief Makes the folder
	 * @param name             Folder name
	 * @param key              Path below `artwork/` with `/` separators; remembers expansion across rebuilds
	 * @param expandedChanged  Expansion callback
	 */
	public ArtworkFolder(string name, string key, Action<ArtworkFolder> expandedChanged) {
		Name = name;
		Key = key;
		m_expandedChanged = expandedChanged;
	}

	public string Name { get; }
	public string Key { get; }
	public ObservableCollection<object> Children { get; } = [];
	public List<ArtworkRow> Files { get; } = [];
	public string Count => $"({Files.Count})";

	public bool? IsChecked {
		get {
			var ticked = Files.Count(f => f.IsChecked);
			return ticked == 0 ? false : ticked == Files.Count ? true : null;
		}
		set {
			var target = IsChecked is null ? true : value ?? false;
			foreach (var file in Files) file.IsChecked = target;
		}
	}

	public void RaiseCheckedChanged() {
		OnPropertyChanged(nameof(IsChecked));
	}

	/**
	 * @brief Reports expansion to the window model
	 * @param value  New state
	 */
	partial void OnIsExpandedChanged(bool value) {
		m_expandedChanged(this);
	}
}

/**
 * @brief The Lock Artwork window: tick files or folders under `artwork/` and lock them in one go
 *
 * Only lockable files (per `.gitattributes`) that nobody has locked are
 * listed, `.meta` files excluded. A search box fuzzy-filters by path and
 * opens every folder while it's in use. "Expand all" / "Collapse all"
 * (collapse keeps the selected node's folders open). The button reads
 * "Lock N selected"; locking runs four at a time with a progress bar.
 * If all succeed the window closes; otherwise it shows "Locked X of Y. Z
 * couldn't be locked, most likely because someone else locked them first"
 * and reloads, so what got locked drops off and the failures stay.
 *
 * @mainthread
 * @ingroup editor_git
 * @see LockArtworkWindow, GitService.LockManyAsync
 */
public partial class LockArtworkViewModel : ObservableObject {
	private readonly GitService m_git;
	private readonly HashSet<string> m_expanded = new(StringComparer.OrdinalIgnoreCase);
	private List<ArtworkRow> m_all = [];
	private Dictionary<ArtworkRow, List<ArtworkFolder>> m_ancestors = new();
	private bool m_building;
	private List<ArtworkFolder> m_folders = [];

	[ObservableProperty] private string m_error = "";
	[ObservableProperty] private bool m_isBusy;
	[ObservableProperty] private bool m_isLoading = true;
	[ObservableProperty] private double m_progress;
	[ObservableProperty] private string m_searchText = "";
	[ObservableProperty] private object? m_selectedNode;

	/**
	 * @brief Starts scanning `artwork/` in the background
	 * @param git  Git service
	 */
	public LockArtworkViewModel(GitService git) {
		m_git = git;
		_ = LoadAsync();
	}

	public ObservableCollection<object> Roots { get; } = [];

	public int CheckedCount => m_all.Count(r => r.IsChecked);
	public bool IsEmpty => !IsLoading && m_all.Count == 0;
	public string LockLabel => CheckedCount == 0 ? "Lock" : $"Lock {CheckedCount} selected";

	public event Action? Done;

	/**
	 * @brief Rebuilds the tree for the new filter
	 * @param value  Filter text
	 */
	partial void OnSearchTextChanged(string value) {
		BuildTree();
	}

	/**
	 * @brief Refreshes the Lock button
	 * @param value  Busy state
	 */
	partial void OnIsBusyChanged(bool value) {
		LockSelectedCommand.NotifyCanExecuteChanged();
	}

	/**
	 * @brief Scans `artwork/` on a pool thread for lockable, unlocked files and rebuilds the tree; checkboxes reset
	 * @return Task
	 */
	private async Task LoadAsync() {
		IsLoading = true;
		var files = await Task.Run(() => m_git.FindLockableFiles(ProjectContext.ArtworkPath));

		foreach (var row in m_all) row.PropertyChanged -= OnRowChanged;
		m_all = files.OrderBy(f => f, StringComparer.OrdinalIgnoreCase).Select(f => new ArtworkRow(f, m_git)).ToList();
		foreach (var row in m_all) row.PropertyChanged += OnRowChanged;

		IsLoading = false;
		BuildTree();
		NotifySelectionChanged();
		OnPropertyChanged(nameof(IsEmpty));
	}

	/**
	 * @brief When a file is ticked, refreshes its folders' tri-state and the button
	 * @param sender  Row
	 * @param e       Changed property
	 */
	private void OnRowChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) {
		if (e.PropertyName != nameof(ArtworkRow.IsChecked) || sender is not ArtworkRow row) return;

		if (m_ancestors.TryGetValue(row, out var folders))
			foreach (var folder in folders) folder.RaiseCheckedChanged();
		NotifySelectionChanged();
	}

	private void NotifySelectionChanged() {
		OnPropertyChanged(nameof(CheckedCount));
		OnPropertyChanged(nameof(LockLabel));
		LockSelectedCommand.NotifyCanExecuteChanged();
	}

	/**
	 * @brief Remembers a folder the user opened or closed, unless we're building or searching
	 * @param folder  Folder
	 */
	private void OnFolderExpanded(ArtworkFolder folder) {
		if (m_building || SearchText.Length > 0) return;
		if (folder.IsExpanded) m_expanded.Add(folder.Key);
		else m_expanded.Remove(folder.Key);
	}

	private void BuildTree() {
		// For each file that matches the filter, walk its path below
		// artwork/, creating folder nodes on first sight (open when searching
		// or remembered as open). The file is added to its parent's children
		// and to every ancestor's Files, so tri-state checks are a count, and
		// the ancestor chain is kept for cheap refreshes. Then sort each
		// folder (folders first, then by name) and publish the root's
		// children. Check state lives on the rows, so it survives a rebuild.
		m_building = true;
		var searching = SearchText.Length > 0;
		var root = new ArtworkFolder("", "", OnFolderExpanded);
		var folders = new Dictionary<string, ArtworkFolder>(StringComparer.OrdinalIgnoreCase) { [""] = root };
		var ancestors = new Dictionary<ArtworkRow, List<ArtworkFolder>>();

		foreach (var row in m_all) {
			if (!FuzzyMatcher.Matches(row.RelPath, SearchText)) continue;

			var relative = Path.GetRelativePath(ProjectContext.ArtworkPath, row.Key);
			var parts = relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
			var chain = new List<ArtworkFolder> { root };
			var parent = root;
			var key = "";
			for (var i = 0; i < parts.Length - 1; i++) {
				key = key.Length == 0 ? parts[i] : key + "/" + parts[i];
				if (!folders.TryGetValue(key, out var folder)) {
					folder = new ArtworkFolder(parts[i], key, OnFolderExpanded) {
						IsExpanded = searching || m_expanded.Contains(key)
					};
					folders[key] = folder;
					parent.Children.Add(folder);
				}

				chain.Add(folder);
				parent = folder;
			}

			parent.Children.Add(row);
			foreach (var folder in chain) folder.Files.Add(row);
			ancestors[row] = chain;
		}

		m_ancestors = ancestors;
		m_folders = folders.Values.Where(f => !ReferenceEquals(f, root)).ToList();
		foreach (var folder in folders.Values) SortChildren(folder);

		Roots.Clear();
		foreach (var child in root.Children) Roots.Add(child);
		m_building = false;
	}

	/**
	 * @brief Sorts a folder's children: folders first, then files, each by name
	 * @param folder  Folder
	 */
	private static void SortChildren(ArtworkFolder folder) {
		var sorted = folder.Children
			.OrderBy(c => c is ArtworkFolder ? 0 : 1)
			.ThenBy(c => c is ArtworkFolder f ? f.Name : ((ArtworkRow)c).Name, StringComparer.OrdinalIgnoreCase)
			.ToList();
		folder.Children.Clear();
		foreach (var child in sorted) folder.Children.Add(child);
	}

	[RelayCommand]
	private void ExpandAll() {
		foreach (var folder in m_folders) folder.IsExpanded = true;
	}

	[RelayCommand]
	private void CollapseAll() {
		foreach (var folder in m_folders) folder.IsExpanded = IsOnPathTo(folder, SelectedNode);
	}

	/**
	 * @brief Whether a folder is the selected node or one of its ancestors
	 * @param folder    Folder
	 * @param selected  Selected node
	 * @return True if collapsing it would hide the selection
	 */
	private bool IsOnPathTo(ArtworkFolder folder, object? selected) {
		return selected switch {
			ArtworkRow row => m_ancestors.TryGetValue(row, out var chain) && chain.Contains(folder),
			ArtworkFolder other => ReferenceEquals(folder, other) || other.Key.StartsWith(folder.Key + "/", StringComparison.OrdinalIgnoreCase),
			_ => false
		};
	}

	/**
	 * @brief Enables the Lock button
	 * @return True when idle with at least one file ticked
	 */
	private bool CanLock() {
		return !IsBusy && CheckedCount > 0;
	}

	/**
	 * @brief Locks every ticked file, showing progress; closes on full success
	 * @return Task
	 */
	[RelayCommand(CanExecute = nameof(CanLock))]
	private async Task LockSelected() {
		var chosen = m_all.Where(r => r.IsChecked).Select(r => r.Key).ToList();
		if (chosen.Count == 0) return;

		IsBusy = true;
		Error = "";
		Progress = 0;
		try {
			var outcome = await m_git.LockManyAsync(chosen,
				(done, total) => Dispatcher.UIThread.Post(() => Progress = (double)done / total * 100));

			if (outcome.Failed == 0) {
				Done?.Invoke();
				return;
			}

			Error = $"Locked {outcome.Locked} of {chosen.Count}. {outcome.Failed} couldn't be locked, most likely " +
			        $"because someone else locked them first:\n{outcome.FirstError}";
			await LoadAsync(); // what got locked drops off the list, what failed stays
		} finally {
			IsBusy = false;
		}
	}
}
