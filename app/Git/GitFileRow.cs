/**
 * @file GitFileRow.cs
 * @author Xein
 * @date 10 Oct 2026
 * @brief Base row view model for file lists in the git windows: name, path, type chip and status
 * @ingroup editor_git
 */

using System;
using System.Collections.Generic;
using System.IO;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using editor.Assets;
using editor.Assets.Types;

namespace editor.Git;

/**
 * @brief One file in a git list; an asset and its `.meta` share a row: Key is the asset path and Members holds both changes
 * @ingroup editor_git
 */
public partial class GitFileRow : ObservableObject {
	[ObservableProperty] private GitFileStatus m_status;

	/**
	 * @brief Builds the row and works out its labels
	 *
	 * RelPath is the virtual path (`assets://...`) when the file is in a
	 * project database, else repo-relative. The chip shows the asset type's
	 * chip text in its type color, or the bare extension upper-cased in gray.
	 *
	 * @param key       Absolute path without `.meta`
	 * @param repoRoot  Repo root
	 * @param status    Initial status
	 */
	public GitFileRow(string key, string repoRoot, GitFileStatus status = GitFileStatus.None) {
		Key = key;
		Status = status;
		Name = Path.GetFileName(key);
		RelPath = ProjectContext.ToVirtual(key) ?? GitParsers.Rel(repoRoot, key);

		var ext = AssetTypeRegistry.GetExtension(Name);
		var definition = AssetTypeRegistry.ByExtension(ext);
		if (definition is not null) {
			TypeLabel = definition.ChipText;
			TypeBrush = GitStatusStyle.Brush(definition.ChipColor);
		} else {
			var plain = Path.GetExtension(Name).TrimStart('.');
			TypeLabel = plain.Length == 0 ? "FILE" : plain.ToUpperInvariant();
			TypeBrush = GitStatusStyle.Brush("TextMuted");
		}
	}

	public string Key { get; }
	public string Name { get; }
	public string RelPath { get; }
	public string TypeLabel { get; }
	public IBrush TypeBrush { get; }
	public List<GitChange> Members { get; } = [];

	/**
	 * @brief Row key of a path: drops a trailing `.meta` so a sidecar groups with its asset
	 * @param path  Path
	 * @return Asset path
	 */
	public static string KeyOf(string path) {
		return path.EndsWith(".meta", StringComparison.OrdinalIgnoreCase) ? path[..^".meta".Length] : path;
	}
}
