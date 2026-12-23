/**
 * @file LayoutModel.cs
 * @author Xein
 * @date 1 Aug 2026
 * @brief JSON shape of a saved dock layout (`cache://layouts/<name>.json`)
 * @ingroup editor_workspace
 */

using System.Collections.Generic;

namespace editor.Workspace;

/**
 * @brief One saved layout: both dock trees plus the drawer height
 *
 * Written by LayoutStore with System.Text.Json (indented, nulls omitted, case-insensitive on read).
 * Files with a Version above 1 are ignored.
 * @ingroup editor_workspace
 */
public sealed class LayoutFile {
	public int Version { get; set; } = 1;
	public string Name { get; set; } = "";
	public LayoutNode? Main { get; set; }
	public LayoutNode? Toast { get; set; }
	public double ToastZoneHeight { get; set; } = 400;
}

/**
 * @brief One dock in the tree, #Kind decides which fields are used
 *
 * Tools are stored by id only and resolved against the live tool instances when the layout is built, so
 * a layout never carries panel state. Workspace tabs aren't stored at all: the document dock is a
 * placeholder (`IsPrimary`) that the real tab dock gets swapped into.
 * @ingroup editor_workspace
 */
public sealed class LayoutNode {
	public const string KindRoot = "Root";
	public const string KindProportional = "Proportional";
	public const string KindSplitter = "Splitter";
	public const string KindTool = "Tool";
	public const string KindDocument = "Document";

	public string Kind { get; set; } = "";
	public string? Id { get; set; }

	public double? Proportion { get; set; }

	public string? Orientation { get; set; }
	public string? Alignment { get; set; }
	public string? GripMode { get; set; }
	public bool IsPrimary { get; set; }

	public List<string>? Dockables { get; set; }
	public string? ActiveDockable { get; set; }
	public List<LayoutNode>? Children { get; set; }

	public List<LayoutWindowNode>? Windows { get; set; }
	public List<string>? LeftPinned { get; set; }
	public List<string>? RightPinned { get; set; }
	public List<string>? TopPinned { get; set; }
	public List<string>? BottomPinned { get; set; }
}

/**
 * @brief A floating dock window and its own tree
 * @ingroup editor_workspace
 */
public sealed class LayoutWindowNode {
	public string? Id { get; set; }
	public double X { get; set; }
	public double Y { get; set; }
	public double Width { get; set; }
	public double Height { get; set; }
	public bool Topmost { get; set; }
	public string? Title { get; set; }
	public LayoutNode? Layout { get; set; }
}
