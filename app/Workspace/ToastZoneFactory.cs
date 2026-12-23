/**
 * @file ToastZoneFactory.cs
 * @author Xein
 * @date 09 Jun 2026
 * @brief Dock factory for the "toast zone", the pull-up drawer holding the Asset Browser, Logs and extension tools.
 * @ingroup editor_workspace
 */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Dock.Model.Controls;
using Dock.Model.Core;
using Dock.Model.Mvvm;
using Dock.Model.Mvvm.Controls;
using editor.Assets;
using editor.Editors;
using editor.Logger;
using editor.Extensions;

namespace editor.Workspace;

/**
 * @brief Builds and manages the dock layout inside the toast zone drawer
 *
 * The drawer is a separate dock root from the main window's (see DockFactory). By default it has one
 * bottom tool dock with the Asset Browser (always present, can't be closed or dragged) and Logs. Extension
 * tools with `ToolPlacement.Toast` get an ExtensionToastDockable placeholder here that stays in the layout
 * across extension reloads; the tool itself is attached and detached as the extension loads.
 *
 * Its layout is saved and restored with the main one through LayoutSerializer (CaptureLayout() /
 * RebuildLayout()).
 * @mainthread
 * @ingroup editor_workspace
 */
public class ToastZoneFactory : Factory {
	private IRootDock? m_rootDock;
	private IToolDock? m_toolDock;
	private readonly Dictionary<string, ExtensionToastDockable> m_extensionTools = [];

	public ToastZoneFactory() {
		EditorExtensionManager.Instance.ToastToolAdded += tool => {
			if (tool.Placement != ToolPlacement.Toast) return;
			var fresh = !m_extensionTools.ContainsKey(tool.Id);
			var dockable = ExtensionDockable(tool.Id, tool.Title);
			dockable.Attach(tool);
			if (fresh && tool.OpenByDefault && !tool.OpensInWindow) ShowTool(dockable);
		};
		EditorExtensionManager.Instance.ToastToolRemoving += tool => {
			if (tool.Placement == ToolPlacement.Toast && m_extensionTools.TryGetValue(tool.Id, out var dockable)) dockable.Detach("Reloading the tool...");
		};
	}

	/**
	 * @brief Gets or creates the placeholder dockable for an extension tool and registers it with the locators
	 * @param id    Tool id
	 * @param title Tab title; the id if null
	 * @return The placeholder
	 */
	public ExtensionToastDockable ExtensionDockable(string id, string? title = null) {
		if (m_extensionTools.TryGetValue(id, out var existing)) return existing;
		var dockable = new ExtensionToastDockable(id, title ?? id);
		m_extensionTools[id] = dockable;
		if (ContextLocator is not null) ContextLocator[id] = () => m_rootDock;
		if (DockableLocator is not null) DockableLocator[id] = () => dockable;
		return dockable;
	}

	public IEnumerable<ExtensionToastDockable> ExtensionTools => m_extensionTools.Values;

	public AssetBrowserViewModel? AssetBrowserVm { get; private set; }

	public LogsViewModel? LogsVm { get; private set; }

	/**
	 * @brief Builds the default drawer: one bottom tool dock with Asset Browser (active) and Logs
	 * @return The root dock
	 */
	public override IRootDock CreateLayout() {
		var assetBrowser = new AssetBrowserViewModel {
			Id = "AssetBrowser", Title = "Asset Browser", CanPin = false, CanFloat = false, CanClose = false,
			CanDrag = false
		};
		AssetBrowserVm = assetBrowser;
		var logs = new LogsViewModel { Id = "Logs", Title = "Logs", CanPin = false };
		LogsVm = logs;

		m_toolDock = new ToolDock {
			AllowedDropOperations = DockOperationMask.Fill | DockOperationMask.Left | DockOperationMask.Right,
			ActiveDockable = assetBrowser,
			VisibleDockables = CreateList<IDockable>(
				assetBrowser,
				logs
			),
			Alignment = Alignment.Bottom,
			GripMode = GripMode.Hidden
		};

		var mainLayout = new ProportionalDock {
			Orientation = Orientation.Horizontal,
			IsCollapsable = false,
			VisibleDockables = CreateList<IDockable>(m_toolDock)
		};

		m_rootDock = CreateRootDock();
		m_rootDock.IsCollapsable = false;
		m_rootDock.VisibleDockables = CreateList<IDockable>(mainLayout);
		m_rootDock.ActiveDockable = mainLayout;
		m_rootDock.DefaultDockable = mainLayout;
		return m_rootDock;
	}

