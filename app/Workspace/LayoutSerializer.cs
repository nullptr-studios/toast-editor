/**
 * @file LayoutSerializer.cs
 * @author Xein
 * @date 1 Aug 2026
 * @brief Converts between live Dock trees and the LayoutNode JSON model
 * @ingroup editor_workspace
 */

using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Dock.Model.Controls;
using Dock.Model.Core;
using Dock.Model.Mvvm;
using editor.Engine;

namespace editor.Workspace;

/**
 * @brief Captures a Dock tree as LayoutNode and rebuilds a tree from one
 *
 * Rebuilding is forgiving on purpose, because layouts outlive extensions: unknown tool ids are logged and
 * dropped, empty floating windows are skipped, splitters left dangling by dropped panels are trimmed, a
 * tool that's both pinned and docked stays docked, and windows saved on a monitor that's gone are moved
 * onto the primary screen.
 * @mainthread
 * @see DockFactory::RebuildLayout, ToastZoneFactory
 * @ingroup editor_workspace
 */
public static class LayoutSerializer {
	/**
	 * @brief Captures a dock and everything below it
	 * @param dock    Dock to capture
	 * @param primary The document dock holding workspace tabs; marked `IsPrimary` in the output
	 * @return The node, or null for null or unsupported dock types
	 */
	public static LayoutNode? Capture(IDock? dock, IDocumentDock? primary) {
		if (dock is null) return null;

		var node = new LayoutNode {
			Id = dock.Id,
			Proportion = double.IsNaN(dock.Proportion) ? null : dock.Proportion
		};

		switch (dock) {
			case IRootDock root:
				node.Kind = LayoutNode.KindRoot;
				node.ActiveDockable = root.ActiveDockable?.Id;
				node.Children = CaptureChildren(root, primary);
				node.Windows = CaptureWindows(root);
				node.LeftPinned = CaptureIds(root.LeftPinnedDockables);
				node.RightPinned = CaptureIds(root.RightPinnedDockables);
				node.TopPinned = CaptureIds(root.TopPinnedDockables);
				node.BottomPinned = CaptureIds(root.BottomPinnedDockables);
				break;

			case IProportionalDock proportional:
				node.Kind = LayoutNode.KindProportional;
				node.Orientation = proportional.Orientation.ToString();
				node.Children = CaptureChildren(proportional, primary);
				break;

			case IToolDock tool:
				node.Kind = LayoutNode.KindTool;
				node.Alignment = tool.Alignment.ToString();
				node.GripMode = tool.GripMode.ToString();
				node.Dockables = CaptureIds(tool.VisibleDockables) ?? [];
				node.ActiveDockable = tool.ActiveDockable?.Id;
				break;

			case IDocumentDock document:
				node.Kind = LayoutNode.KindDocument;
				node.IsPrimary = ReferenceEquals(document, primary);
				break;

			default:
				return null;
		}

		return node;
	}

	/**
	 * @brief Captures the visible children of a dock, splitters included
	 * @param dock    Parent dock
	 * @param primary See Capture()
	 * @return Child nodes in order
	 */
	private static List<LayoutNode> CaptureChildren(IDock dock, IDocumentDock? primary) {
		var children = new List<LayoutNode>();
		if (dock.VisibleDockables is null) return children;

		foreach (var dockable in dock.VisibleDockables)
			switch (dockable) {
				case IProportionalDockSplitter:
					children.Add(new LayoutNode { Kind = LayoutNode.KindSplitter });
					break;
				case IDock child when Capture(child, primary) is { } node:
					children.Add(node);
					break;
			}

		return children;
	}

	/**
	 * @brief Captures the floating windows of a root, with NaN sizes turned into 0
	 * @param root Root dock
	 * @return One node per window
	 */
	private static List<LayoutWindowNode> CaptureWindows(IRootDock root) {
		var windows = new List<LayoutWindowNode>();
		if (root.Windows is null) return windows;

		foreach (var window in root.Windows) {
			if (Capture(window.Layout, null) is not { } layout) continue;
			windows.Add(new LayoutWindowNode {
				Id = window.Id,
				X = Finite(window.X),
				Y = Finite(window.Y),
				Width = Finite(window.Width),
				Height = Finite(window.Height),
				Topmost = window.Topmost,
				Title = window.Title,
				Layout = layout
			});
		}

		return windows;
	}

	/**
	 * @brief Returns the non-empty ids of a dockable list
	 * @param dockables List to read
	 * @return Ids, or null when the list is null
	 */
	private static List<string>? CaptureIds(IList<IDockable>? dockables) {
		if (dockables is null) return null;
		return dockables
			.Select(d => d.Id)
			.Where(id => !string.IsNullOrEmpty(id))
			.ToList();
	}

