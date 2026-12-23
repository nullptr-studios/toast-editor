/**
 * @file PickerRow.cs
 * @author Xein
 * @date 10 Oct 2026
 * @brief Tree flattening for the picker list, plus a node icon cache
 * @ingroup editor_components
 */

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using editor.Engine;

namespace editor.Components.Modals;

/**
 * @brief Implemented by picker items that can have children or a thumbnail
 * @ingroup editor_components
 */
public interface IPickerNode {
	bool IsExpanded { get; set; }
	bool IsFolder => false;
	IEnumerable VisibleChildren { get; }
	string? ThumbnailUid => null;
}

/**
 * @brief One line of the picker list: an item plus its depth, expansion and indent
 *
 * The picker uses a ListBox of rows rather than a TreeView, so keyboard navigation and selection
 * work the same in list and tree mode.
 * @ingroup editor_components
 */
public sealed class PickerRow {
	private const double IndentStep = 16;

	/**
	 * @param node         The item
	 * @param depth        Tree depth
	 * @param hasChildren  Whether it has visible children
	 */
	private PickerRow(object node, int depth, bool hasChildren) {
		Node = node;
		HasChildren = hasChildren;
		var picker = node as IPickerNode;
		IsExpanded = picker?.IsExpanded ?? false;
		IsFolder = picker?.IsFolder ?? false;
		Indent = new Thickness(depth * IndentStep, 0, 0, 0);
	}

	public object Node { get; }
	public bool HasChildren { get; }
	public bool IsExpanded { get; }
	public bool IsFolder { get; }
	public Thickness Indent { get; }
	public string? ThumbnailUid => (Node as IPickerNode)?.ThumbnailUid;

	/**
	 * @brief Walks the trees depth first, skipping children of collapsed nodes
	 * @param roots  Top-level items
	 * @return Rows in display order
	 */
	public static List<PickerRow> Flatten(IEnumerable roots) {
		var rows = new List<PickerRow>();
		foreach (var root in roots) Add(rows, root, 0);
		return rows;
	}

	/**
	 * @brief Appends @p node and, if expanded, its visible children
	 * @param rows   Output
	 * @param node   Item
	 * @param depth  Its depth
	 */
	private static void Add(List<PickerRow> rows, object node, int depth) {
		if (node is not IPickerNode picker) {
			rows.Add(new PickerRow(node, depth, false));
			return;
		}

		var children = picker.VisibleChildren.Cast<object>().ToList();
		rows.Add(new PickerRow(node, depth, children.Count > 0));
		if (!picker.IsExpanded) return;
		foreach (var child in children) Add(rows, child, depth + 1);
	}
}

/**
 * @brief Loads node type icons (Resources/node_icons/2x) once and shares them
 * @mainthread
 * @ingroup editor_components
 */
public static class NodeIconCache {
	private static readonly Dictionary<string, Bitmap> s_icons = [];

	/**
	 * @param iconName  Icon file name without extension
	 * @return The icon, or Circle.png with a logged warning if it can't load
	 */
	public static Bitmap Get(string iconName) {
		if (s_icons.TryGetValue(iconName, out var cached)) return cached;
		Bitmap icon;
		try {
			icon = Load(iconName);
		} catch (Exception ex) {
			Log.Warn($"Failed to load node icon {iconName}: {ex.Message}");
			icon = s_icons.TryGetValue("Circle", out var circle) ? circle : Load("Circle");
			s_icons["Circle"] = icon;
		}

		s_icons[iconName] = icon;
		return icon;
	}

	/**
	 * @param iconName  Icon name
	 * @return The bitmap; throws if the resource doesn't exist
	 */
	private static Bitmap Load(string iconName) {
		return new Bitmap(AssetLoader.Open(new Uri($"avares://editor/Resources/node_icons/2x/{iconName}.png")));
	}
}
