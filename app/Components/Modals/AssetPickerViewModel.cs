/**
 * @file AssetPickerViewModel.cs
 * @author Xein
 * @date 10 Oct 2026
 * @brief View model for picking an asset, as a flat list or a folder tree
 * @ingroup editor_components
 */

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia.Media;
using editor.Assets;
using editor.Components.Elements;

namespace editor.Components.Modals;

/**
 * @brief One asset row: name with match highlights, virtual path, type badge, optional thumbnail
 * @ingroup editor_components
 */
public class AssetPickerItem : IPickerNode {
	/**
	 * @brief Stores the row data
	 * @param uid           Asset uid
	 * @param name          Display name
	 * @param path          Virtual path
	 * @param typeColor     Type badge color
	 * @param typeLabel     Type badge text
	 * @param hasThumbnail  Whether the asset type renders thumbnails
	 * @param showPath      Show the path under the name (off in tree mode, where the folders say it)
	 */
	public AssetPickerItem(
		string uid, string name, string path, IBrush typeColor, string typeLabel, bool hasThumbnail,
		bool showPath = true) {
		Uid = uid;
		Name = name;
		Path = path;
		TypeColor = typeColor;
		TypeLabel = typeLabel;
		HasThumbnail = hasThumbnail;
		ShowPath = showPath;
		Segments = [new TextSegment(name, false)];
	}

	public string Uid { get; }
	public string Name { get; }
	public string Path { get; }
	public IBrush TypeColor { get; }
	public string TypeLabel { get; }
	public bool HasThumbnail { get; }
	public bool ShowPath { get; }
	public IReadOnlyList<TextSegment> Segments { get; private set; }

	public bool IsExpanded { get; set; }
	IEnumerable IPickerNode.VisibleChildren => Array.Empty<object>();
	string? IPickerNode.ThumbnailUid => HasThumbnail ? Uid : null;

	/**
	 * @brief Re-highlights the name
	 * @param query  Search text
	 * @return True if the name matches (or the query is blank)
	 */
	public bool UpdateSegments(string query) {
		if (string.IsNullOrWhiteSpace(query)) {
			Segments = [new TextSegment(Name, false)];
			return true;
		}

		if (FuzzyMatcher.Segments(Name, query) is not { } segments) return false;
		Segments = segments;
		return true;
	}
}

/**
 * @brief Folder row in tree mode, holding subfolders then assets, each sorted by name
 * @ingroup editor_components
 */
public class AssetTreeNode : IPickerNode {
	private readonly List<object> m_children = [];
	private readonly List<object> m_visible = [];

	private AssetTreeNode(string name) {
		Name = name;
	}

	public string Name { get; }
	public bool IsExpanded { get; set; } = true;
	public bool IsFolder => true;
	IEnumerable IPickerNode.VisibleChildren => m_visible;

	/**
	 * @brief Builds a folder subtree, dropping folders with nothing accepted in them
	 * @param name    Node name
	 * @param folder  Folder on disk
	 * @param accept  Asset filter
	 * @return The node, or null if empty
	 */
	public static AssetTreeNode? Build(string name, AssetFolder folder, Func<AssetFile, bool> accept) {
		var node = new AssetTreeNode(name);
		foreach (var sub in PickerOrdering.ByName(folder.SubFolders, sub => sub.Name))
			if (Build(sub.Name, sub, accept) is { } child)
				node.m_children.Add(child);

		foreach (var file in PickerOrdering.ByName(folder.Files, file => file.Name).Where(accept)) {
			var real = file.Filepath[..^5];
			node.m_children.Add(new AssetPickerItem(
				file.Uid!, file.Name, ProjectContext.ToVirtual(real) ?? real,
				file.TypeColor, file.TypeLabel, file.Definition?.HasThumbnail == true, false));
		}

		if (node.m_children.Count == 0) return null;
		node.m_visible.AddRange(node.m_children);
		return node;
	}

	/**
	 * @brief Filters children recursively; folders stay if anything inside matches, folder names themselves aren't
	 * matched
	 * @param query  Search text
	 * @return True if anything is visible
	 */
	public bool UpdateFilter(string query) {
		m_visible.Clear();
		foreach (var child in m_children) {
			var matched = child switch {
				AssetTreeNode folder => folder.UpdateFilter(query),
				AssetPickerItem item => item.UpdateSegments(query),
				_ => false
			};
			if (matched) m_visible.Add(child);
		}

		return m_visible.Count > 0;
	}
}

/**
 * @brief Lists every asset under the project and core roots, optionally limited to one or two types; returns a uid
 *
 * Builds both the flat list and the folder tree up front, scanning the disk once per root. The
 * list/tree choice is static, so it carries over to the next picker opened this session. Lua
 * definition files (`.d.lua`) and assets without a uid are skipped.
 * @mainthread
 * @ingroup editor_components
 */
public class AssetPickerViewModel : PickerViewModel {
	private static bool s_treeMode;

	private readonly List<AssetPickerItem> m_all = [];
	private readonly List<AssetPickerItem> m_filtered = [];
	private readonly List<AssetTreeNode> m_roots = [];
	private readonly List<AssetTreeNode> m_visibleRoots = [];
	private string m_query = "";