	/**
	 * @brief Builds a new root dock from a captured layout
	 * @param node              Captured root; anything else returns null
	 * @param factory           Dock factory that creates the dock objects
	 * @param resolve           Turns a tool id into the live tool instance, or null if it doesn't exist now
	 * @param primary           Document dock to put where the layout has its `IsPrimary` document node
	 * @param configureToolDock Called on every tool dock built, for factory-specific settings
	 * @return The root, or null if @p node isn't a root
	 */
	public static IRootDock? BuildRoot(
		LayoutNode? node,
		Factory factory,
		Func<string, IDockable?> resolve,
		IDocumentDock? primary = null,
		Action<IToolDock>? configureToolDock = null) {
		if (node is null || node.Kind != LayoutNode.KindRoot) return null;
		return Build(node, new BuildContext(factory, resolve, primary, configureToolDock)) as IRootDock;
	}

	/**
	 * @brief Builds one node by kind
	 * @param node Node to build
	 * @param ctx  Shared build state
	 * @return The dockable, or null for unknown kinds and non-primary document nodes
	 */
	private static IDockable? Build(LayoutNode node, BuildContext ctx) {
		return node.Kind switch {
			LayoutNode.KindRoot => BuildRootDock(node, ctx),
			LayoutNode.KindProportional => BuildProportional(node, ctx),
			LayoutNode.KindSplitter => ctx.Factory.CreateProportionalDockSplitter(),
			LayoutNode.KindTool => BuildToolDock(node, ctx),
			LayoutNode.KindDocument => BuildDocumentDock(node, ctx),
			_ => null
		};
	}

	/**
	 * @brief Builds a root dock with its children, pinned edges and floating windows
	 * @param node Root node
	 * @param ctx  Build state
	 * @return The root
	 */
	private static IDockable BuildRootDock(LayoutNode node, BuildContext ctx) {
		var root = ctx.Factory.CreateRootDock();
		root.Id = node.Id ?? "Root";
		root.IsCollapsable = false;
		root.Proportion = node.Proportion ?? double.NaN;

		var children = BuildChildren(node, ctx);
		root.VisibleDockables = ctx.Factory.CreateList(children.ToArray());
		root.HiddenDockables = ctx.Factory.CreateList<IDockable>();
		root.Windows = ctx.Factory.CreateList<IDockWindow>();
		root.DefaultDockable = children.FirstOrDefault(c => c is IDock);
		root.ActiveDockable = ResolveActive(children, node.ActiveDockable);
		root.FocusedDockable = null;

		BuildPinned(root, node, children, ctx);
		BuildWindows(root, node, ctx);
		return root;
	}

	/**
	 * @brief Builds a split container; a bad orientation string falls back to horizontal
	 * @param node Proportional node
	 * @param ctx  Build state
	 * @return The dock
	 */
	private static IDockable BuildProportional(LayoutNode node, BuildContext ctx) {
		var dock = ctx.Factory.CreateProportionalDock();
		dock.Id = node.Id ?? "";
		dock.Orientation = ParseEnum(node.Orientation, Orientation.Horizontal);
		dock.Proportion = node.Proportion ?? double.NaN;

		var children = BuildChildren(node, ctx);
		dock.VisibleDockables = ctx.Factory.CreateList(children.ToArray());
		dock.ActiveDockable = ResolveActive(children, node.ActiveDockable);
		dock.FocusedDockable = null;
		return dock;
	}

	/**
	 * @brief Builds a tool dock from tool ids, the dock is kept even if every id was dropped
	 * @param node Tool node
	 * @param ctx  Build state
	 * @return The dock
	 */
	private static IDockable BuildToolDock(LayoutNode node, BuildContext ctx) {
		var dock = ctx.Factory.CreateToolDock();
		dock.Id = node.Id ?? "";
		dock.Alignment = ParseEnum(node.Alignment, Alignment.Unset);
		dock.GripMode = ParseEnum(node.GripMode, GripMode.Visible);
		dock.Proportion = node.Proportion ?? double.NaN;

		var tools = ResolveAll(node.Dockables, ctx).ToList();
		dock.VisibleDockables = ctx.Factory.CreateList(tools.ToArray());
		dock.ActiveDockable = ResolveActive(tools, node.ActiveDockable);
		dock.FocusedDockable = null;

		ctx.ConfigureToolDock?.Invoke(dock);
		return dock;
	}

	/**
	 * @brief Reuses the live document dock for the primary placeholder; other document nodes are dropped
	 * @param node Document node
	 * @param ctx  Build state
	 * @return The primary dock, or null
	 */
	private static IDockable? BuildDocumentDock(LayoutNode node, BuildContext ctx) {
		if (!node.IsPrimary || ctx.Primary is null) return null;
		ctx.Primary.Proportion = node.Proportion ?? double.NaN;
		return ctx.Primary;
	}