	/**
	 * @brief Shows a tool, or focuses it if already visible
	 *
	 * It goes back to the dock it was last in if that's still visible, else the bottom dock, else the first
	 * tool dock in the layout.
	 * @param tool Tool to show
	 */
	public void ShowTool(Tool tool) {
		if (m_rootDock is null) return;
		if (LayoutSerializer.ContainsVisible(m_rootDock, tool)) {
			SetActiveDockable(tool);
			return;
		}

		var target = tool.OriginalOwner as IToolDock ?? m_toolDock;
		if (target is null || !LayoutSerializer.ContainsVisible(m_rootDock, target)) target = FirstToolDock();
		if (target is null) return;

		m_rootDock.HiddenDockables?.Remove(tool);
		AddDockable(target, tool);
		SetActiveDockable(tool);
	}

	/**
	 * @brief Closes a tool if it's visible (it goes to the hidden list, see HideToolsOnClose)
	 * @param tool Tool
	 */
	private void HideTool(Tool tool) {
		if (LayoutSerializer.ContainsVisible(m_rootDock, tool)) CloseDockable(tool);
	}

	private IToolDock? FirstToolDock() {
		return LayoutSerializer.EnumerateDocks(m_rootDock, false).OfType<IToolDock>().FirstOrDefault();
	}

	/**
	 * @brief Looks up a drawer tool by id: "Logs" or an extension tool id, the Asset Browser isn't toggleable
	 * @param id Tool id
	 * @return Tool, or null
	 */
	public Tool? ToolById(string id) {
		return id switch {
			"Logs" => LogsVm,
			_ => m_extensionTools.GetValueOrDefault(id)
		};
	}

	public void EvictWindowTools() {
		foreach (var extension in m_extensionTools.Values.ToList())
			if (extension.Tool is { OpensInWindow: true } && LayoutSerializer.ContainsVisible(m_rootDock, extension)) HideTool(extension);
	}

	/**
	 * @brief Whether a drawer tool is in the visible layout; drives the View menu checkmarks
	 * @param id Tool id
	 * @return True if visible
	 */
	public bool IsToolVisible(string id) {
		return ToolById(id) is { } tool && LayoutSerializer.ContainsVisible(m_rootDock, tool);
	}

	public LayoutNode? CaptureLayout() {
		return LayoutSerializer.Capture(m_rootDock, null);
	}

	/**
	 * @brief Replaces the drawer layout with a saved one
	 *
	 * Existing tool view models are reused (their old owners cleared). The Asset Browser is put back into
	 * the bottom dock if the saved layout lost it.
	 * @param node Saved layout
	 * @return New root, or null if @p node is null or can't be built
	 */
	public IRootDock? RebuildLayout(LayoutNode? node) {
		if (node is null) return null;

		var root = LayoutSerializer.BuildRoot(node, this, ResolveDockable);
		if (root is null) return null;

		foreach (var tool in AllTools())
			if (tool is not null)
				tool.Owner = null;

		m_rootDock = root;
		m_toolDock = FindBottomDock(root);
		EnsureAssetBrowser(root);
		return root;
	}

	/**
	 * @brief Maps a saved dockable id to a live dockable
	 *
	 * Old layouts saved some extension tools with capitalized ids ("Curve", "Haptics", "Table", "Palette");
	 * those are lowered to today's ids. Unknown ids get a placeholder, so a layout saved with an extension
	 * that isn't loaded yet keeps its slot.
	 * @param id Saved id
	 * @return Dockable
	 */
	private IDockable? ResolveDockable(string id) {
		if (id == "AssetBrowser") return AssetBrowserVm;

		id = id switch { "Curve" => "curve", "Haptics" => "haptics", "Table" => "table", "Palette" => "palette", _ => id };
		return ToolById(id) ?? ExtensionDockable(id);
	}

