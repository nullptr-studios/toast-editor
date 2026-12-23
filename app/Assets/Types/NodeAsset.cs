/**
 * @file NodeAsset.cs
 * @author Xein
 * @date 27 Jun 2026
 * @brief Built-in type for node prefabs (`.tnode`)
 * @ingroup editor_assets
 */

using System.Collections.Generic;
using Lucide.Avalonia;

namespace editor.Assets.Types;

/**
 * @brief `node`: a prefab or scene, opened as a workspace tab; created from the hierarchy, not the New menu
 * @ingroup editor_assets
 * @see @ref manual_nodes
 */
public sealed class NodeAsset : BaseAsset {
	public override string Type => "node";
	public override string Extension => ".tnode";
	public override string DisplayName => "Node";
	public override string ChipText => "NODE";
	public override string ChipColor => "Red";
	public override LucideIconKind Icon => LucideIconKind.Box;
	public override bool CanBeCreated => false;
	public override string Category => "";
	public override bool HasThumbnail => true;
	public override bool CanBeEdited => true;
	public override string EditorTool => "NodeEditor";
	public override string SchemaPath => "";
	public override IReadOnlyList<string> CppTypeNames => ["Prefab", "Node"];

	/**
	 * @brief Does nothing; node thumbnails are captured from the viewport when the prefab is saved (NodeThumbnails)
	 * @param realPath  Unused
	 * @param uid       Unused
	 */
	public override void GenerateThumbnail(string realPath, string uid) { }
}