	/**
	 * @brief Builds a node's children, skipping ones that fail, and trims leftover splitters
	 * @param node Parent node
	 * @param ctx  Build state
	 * @return Built children
	 */
	private static List<IDockable> BuildChildren(LayoutNode node, BuildContext ctx) {
		var children = new List<IDockable>();
		if (node.Children is null) return children;
		foreach (var child in node.Children)
			if (Build(child, ctx) is { } built)
				children.Add(built);

		return TrimSplitters(children);
	}

	/**
	 * @brief Removes splitters at either end and collapses runs of splitters into one
	 *
	 * Happens when a child between two splitters was dropped (unknown tool, empty dock).
	 * @param children Built children
	 * @return A list where every splitter sits between two real docks
	 */
	private static List<IDockable> TrimSplitters(List<IDockable> children) {
		// a splitter is only kept when the previous kept item is a real dock; a trailing one is removed after
		var trimmed = new List<IDockable>(children.Count);
		foreach (var child in children) {
			if (child is not IProportionalDockSplitter) {
				trimmed.Add(child);
				continue;
			}

			if (trimmed.Count == 0 || trimmed[^1] is IProportionalDockSplitter) continue;
			trimmed.Add(child);
		}

		if (trimmed.Count > 0 && trimmed[^1] is IProportionalDockSplitter) trimmed.RemoveAt(trimmed.Count - 1);
		return trimmed;
	}

	/**
	 * @brief Fills the four pinned (auto-hide) edge lists of a root
	 * @param root     Root being built
	 * @param node     Root node
	 * @param children Already-built children, to skip tools that are docked
	 * @param ctx      Build state
	 */
	private static void BuildPinned(IRootDock root, LayoutNode node, List<IDockable> children, BuildContext ctx) {
		root.LeftPinnedDockables = PinnedList(node.LeftPinned, children, ctx);
		root.RightPinnedDockables = PinnedList(node.RightPinned, children, ctx);
		root.TopPinnedDockables = PinnedList(node.TopPinned, children, ctx);
		root.BottomPinnedDockables = PinnedList(node.BottomPinned, children, ctx);
	}

	/**
	 * @brief Resolves one edge's pinned ids
	 * @param ids      Saved ids
	 * @param children Built children
	 * @param ctx      Build state
	 * @return The list, or null when nothing is pinned there
	 */
	private static IList<IDockable>? PinnedList(List<string>? ids, List<IDockable> children, BuildContext ctx) {
		if (ids is null || ids.Count == 0) return null;
		// a tool cannot be pinned and docked at the same time
		var pinned = ResolveAll(ids, ctx)
			.Where(d => !IsInTree(children, d))
			.ToArray();
		return pinned.Length == 0 ? null : ctx.Factory.CreateList(pinned);
	}

	/**
	 * @brief Recreates the floating windows of a root, skipping windows whose tools all vanished
	 * @param root Root being built; owns the windows
	 * @param node Root node
	 * @param ctx  Build state
	 */
	private static void BuildWindows(IRootDock root, LayoutNode node, BuildContext ctx) {
		if (node.Windows is null || node.Windows.Count == 0) return;

		foreach (var windowNode in node.Windows) {
			if (windowNode.Layout is null) continue;
			if (Build(windowNode.Layout, ctx) is not IRootDock layout) continue;
			if (!HasAnyDockable(layout)) continue;

			var (x, y) = ClampToScreens(windowNode.X, windowNode.Y, windowNode.Width, windowNode.Height);

			var window = ctx.Factory.CreateDockWindow();
			window.Id = windowNode.Id ?? "Window";
			window.Title = windowNode.Title ?? "";
			window.X = x;
			window.Y = y;
			window.Width = windowNode.Width;
			window.Height = windowNode.Height;
			window.Topmost = windowNode.Topmost;
			window.Owner = root;
			window.Layout = layout;
			layout.Window = window;

			root.Windows?.Add(window);
		}
	}

	/**
	 * @brief Resolves ids to live dockables, logging unknown ones and skipping duplicates
	 * @param ids Saved ids
	 * @param ctx Build state
	 * @return Live dockables in order
	 */
	private static IEnumerable<IDockable> ResolveAll(List<string>? ids, BuildContext ctx) {
		if (ids is null) yield break;
		var seen = new HashSet<IDockable>();
		foreach (var id in ids) {
			if (string.IsNullOrEmpty(id)) continue;
			if (ctx.Resolve(id) is not { } dockable) {
				Log.Warn($"Layout: unknown dockable '{id}', dropped");
				continue;
			}

			if (seen.Add(dockable)) yield return dockable;
		}
	}

