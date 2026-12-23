/**
 * @file HierarchyPickerViewModel.cs
 * @author Xein
 * @date 26 Jun 2026
 * @brief View model for picking a node from the scene hierarchy
 * @ingroup editor_components
 */

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using editor.Components.Elements;
using editor.Engine;
using editor.Workspace;

namespace editor.Components.Modals;

/**
 * @brief A hierarchy node as a picker row: name, icon, color and whether it can be picked
 * @ingroup editor_components
 */
public class HierarchyDisplayItem : SearchableTreeItem<HierarchyDisplayItem> {
	/**
	 * @brief Copies @p element and builds its children recursively
	 * @param element Source node
	 * @param exclude Node that can't be picked, along with its descendants
	 * @param allowedType Type that can be picked (with subtypes), or null for any
	 * @param excludedByAncestor True when an ancestor is @p exclude
	 */
	public HierarchyDisplayItem(
		HierarchyElement element, HierarchyElement? exclude, string? allowedType,
		bool excludedByAncestor = false) {
		Name = element.Name;
		Uid = element.Uid;
		Type = element.Type;
		IsExcluded = excludedByAncestor || element == exclude;
		IsTypeAllowed = string.IsNullOrEmpty(allowedType) ||
			ReflectionDatabase.IsTypeOrSubtypeOf(element.Type, allowedType);

		Color = ReflectionDatabase.ResolveColor(element.Type);
		var iconName = ReflectionDatabase.ResolveIcon(element.Type);
		Icon = NodeIconCache.Get(iconName);

		AllChildren = element.PickerChildren.Select(c => new HierarchyDisplayItem(c, exclude, allowedType, IsExcluded))
			.ToList();
		foreach (var c in AllChildren) FilteredChildren.Add(c);
		InitSegments();
	}

	public string Uid { get; }
	public string Type { get; }
	public string Color { get; }
	public Bitmap? Icon { get; }
	public bool IsExcluded { get; }
	public bool IsTypeAllowed { get; }
	public bool IsSelectable => !IsExcluded && IsTypeAllowed;
	public double Opacity => IsSelectable ? 1.0 : 0.4;
}

/**
 * @brief Tree of HierarchyDisplayItem roots for HierarchyTree; returns a node uid
 * @ingroup editor_components
 */
public class HierarchyPickerViewModel : PickerViewModel {
	private readonly List<HierarchyDisplayItem> m_roots;

	/**
	 * @param roots        Top-level nodes
	 * @param exclude      Node that can't be picked
	 * @param allowedType  Pickable type, or null
	 */
	public HierarchyPickerViewModel(
		IEnumerable<HierarchyElement> roots,
		HierarchyElement? exclude = null, string? allowedType = null) {
		m_roots = roots.Select(r => new HierarchyDisplayItem(r, exclude, allowedType)).ToList();
	}

	public override string WindowTitle => "Select a Node...";
	public override IEnumerable Items => m_roots;

	/**
	 * @brief Filters every root's subtree
	 * @param query  Search text
	 */
	public override void UpdateFilter(string query) {
		foreach (var r in m_roots) r.UpdateFilter(query);
	}

	/**
	 * @param item  Row item
	 * @return True for allowed, non-excluded nodes
	 */
	public override bool IsSelectable(object? item) {
		return item is HierarchyDisplayItem { IsSelectable: true };
	}

	/**
	 * @param selected  Accepted row
	 * @return The node uid
	 */
	public override string? GetResult(object? selected) {
		return (selected as HierarchyDisplayItem)?.Uid;
	}
}