	private IEnumerable<Tool?> AllTools() {
		yield return AssetBrowserVm;
		yield return LogsVm;
		foreach (var extension in m_extensionTools.Values) yield return extension;
	}

	/**
	 * @brief Finds the bottom-aligned tool dock, or any tool dock
	 * @param root Layout root
	 * @return Dock, or null
	 */
	private static IToolDock? FindBottomDock(IRootDock root) {
		var docks = LayoutSerializer.EnumerateDocks(root, false).OfType<IToolDock>().ToList();
		return docks.FirstOrDefault(d => d.Alignment == Alignment.Bottom) ?? docks.FirstOrDefault();
	}

	/**
	 * @brief Puts the Asset Browser first in the bottom dock if the layout lacks it, creating the dock if needed
	 * @param root Layout root
	 */
	private void EnsureAssetBrowser(IRootDock root) {
		if (AssetBrowserVm is null || LayoutSerializer.ContainsVisible(root, AssetBrowserVm)) return;

		if (m_toolDock is null) {
			m_toolDock = CreateToolDock();
			m_toolDock.Alignment = Alignment.Bottom;
			m_toolDock.GripMode = GripMode.Hidden;
			m_toolDock.VisibleDockables = CreateList<IDockable>();
			root.VisibleDockables ??= CreateList<IDockable>();
			root.VisibleDockables.Add(m_toolDock);
		}

		m_toolDock.VisibleDockables ??= CreateList<IDockable>();
		m_toolDock.VisibleDockables.Insert(0, AssetBrowserVm);
		m_toolDock.ActiveDockable ??= AssetBrowserVm;
	}

	/**
	 * @brief Shows a hidden tool or hides a visible one
	 * @param id Tool id
	 * @return True if the tool is now visible
	 */
	public bool ToggleTool(string id) {
		if (ToolById(id) is not { } tool) return false;
		if (IsToolVisible(id)) {
			HideTool(tool);
			return false;
		}

		ShowTool(tool);
		return true;
	}

	/**
	 * @brief Registers the locators Dock needs (contexts, dockables by id, floating windows) and sets
	 *        HideToolsOnClose so closing a tool hides it instead of destroying it
	 * @param layout Layout root
	 */
	public override void InitLayout(IDockable layout) {
		ContextLocator = new Dictionary<string, Func<object?>> {
			["AssetBrowser"] = () => layout,
			["Logs"] = () => layout,
		};
		DockableLocator = new Dictionary<string, Func<IDockable?>> {
			["Root"] = () => m_rootDock,
			["Logs"] = () => LogsVm,
					};
		HostWindowLocator = new Dictionary<string, Func<IHostWindow?>> {
			[nameof(IDockWindow)] = () => new EditorHostWindow()
		};
		foreach (var extension in m_extensionTools.Values) {
			ContextLocator[extension.Id] = () => layout;
			DockableLocator[extension.Id] = () => extension;
		}

		HideToolsOnClose = true;
		base.InitLayout(layout);
	}

	/**
	 * @brief Closes a dockable; a dirty extension tool asks the tool to confirm first
	 * @param dockable Dockable to close
	 */
	public override void CloseDockable(IDockable dockable) {
		if (dockable is null) return;

		if (dockable is ExtensionToastDockable { Tool: { IsDirty: true } extension } extensionDock && !m_extensionClosePending.Contains(extensionDock.Id)) {
			_ = GatedExtensionClose(extensionDock, extension);
			return;
		}

		base.CloseDockable(dockable);
	}

	private readonly HashSet<string> m_extensionClosePending = [];

	/**
	 * @brief Asks a dirty extension tool whether it may close, then closes it and tells it it's hidden
	 * @param dock Placeholder dockable
	 * @param tool The extension tool
	 * @return Completes when done or refused
	 */
	private async Task GatedExtensionClose(ExtensionToastDockable dock, ToastTool tool) {
		if (!await tool.ConfirmClose()) return;
		m_extensionClosePending.Add(dock.Id);
		CloseDockable(dock);
		m_extensionClosePending.Remove(dock.Id);
		tool.Hidden();
	}
}