	/**
	 * @brief Scans the project and builds the list and tree
	 * @param assetType Type to accept (case-insensitive), or null for every type
	 * @param extraType Second accepted type, such as material_instance alongside material
	 * @param schema    For `data` files: the schema uid their `schema` key must hold (a `Schemas.<name>` slot), or null
	 */
	public AssetPickerViewModel(string? assetType, string? extraType = null, string? schema = null) {
		// Filter: type match (when asked), a uid, and not a .d.lua definition. Filepath is the
		// ".meta" sidecar, hence the [..^5] to get the asset's own path.
		bool Accept(AssetFile file) {
			if (assetType is not null
			    && !string.Equals(file.Definition?.Type, assetType, StringComparison.OrdinalIgnoreCase)
			    && !string.Equals(file.Definition?.Type, extraType, StringComparison.OrdinalIgnoreCase)) return false;
			if (file.Uid is null || file.Filepath[..^5].EndsWith(".d.lua", StringComparison.OrdinalIgnoreCase)) return false;
			return schema is null || file.Definition?.Type != "data" || DataSchemaOf(file.Filepath[..^5]) == schema;
		}

		// Walk each root once; core mounts are named "core://<mount>", others by folder name. The
		// same scan feeds both the tree and the flat list.
		if (ProjectContext.IsInitialized) {
			foreach (var root in ProjectContext.AllRoots) {
				if (!Directory.Exists(root)) continue;
				var folder = new AssetFolder(root);
				var mount = ProjectContext.CoreMounts.FirstOrDefault(m => m.Folder == root);
				var name = mount.Name is { Length: > 0 } ? $"core://{mount.Name}" : Path.GetFileName(root) is { Length: > 0 } n ? n : root;
				if (AssetTreeNode.Build(name, folder, Accept) is { } node) m_roots.Add(node);

				foreach (var file in Flatten(folder).Where(Accept)) {
					var real = file.Filepath[..^5];
					m_all.Add(new AssetPickerItem(
						file.Uid!, file.Name, ProjectContext.ToVirtual(real) ?? real,
						file.TypeColor, file.TypeLabel, file.Definition?.HasThumbnail == true));
				}
			}
		}

		// Same-named assets in different folders sort by path so the order is stable.
		m_all.Sort((a, b) => {
			var result = PickerOrdering.CompareNames(a.Name, b.Name);
			return result != 0 ? result : PickerOrdering.CompareNames(a.Path, b.Path);
		});
		m_roots.Sort((a, b) => PickerOrdering.CompareNames(a.Name, b.Name));

		m_filtered.AddRange(m_all);
		m_visibleRoots.AddRange(m_roots);
		IsTreeMode = s_treeMode;
	}

	public override string WindowTitle => "Select an Asset...";
	public override IEnumerable Items => IsTreeMode ? m_visibleRoots : m_filtered;
	public override bool HasViewToggle => true;

	public override bool IsTreeMode {
		get => s_treeMode;
		set {
			if (s_treeMode == value) return;
			s_treeMode = value;
			ApplyFilter();
		}
	}

	private static readonly System.Text.RegularExpressions.Regex s_schemaKey =
		new(@"^\s*schema\s*=\s*[""']([^""']+)[""']", System.Text.RegularExpressions.RegexOptions.Multiline);

	/**
	 * @param path  Real path of a `.toml` data file
	 * @return Its schema uid, or null if it has none or can't be read
	 */
	private static string? DataSchemaOf(string path) {
		try {
			var match = s_schemaKey.Match(File.ReadAllText(path));
			return match.Success ? match.Groups[1].Value : null;
		} catch (IOException) {
			return null;
		} catch (UnauthorizedAccessException) {
			return null;
		}
	}

	/**
	 * @param folder  Folder to walk
	 * @return Every file under it, depth first
	 */
	private static IEnumerable<AssetFile> Flatten(AssetFolder folder) {
		foreach (var file in folder.Files) yield return file;
		foreach (var sub in folder.SubFolders)
		foreach (var file in Flatten(sub))
			yield return file;
	}

	/**
	 * @brief Stores and applies the query
	 * @param query  Search text
	 */
	public override void UpdateFilter(string query) {
		m_query = query;
		ApplyFilter();
	}

	private void ApplyFilter() {
		if (s_treeMode) {
			m_visibleRoots.Clear();
			m_visibleRoots.AddRange(m_roots.Where(r => r.UpdateFilter(m_query)));
		} else {
			m_filtered.Clear();
			m_filtered.AddRange(m_all.Where(i => i.UpdateSegments(m_query)));
		}
	}

	/**
	 * @param item  Row item
	 * @return True for assets, false for folders
	 */
	public override bool IsSelectable(object? item) {
		return item is AssetPickerItem;
	}

	/**
	 * @param selected  Accepted row
	 * @return The asset uid
	 */
	public override string? GetResult(object? selected) {
		return (selected as AssetPickerItem)?.Uid;
	}
}