	/**
	 * @brief Picks the active child by id, falling back to the first non-splitter
	 * @param children Built children
	 * @param id       Saved active id
	 * @return The active child, or null if there are none
	 */
	private static IDockable? ResolveActive(List<IDockable> children, string? id) {
		var candidates = children.Where(c => c is not IProportionalDockSplitter).ToList();
		if (candidates.Count == 0) return null;
		if (string.IsNullOrEmpty(id)) return candidates[0];
		return candidates.FirstOrDefault(c => c.Id == id) ?? candidates[0];
	}

	/**
	 * @brief Returns true if @p target appears anywhere under @p children
	 * @param children Top-level children
	 * @param target   Dockable to look for
	 * @return Whether it's docked
	 */
	private static bool IsInTree(List<IDockable> children, IDockable target) {
		foreach (var child in children) {
			if (ReferenceEquals(child, target)) return true;
			if (child is IDock dock && ContainsVisible(dock, target)) return true;
		}

		return false;
	}

	/**
	 * @brief Returns true if @p target is a visible dockable anywhere under @p dock (windows not included)
	 * @param dock   Dock to search
	 * @param target Dockable to look for
	 * @return Whether it's there
	 */
	public static bool ContainsVisible(IDock? dock, IDockable target) {
		if (dock?.VisibleDockables is null) return false;
		foreach (var dockable in dock.VisibleDockables) {
			if (ReferenceEquals(dockable, target)) return true;
			if (dockable is IDock child && ContainsVisible(child, target)) return true;
		}

		return false;
	}

	/**
	 * @brief Returns true if the tree holds at least one real panel, not just empty docks and splitters
	 * @param dock Dock to check
	 * @return Whether it's worth showing
	 */
	private static bool HasAnyDockable(IDock dock) {
		if (dock.VisibleDockables is null) return false;
		foreach (var dockable in dock.VisibleDockables) {
			if (dockable is IProportionalDockSplitter) continue;
			if (dockable is not IDock child) return true;
			if (HasAnyDockable(child)) return true;
		}

		return false;
	}

	/**
	 * @brief Walks every dock under @p dock depth-first, itself included
	 * @param dock           Start dock
	 * @param includeWindows Also walk floating windows of roots
	 * @return Lazily enumerated docks
	 */
	public static IEnumerable<IDock> EnumerateDocks(IDock? dock, bool includeWindows = true) {
		if (dock is null) yield break;
		yield return dock;

		if (dock.VisibleDockables is not null)
			foreach (var dockable in dock.VisibleDockables)
				if (dockable is IDock child)
					foreach (var nested in EnumerateDocks(child, includeWindows))
						yield return nested;

		if (includeWindows && dock is IRootDock { Windows: not null } root)
			foreach (var window in root.Windows)
			foreach (var nested in EnumerateDocks(window.Layout, includeWindows))
				yield return nested;
	}

	/**
	 * @brief Parses an enum name, case-sensitively, with a fallback
	 * @tparam T       Enum type
	 * @param value    Saved string
	 * @param fallback Value for null or unknown strings
	 * @return Parsed value
	 */
	private static T ParseEnum<T>(string? value, T fallback) where T : struct, Enum {
		return Enum.TryParse<T>(value, out var parsed) ? parsed : fallback;
	}

	/**
	 * @brief Maps NaN and infinity to 0 so the JSON stays valid
	 * @param value Value to check
	 * @return @p value or 0
	 */
	private static double Finite(double value) {
		return double.IsFinite(value) ? value : 0;
	}

	/**
	 * @brief Keeps a window reachable: if its top-left isn't on any screen, moves it onto the primary one
	 * @param x      Saved left
	 * @param y      Saved top
	 * @param width  Window width; at least 100 px is kept on screen
	 * @param height Window height
	 * @return Position to use
	 */
	private static (double X, double Y) ClampToScreens(double x, double y, double width, double height) {
		var screens = App.MainWindow?.Screens;
		if (screens is null || screens.All.Count == 0) return (x, y);

		var origin = new PixelPoint((int)x, (int)y);
		foreach (var screen in screens.All)
			if (screen.Bounds.Contains(origin))
				return (x, y);

		var area = (screens.Primary ?? screens.All[0]).WorkingArea;
		return (
			Math.Clamp(x, area.X, Math.Max(area.X, area.X + area.Width - Math.Max(width, 100))),
			Math.Clamp(y, area.Y, Math.Max(area.Y, area.Y + area.Height - Math.Max(height, 100)))
		);
	}

	// Doxygen reads positional records as methods, so this one stays out of the generated docs too.
	/**
	 * @brief State shared by one BuildRoot() call
	 * @param Factory           Creates dock objects
	 * @param Resolve           Tool id to live dockable
	 * @param Primary           Live document dock
	 * @param ConfigureToolDock Per-tool-dock hook
	 */
	private sealed record BuildContext(
		Factory Factory,
		Func<string, IDockable?> Resolve,
		IDocumentDock? Primary,
		Action<IToolDock>? ConfigureToolDock);
}
