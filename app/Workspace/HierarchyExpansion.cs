/**
 * @file HierarchyExpansion.cs
 * @author Xein
 * @date 08 Dec 2026
 * @brief Animates rows sliding open or shut when a tree node is expanded or collapsed
 * @ingroup editor_workspace
 */

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Avalonia.Threading;

namespace editor.Workspace;

/**
 * @brief Runs one 180 ms expand/collapse animation at a time over a flat row list
 *
 * The tree is a flat list with a depth per row, so a node's children are the rows after it with a greater
 * depth. The animation scales their IHierarchyRow::VisualHeight between 0 and
 * HierarchyConnectorLayer::RowHeight with an ease-out cubic curve, and redraws the connector lines every
 * tick so they follow. Starting a new toggle finishes the running one first.
 * @mainthread
 * @ingroup editor_workspace
 */
public sealed class HierarchyExpansion {
	private DispatcherTimer? m_timer;
	private Action? m_finish;
	public void Complete() {
		m_timer?.Stop();
		m_timer = null;
		var finish = m_finish;
		m_finish = null;
		finish?.Invoke();
	}

	/**
	 * @brief Expands or collapses @p row with an animation
	 *
	 * Expanding calls @p toggle first so the children exist in @p rows, then grows them from 0. Collapsing
	 * shrinks the children first and calls @p toggle at the end, so they stay visible while they shrink.
	 * @tparam TRow       Row type
	 * @param row        Row being toggled
	 * @param rows       The flat, visible row list
	 * @param collapsing True to collapse
	 * @param toggle     Flips the row's expanded state in the view model
	 * @param connector  Connector layer to redraw each tick
	 */
	public void Toggle<TRow>(TRow row, IList<TRow> rows, bool collapsing, Action toggle, HierarchyConnectorLayer connector) where TRow : IHierarchyRow {
		Complete();
		// expanding: materialize the children before we look for them
		if (!collapsing) toggle();
		var index = rows.IndexOf(row);
		if (index < 0) return;
		// the subtree is the run of rows right after this one that sit deeper than it
		var descendants = rows.Skip(index + 1).TakeWhile(child => child.Depth > row.Depth).ToArray();
		if (descendants.Length == 0) { if (collapsing) toggle(); return; }
		// start state: full height when collapsing, zero when expanding
		foreach (var child in descendants) child.VisualHeight = collapsing ? HierarchyConnectorLayer.RowHeight : 0;
		// the end state always restores full height; a collapse only removes the rows at this point
		m_finish = () => {
			foreach (var child in descendants) child.VisualHeight = HierarchyConnectorLayer.RowHeight;
			if (collapsing) toggle();
			connector.RefreshGeometry();
		};
		// time-based rather than tick-counted, so a slow frame doesn't stretch the animation
		var clock = Stopwatch.StartNew();
		m_timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(8) };
		m_timer.Tick += (_, _) => {
			var t = Math.Min(clock.Elapsed.TotalMilliseconds / 180, 1);
			var progress = 1 - Math.Pow(1 - t, 3);
			foreach (var child in descendants) child.VisualHeight = HierarchyConnectorLayer.RowHeight * (collapsing ? 1 - progress : progress);
			connector.RefreshGeometry();
			if (t >= 1) Complete();
		};
		connector.RefreshGeometry();
		m_timer.Start();
	}
}
