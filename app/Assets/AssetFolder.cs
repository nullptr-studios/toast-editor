/**
 * @file AssetFolder.cs
 * @author Xein
 * @date 05 Jun 2026
 * @brief A folder node of the asset browser's tree, with its subfolders and files
 * @ingroup editor_assets
 */

using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using editor.Git;

namespace editor.Assets;

/**
 * @brief One folder in the asset browser tree
 *
 * Built eagerly: the constructor walks every subfolder, so the whole tree
 * is loaded at once. Files come from the asset database (AssetStore) for
 * content folders, or straight from disk for raw folders like `artwork/`.
 *
 * @ingroup editor_assets
 * @mainthread
 */
public class AssetFolder : INotifyPropertyChanged {
	private bool m_isExpanded;
	private bool m_isSelected;

	/**
	 * @brief Empty folder without scanning
	 * @param name    Display name
	 * @param path    Folder path
	 * @param parent  Parent, or null
	 */
	private AssetFolder(string name, string path, AssetFolder? parent) {
		Name = name;
		Filepath = Path.GetFullPath(path);
		Parent = parent;
	}

	/**
	 * @brief Unscanned folder, for roots that don't exist yet
	 * @param name    Display name
	 * @param path    Folder path
	 * @param parent  Parent, or null
	 * @return The folder
	 */
	internal static AssetFolder Placeholder(string name, string path, AssetFolder? parent = null) {
		return new AssetFolder(name, path, parent);
	}

	/**
	 * @brief Scans a folder and everything below it
	 *
	 * Hidden names (AssetBrowserSettings.IsHidden()) are skipped. Content
	 * folders list one AssetFile per `.meta` the database knows; raw folders
	 * list every file except `.meta`.
	 *
	 * @param path          Real folder path
	 * @param parent        Parent folder, or null for a root (a root syncs AssetStore first)
	 * @param listRawFiles  List files from disk instead of the database
	 */
	public AssetFolder(string path, AssetFolder? parent = null, bool listRawFiles = false) {
		Parent = parent;

		var dirInfo = new DirectoryInfo(Path.GetFullPath(path));
		Name = dirInfo.Name;
		Filepath = dirInfo.FullName;

		foreach (var sub in dirInfo.EnumerateDirectories()
			         .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
			         .ThenBy(d => d.Name, StringComparer.Ordinal)) {
			if (AssetBrowserSettings.IsHidden(sub.Name)) continue;
			SubFolders.Add(new AssetFolder(sub.FullName, this, listRawFiles));
		}

		if (listRawFiles) {
			foreach (var file in dirInfo.EnumerateFiles()
				         .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
				         .ThenBy(f => f.Name, StringComparer.Ordinal)) {
				if (file.Extension == ".meta" || AssetBrowserSettings.IsHidden(file.Name)) continue;
				Files.Add(AssetFile.Raw(file.FullName));
			}

			return;
		}

		// Assets come from the asset database, synced once per tree from the root.
		if (parent is null) AssetStore.Sync();
		var virtualDir = VirtualDirectory(dirInfo.FullName);
		if (virtualDir is null) return;
		foreach (var record in AssetStore.ListDirectory(virtualDir)) {
			var real = ProjectContext.Resolve(record.Virtual);
			if (AssetBrowserSettings.IsHidden(Path.GetFileName(real))) continue;
			var meta = real + ".meta"; // we still get the .meta tho
			if (File.Exists(meta)) Files.Add(new AssetFile(meta));
		}
	}

	/**
	 * @brief Virtual path of a folder, with a trailing slash
	 *
	 * Converts a dummy child path (`<dir>/_`) and strips the `_`, so the
	 * result is e.g. `assets://textures/`.
	 *
	 * @param realDir  Real folder
	 * @return Virtual directory, or null outside every mount
	 */
	private static string? VirtualDirectory(string realDir) {
		var probe = ProjectContext.ToVirtual(Path.Combine(realDir, "_"));
		return probe is null ? null : probe[..^1];
	}

	public string Name { get; set; } = "";
	public string Filepath { get; set; } = "";
	public AssetFolder? Parent { get; }
	public AssetBrowserViewModel? Owner { get; set; }

	public bool CanModify =>
		ProjectContext.IsInitialized &&
		!ProjectContext.IsUnderCore(Filepath) &&
		ProjectContext.IsUnderContentDatabase(Filepath) &&
		!ProjectContext.IsDatabaseRoot(Filepath);

	public GitFileStatus GitStatus => GitService.Current?.GetFolderStatus(Filepath) ?? GitFileStatus.None;

	public void NotifyGitChanged() {
		Notify(nameof(GitStatus));
	}

	public bool IsExpanded {
		get => m_isExpanded;
		set {
			m_isExpanded = value;
			Notify();
		}
	}

	public bool IsSelected {
		get => m_isSelected;
		set {
			m_isSelected = value;
			Notify();
		}
	}

	public ObservableCollection<AssetFolder> SubFolders { get; } = [];
	public ObservableCollection<AssetFile> Files { get; } = [];
	public event PropertyChangedEventHandler? PropertyChanged;

	/**
	 * @brief Raises PropertyChanged
	 * @param name  Property name; the caller's by default
	 */
	private void Notify([CallerMemberName] string? name = null) {
		PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
	}
}
