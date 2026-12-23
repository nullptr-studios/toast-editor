/**
 * @file SearchableTreeItem.cs
 * @author Xein
 * @date 19 Jun 2026
 * @brief Base for picker tree rows that filter themselves and their children by a fuzzy query
 * @ingroup editor_components
 */

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Collections;
using editor.Components.Modals;

namespace editor.Components.Elements;

/**
 * @brief Tree node with a full child list and a filtered view of it, used by the hierarchy and node-type pickers
 *
 * Subclasses (HierarchyDisplayItem, NodeDisplayItem) set Name and AllChildren in their constructor
 * and call InitSegments(). The picker calls UpdateFilter() on the roots whenever the search text
 * changes; a row stays visible if its own name matches or any descendant does, so you always see the
 * path down to a match.
 * @tparam T The concrete subclass (curiously recurring pattern), so children are typed
 * @mainthread
 * @ingroup editor_components
 */
public abstract class SearchableTreeItem<T> : IPickerNode where T : SearchableTreeItem<T> {
	public bool IsExpanded { get; set; } = true;
	IEnumerable IPickerNode.VisibleChildren => FilteredChildren;
	public string Name { get; protected init; } = "";
	public List<T> AllChildren { get; protected init; } = [];
	public ObservableCollection<T> FilteredChildren { get; } = [];
	public ObservableCollection<TextSegment> Segments { get; } = [];

	protected void InitSegments() {
		Segments.Add(new TextSegment(Name, false));
	}

	/**
	 * @brief Refilters this subtree, depth first
	 * @param query Search text; blank shows everything
	 * @return True if this row or any descendant matches, so the parent keeps it
	 */
	public bool UpdateFilter(string query) {
		// Blank query: restore every child (recursing so their highlights clear too) and drop
		// this row's highlight.
		if (string.IsNullOrWhiteSpace(query)) {
			FilteredChildren.Clear();
			foreach (var c in AllChildren) {
				c.UpdateFilter(query);
				FilteredChildren.Add(c);
			}

			Segments.Clear();
			Segments.Add(new TextSegment(Name, false));
			return true;
		}

		// Highlight our own match (or show the plain name), then filter children. Every child is
		// visited even after a match so all highlights stay current.
		var own = FuzzyMatcher.Segments(Name, query);
		Segments.Clear();
		foreach (var segment in own ?? [new TextSegment(Name, false)]) Segments.Add(segment);

		var visible = AllChildren.Where(c => c.UpdateFilter(query)).ToList();
		FilteredChildren.Clear();
		foreach (var c in visible) FilteredChildren.Add(c);

		return own is not null || visible.Count > 0;
	}
}
