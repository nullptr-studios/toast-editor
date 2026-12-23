/**
 * @file DockFactory.cs
 * @author Xein
 * @date 09 Jun 2026
 * @brief Dock.Avalonia factory: builds the default panel layout, opens/closes/floats tools and rebuilds saved layouts
 * @ingroup editor_workspace
 */

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using Dock.Model.Controls;
using Dock.Model.Core;
using Dock.Model.Mvvm;
using Dock.Model.Mvvm.Controls;
using editor.Assets.Types;
using editor.Editors;
using editor.Git;
using editor.Extensions;

namespace editor.Workspace;

/**
 * @brief Owns the main window's dock tree and every tool panel in it
 *
 * Default layout: Hierarchy on the left (16% wide), scene tabs in the middle, Inspector and Signals
 * tabbed on the right (16%). History, Locks, the Data Editor and Schema Editor start hidden and open
 * from the Tools menu or when an asset is opened. Project Settings always opens in its own floating
 * window (1200x800). Closing a dirty scene tab, Data Editor, Schema Editor or extension panel asks first.
 *
 * When a scene is playing, switching to another scene tab bounces straight back to the playing one.
 * @code
 * var factory = new DockFactory();
 * var layout = factory.CreateLayout();
 * factory.InitLayout(layout);
 * factory.AddWorkspace(new WorkspaceViewModel(...));
 * factory.ToggleTool("History");
 * @endcode
 * @mainthread
 * @see LayoutSerializer, MainWindowViewModel
 * @ingroup editor_workspace
 */
public class DockFactory : Factory {
	private const double SidePanelProportion = 0.16;
	private IDocumentDock? m_documentDock;

	private bool m_genericClosePending;
	private IToolDock? m_leftToolDock;
	private IToolDock? m_rightToolDock;
	private IRootDock? m_rootDock;
	private bool m_schemaClosePending;
	private readonly Dictionary<string, ExtensionToastDockable> m_extensionTools = [];
	private readonly HashSet<string> m_extensionClosePending = [];

	public DockFactory() {
		EditorExtensionManager.Instance.ToastToolAdded += tool => {
			if (tool.Placement != ToolPlacement.Side) return;
			var fresh = !m_extensionTools.ContainsKey(tool.Id);
			var dockable = ExtensionDockable(tool.Id, tool.Title);
			dockable.Attach(tool);
			if (fresh && tool.OpenByDefault) ShowTool(dockable, m_rightToolDock);
		};
		EditorExtensionManager.Instance.ToastToolRemoving += tool => {
			if (tool.Placement == ToolPlacement.Side && m_extensionTools.TryGetValue(tool.Id, out var dockable)) dockable.Detach("Reloading the tool...");
		};
	}

	/**
	 * @brief Gets or creates the placeholder panel for an extension tool
	 * @param id    Tool id
	 * @param title Tab title; defaults to the id
	 * @return The placeholder, registered with the locators so layouts can find it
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

	public HierarchyViewModel? Hierarchy { get; private set; }
	public HistoryViewModel? History { get; private set; }
	public LocksViewModel? Locks { get; private set; }
	public InspectorViewModel? Inspector { get; private set; }
	public ProjectSettingsViewModel? ProjectSettingsVm { get; private set; }
	public SignalsViewModel? Signals { get; private set; }
	public GenericViewModel? GenericEditorVm { get; private set; }
	public SchemaViewModel? SchemaEditorVm { get; private set; }

	public WorkspaceViewModel? ActiveWorkspace => m_documentDock?.ActiveDockable as WorkspaceViewModel;

	/**
	 * @brief Creates all panels and the default layout tree
	 * @return Root dock whose only window layout is called "Default"
	 */
	public override IRootDock CreateLayout() {
		var hierarchy = new HierarchyViewModel { Id = "Hierarchy", Title = "Hierarchy" };
		var history = new HistoryViewModel { Id = "History", Title = "History" };
		var locks = new LocksViewModel { Id = "Locks", Title = "Locks" };
		var inspector = new InspectorViewModel { Id = "Inspector", Title = "Inspector" };
		var signals = new SignalsViewModel { Id = "Signals", Title = "Signals" };
		var generic = new GenericViewModel { Id = "GenericEditor", Title = "Data Editor" };
		var schema = new SchemaViewModel { Id = "SchemaEditor", Title = "Schema Editor" };
		var projectSettings = new ProjectSettingsViewModel {
			Id = "ProjectSettings", Title = "Project Settings", CanPin = false, CanFloat = true
		};

		Hierarchy = hierarchy;
		History = history;
		Locks = locks;
		Inspector = inspector;
		ProjectSettingsVm = projectSettings;
		Signals = signals;
		GenericEditorVm = generic;
		SchemaEditorVm = schema;

		var documentDock = new DocumentDock {
			IsCollapsable = false,
			AllowedDropOperations = DockOperationMask.Fill,
			VisibleDockables = CreateList<IDockable>()
		};

		// left panel (hierarchy)
		var leftToolDock = new ToolDock {
			ActiveDockable = hierarchy,
			AllowedDropOperations = DockOperationMask.Fill | DockOperationMask.Top | DockOperationMask.Bottom,
			VisibleDockables = CreateList<IDockable>(hierarchy),
			Alignment = Alignment.Left,
			GripMode = GripMode.Hidden
		};
		m_leftToolDock = leftToolDock;

		var leftDock = new ProportionalDock {
			Proportion = SidePanelProportion,
			AllowedDropOperations = DockOperationMask.None,
			Orientation = Orientation.Vertical,
			VisibleDockables = CreateList<IDockable>(leftToolDock)
		};

		// right panel (inspector)
		var rightToolDock = new ToolDock {
			ActiveDockable = inspector,
			VisibleDockables = CreateList<IDockable>(inspector, signals),
			Alignment = Alignment.Right,
			GripMode = GripMode.Hidden
		};
		m_rightToolDock = rightToolDock;

		var rightDock = new ProportionalDock {
			Proportion = SidePanelProportion,
			Orientation = Orientation.Vertical,
			VisibleDockables = CreateList<IDockable>(rightToolDock)
		};

		var mainLayout = new ProportionalDock {
			Orientation = Orientation.Horizontal,
			IsCollapsable = false,
			VisibleDockables = CreateList<IDockable>(
				leftDock,
				new ProportionalDockSplitter(),
				documentDock,
				new ProportionalDockSplitter(),
				rightDock
			)
		};

		var windowLayout = CreateRootDock();
		windowLayout.Title = "Default";
		windowLayout.IsCollapsable = false;
		windowLayout.VisibleDockables = CreateList<IDockable>(mainLayout);
		windowLayout.ActiveDockable = mainLayout;

		var root = CreateRootDock();
		root.IsCollapsable = false;
		root.VisibleDockables = CreateList<IDockable>(windowLayout);
		root.ActiveDockable = windowLayout;
		root.DefaultDockable = windowLayout;

		m_rootDock = root;
		m_documentDock = documentDock;
		documentDock.PropertyChanged += OnDocumentDockChanged;
		return root;
	}

	/**
	 * @brief Keeps the playing scene tab in front while play mode runs
	 * @param sender Document dock
	 * @param e      Changed property
	 */
	private void OnDocumentDockChanged(object? sender, PropertyChangedEventArgs e) {
		if (e.PropertyName != nameof(IDock.ActiveDockable) || !WorkspaceViewModel.AnyPlayActive) return;
		if (m_documentDock?.ActiveDockable is not WorkspaceViewModel { IsPlayModeActive: false }) return;

		var playing = m_documentDock.VisibleDockables?.OfType<WorkspaceViewModel>().FirstOrDefault(w => w.IsPlayModeActive);
		if (playing is null) return;

		Dispatcher.UIThread.Post(() => {
			if (playing.IsPlayModeActive && m_documentDock?.VisibleDockables?.Contains(playing) == true)
				SetActiveDockable(playing);
		});
	}

	/**
	 * @brief Registers the id lookups Dock needs (contexts, dockables, floating window type) and closes tools by hiding them
	 * @param layout Root returned by CreateLayout()
	 */
	public override void InitLayout(IDockable layout) {
		ContextLocator = new Dictionary<string, Func<object?>> {
			["Workspace"] = () => layout,
			["Hierarchy"] = () => layout,
			["History"] = () => layout,
			["Locks"] = () => layout,
			["Inspector"] = () => layout,
			["Signals"] = () => layout,
			["GenericEditor"] = () => layout,
			["SchemaEditor"] = () => layout,
			["ProjectSettings"] = () => layout
		};
		DockableLocator = new Dictionary<string, Func<IDockable?>> {
			["Root"] = () => m_rootDock,
			["Documents"] = () => m_documentDock,
			["History"] = () => History,
			["Locks"] = () => Locks,
			["GenericEditor"] = () => GenericEditorVm,
			["SchemaEditor"] = () => SchemaEditorVm,
			["ProjectSettings"] = () => ProjectSettingsVm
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
	 * @brief Closes a panel or tab, asking first when it has unsaved changes
	 *
	 * Gated closes run the question asynchronously, set a "pending" flag and call back in here so the
	 * second pass goes straight to the base close.
	 * @param dockable Panel or tab
	 */
	public override void CloseDockable(IDockable dockable) {
		if (dockable is null) return;

		if (dockable is ExtensionToastDockable { Tool: { IsDirty: true } extension } extensionDock && !m_extensionClosePending.Contains(extensionDock.Id)) {
			_ = GatedExtensionClose(extensionDock, extension);
			return;
		}

		if (dockable is WorkspaceViewModel ws && !ws.PendingClose) {
			_ = GatedClose(ws);
			return;
		}

		if (dockable == GenericEditorVm && GenericEditorVm!.IsDirty && !m_genericClosePending) {
			_ = GatedCloseGeneric();
			return;
		}

		if (dockable == SchemaEditorVm && SchemaEditorVm!.IsDirty && !m_schemaClosePending) {
			_ = GatedCloseSchema();
			return;
		}

		base.CloseDockable(dockable);
	}

	/**
	 * @brief Asks about a scene tab's unsaved changes, then closes it
	 * @param ws Scene tab
	 * @return Completes after the answer
	 */
	private async Task GatedClose(WorkspaceViewModel ws) {
		if (await ws.ConfirmCloseAsync()) {
			ws.PendingClose = true;
			CloseDockable(ws);
		}
	}

	/**
	 * @brief Lets a dirty extension tool confirm, then closes its panel and tells it it's hidden
	 * @param dock Placeholder panel
	 * @param tool Extension tool
	 * @return Completes after the answer
	 */
	private async Task GatedExtensionClose(ExtensionToastDockable dock, ToastTool tool) {
		if (!await tool.ConfirmClose()) return;
		m_extensionClosePending.Add(dock.Id);
		CloseDockable(dock);
		m_extensionClosePending.Remove(dock.Id);
		tool.Hidden();
	}

	/**
	 * @brief Asks about unsaved Data Editor changes, then closes it
	 * @return Completes after the answer
	 */
	private async Task GatedCloseGeneric() {
		if (await GenericEditorVm!.ConfirmCloseCurrentAsync()) {
			m_genericClosePending = true;
			CloseDockable(GenericEditorVm);
			m_genericClosePending = false;
		}
	}

	/**
	 * @brief Asks about unsaved Schema Editor changes, then closes it
	 * @return Completes after the answer
	 */
	private async Task GatedCloseSchema() {
		if (await SchemaEditorVm!.ConfirmCloseCurrentAsync()) {
			m_schemaClosePending = true;
			CloseDockable(SchemaEditorVm);
			m_schemaClosePending = false;
		}
	}

	/**
	 * @brief A tool docked to the left or right edge gets side-panel width instead of half the window
	 * @param dockable  What was docked
	 * @param operation Where it was docked
	 */
	public override void OnDockableDocked(IDockable? dockable, DockOperation operation) {
		base.OnDockableDocked(dockable, operation);
		if (operation is not (DockOperation.Left or DockOperation.Right)) return;
		if (dockable is IDocument or IDocumentDock) return;

		// walk out to the node sitting directly inside a horizontal dock
		for (var current = dockable; current is not null; current = current.Owner) {
			if (current.Owner is not IProportionalDock { Orientation: Orientation.Horizontal } parent) continue;
			if (parent.VisibleDockables?.Contains(current) != true) continue;
			current.Proportion = SidePanelProportion;
			return;
		}
	}

	/**
	 * @brief Same as the base split, but a new side split gets 16% width and a top/bottom split gets half
	 * @param dock      Dock being split
	 * @param dockable  Dockable being added
	 * @param operation Split direction
	 * @return New split layout
	 */
	public override IDock CreateSplitLayout(IDock dock, IDockable dockable, DockOperation operation) {
		var layout = base.CreateSplitLayout(dock, dockable, operation);

		var isDocument = dockable is IDocument or IDocumentDock;
		if (isDocument || layout.VisibleDockables == null) return layout;
		var proportion = operation is DockOperation.Left or DockOperation.Right ? SidePanelProportion : 0.5;
		foreach (var child in layout.VisibleDockables) {
			if (child is not IDock childDock || childDock == dock) continue;
			childDock.Proportion = proportion;
			return layout;
		}

		return layout;
	}


	/**
	 * @brief Adds a scene tab and brings it to the front
	 * @param workspace Scene tab
	 * @return The same tab
	 */
	public WorkspaceViewModel AddWorkspace(WorkspaceViewModel workspace) {
		AddDockable(m_documentDock!, workspace);
		SetActiveDockable(workspace);
		return workspace;
	}

	/**
	 * @brief Snapshots the current dock tree for saving
	 * @return Layout tree, or null if there's nothing to capture
	 */
	public LayoutNode? CaptureLayout() {
		return LayoutSerializer.Capture(m_rootDock, m_documentDock);
	}

	/**
	 * @brief Builds a new dock tree from a saved layout, keeping the existing panels and scene tabs
	 *
	 * Unknown ids become extension placeholders (the extension may load later). The scene-tab dock is put back
	 * if the saved tree lost it. Nothing changes if the build fails.
	 * @param node Saved layout
	 * @return New root, or null on failure
	 */
	public IRootDock? RebuildLayout(LayoutNode? node) {
		if (node is null || m_documentDock is null) return null;

		// an unknown id is an extension panel whose extension may not have loaded yet
		var root = LayoutSerializer.BuildRoot(node, this, id => ToolById(id) ?? ExtensionDockable(id), m_documentDock, ConfigureToolDock);
		// nothing is mutated until the build succeeds
		if (root is null) return null;

		// tools left out of the new tree must not keep pointing into the one being discarded
		foreach (var tool in AllTools())
			if (tool is not null)
				tool.Owner = null;

		EnsureDocumentDock(root);
		m_rootDock = root;
		m_leftToolDock = FindToolDock(root, Alignment.Left) ?? FindOwnerToolDock(root, Hierarchy);
		m_rightToolDock = FindToolDock(root, Alignment.Right) ?? FindOwnerToolDock(root, Inspector);
		return root;
	}

	/**
	 * @brief The left dock only accepts tabbing and top/bottom splits, like in the default layout
	 * @param dock Tool dock created by the rebuild
	 */
	private static void ConfigureToolDock(IToolDock dock) {
		if (dock is IDockableDockingRestrictions restrictions && dock.Alignment == Alignment.Left)
			restrictions.AllowedDropOperations =
				DockOperationMask.Fill | DockOperationMask.Top | DockOperationMask.Bottom;
	}

	/**
	 * @brief Makes sure the scene-tab dock is in the tree, adding it to the first horizontal split or a new one
	 * @param root Root of the rebuilt tree
	 */
	private void EnsureDocumentDock(IRootDock root) {
		if (m_documentDock is null || LayoutSerializer.ContainsVisible(root, m_documentDock)) return;

		var host = LayoutSerializer.EnumerateDocks(root, false)
			.OfType<IProportionalDock>()
			.FirstOrDefault(d => d.Orientation == Orientation.Horizontal);

		if (host is null) {
			host = CreateProportionalDock();
			host.Orientation = Orientation.Horizontal;
			host.IsCollapsable = false;
			host.VisibleDockables = CreateList<IDockable>(m_documentDock);
			root.VisibleDockables = CreateList<IDockable>(host);
			root.DefaultDockable = host;
			root.ActiveDockable = host;
			return;
		}

		host.VisibleDockables ??= CreateList<IDockable>();
		if (host.VisibleDockables.Count > 0) host.VisibleDockables.Add(new ProportionalDockSplitter());
		host.VisibleDockables.Add(m_documentDock);
	}

	/**
	 * @brief First tool dock with the given alignment
	 * @param root      Root dock
	 * @param alignment Left or Right
	 * @return The dock, or null
	 */
	private static IToolDock? FindToolDock(IRootDock root, Alignment alignment) {
		return LayoutSerializer.EnumerateDocks(root, false)
			.OfType<IToolDock>()
			.FirstOrDefault(d => d.Alignment == alignment);
	}

	/**
	 * @brief Tool dock currently showing a tool
	 * @param root Root dock
	 * @param tool Tool to look for
	 * @return The dock, or null
	 */
	private static IToolDock? FindOwnerToolDock(IRootDock root, Tool? tool) {
		if (tool is null) return null;
		return LayoutSerializer.EnumerateDocks(root, false)
			.OfType<IToolDock>()
			.FirstOrDefault(d => d.VisibleDockables?.Contains(tool) == true);
	}

	/**
	 * @brief Looks up a panel by its id ("Hierarchy", "Inspector", ..., or an extension tool id)
	 * @param id Panel id
	 * @return The panel, or null
	 */
	public Tool? ToolById(string id) {
		return id switch {
			"Hierarchy" => Hierarchy,
			"History" => History,
			"Locks" => Locks,
			"Inspector" => Inspector,
			"Signals" => Signals,
			"GenericEditor" => GenericEditorVm,
			"SchemaEditor" => SchemaEditorVm,
			"ProjectSettings" => ProjectSettingsVm,
			_ => m_extensionTools.GetValueOrDefault(id)
		};
	}

	/**
	 * @brief Every built-in panel plus the extension placeholders
	 * @return Panels; built-ins are null before CreateLayout()
	 */
	private IEnumerable<Tool?> AllTools() {
		yield return Hierarchy;
		yield return History;
		yield return Locks;
		yield return Inspector;
		yield return Signals;
		yield return GenericEditorVm;
		yield return SchemaEditorVm;
		yield return ProjectSettingsVm;
		foreach (var extension in m_extensionTools.Values) yield return extension;
	}

	/**
	 * @brief Hierarchy, History and Locks belong on the left; everything else on the right
	 * @param tool Panel
	 * @return Preferred dock
	 */
	private IToolDock? PreferredDockFor(Tool tool) {
		return ReferenceEquals(tool, Hierarchy) || ReferenceEquals(tool, History) || ReferenceEquals(tool, Locks)
			? m_leftToolDock
			: m_rightToolDock;
	}

	/**
	 * @brief Brings a panel to the front, docking it back in first if it was closed
	 * @param tool      Panel
	 * @param preferred Dock to use if it has no previous home
	 */
	private void ShowTool(Tool tool, IToolDock? preferred) {
		if (m_rootDock is null) return;
		if (LayoutSerializer.ContainsVisible(m_rootDock, tool)) {
			SetActiveDockable(tool);
			return;
		}

		var target = PickToolDock(tool, preferred);
		if (target is null) return;

		m_rootDock.HiddenDockables?.Remove(tool);
		AddDockable(target, tool);
		SetActiveDockable(tool);
	}

	// re-open where the user last had it
	/**
	 * @brief Picks where a reopened panel goes: its last dock, then the preferred one, then any tool dock
	 * @param tool      Panel
	 * @param preferred Fallback dock
	 * @return The dock, or null if the tree has none
	 */
	private IToolDock? PickToolDock(Tool tool, IToolDock? preferred) {
		if (tool.OriginalOwner is IToolDock original && IsInTree(original)) return original;
		if (preferred is not null && IsInTree(preferred)) return preferred;
		return LayoutSerializer.EnumerateDocks(m_rootDock, false).OfType<IToolDock>().FirstOrDefault();
	}

	/**
	 * @brief Shows a panel, preferring the right dock
	 * @param tool Panel
	 */
	private void ShowRightTool(Tool tool) {
		ShowTool(tool, m_rightToolDock);
	}

	/**
	 * @brief Closes a panel if it's showing
	 * @param tool Panel
	 */
	private void HideTool(Tool tool) {
		if (LayoutSerializer.ContainsVisible(m_rootDock, tool)) CloseDockable(tool);
	}

	/**
	 * @brief Whether a dock is still part of the live tree
	 * @param dock Dock
	 * @return True if reachable from the root
	 */
	private bool IsInTree(IDock dock) {
		return ReferenceEquals(dock, m_rootDock) || LayoutSerializer.ContainsVisible(m_rootDock, dock);
	}

	/**
	 * @brief Opens a panel in its own floating window
	 * @param tool   Panel
	 * @param width  Window width in pixels
	 * @param height Window height in pixels
	 */
	private void FloatTool(Tool tool, double width, double height) {
		if (m_rootDock is null) return;

		var toolDock = CreateToolDock();
		toolDock.Id = tool.Id + "Dock";
		toolDock.Alignment = Alignment.Unset;
		toolDock.VisibleDockables = CreateList<IDockable>(tool);
		toolDock.ActiveDockable = tool;

		var layout = CreateRootDock();
		layout.Id = tool.Id + "Root";
		layout.IsCollapsable = false;
		layout.VisibleDockables = CreateList<IDockable>(toolDock);
		layout.HiddenDockables = CreateList<IDockable>();
		layout.Windows = CreateList<IDockWindow>();
		layout.ActiveDockable = toolDock;
		layout.DefaultDockable = toolDock;

		var window = CreateDockWindow();
		window.Id = tool.Id + "Window";
		window.Title = tool.Title ?? tool.Id;
		window.Width = width;
		window.Height = height;
		window.Owner = m_rootDock;
		window.Layout = layout;
		layout.Window = window;

		m_rootDock.HiddenDockables?.Remove(tool);
		m_rootDock.Windows?.Add(window);
		window.Present(false);
	}

	/**
	 * @brief Whether a panel is in a floating window
	 * @param tool Panel
	 * @return True if floating
	 */
	private bool IsToolFloating(Tool tool) {
		return m_rootDock?.Windows?.Any(w => w.Layout is { } layout && LayoutSerializer.ContainsVisible(layout, tool)) ?? false;
	}

	/**
	 * @brief Tools menu toggle: shows a hidden panel or hides a visible one
	 *
	 * Project Settings is special: it always opens floating at 1200x800 and toggling closes its window.
	 * @param id Panel id
	 * @return True if the panel is now visible
	 */
	public bool ToggleTool(string id) {
		if (ToolById(id) is not { } tool) return false;

		if (id == "ProjectSettings") {
			if (IsToolFloating(tool)) {
				var window = m_rootDock?.Windows?.FirstOrDefault(
					w => w.Layout is { } layout && LayoutSerializer.ContainsVisible(layout, tool));
				window?.Exit();
				return false;
			}

			if (LayoutSerializer.ContainsVisible(m_rootDock, tool)) {
				HideTool(tool);
				return false;
			}

			FloatTool(tool, 1200, 800);
			return true;
		}

		if (IsToolVisible(id)) {
			HideTool(tool);
			return false;
		}

		ShowTool(tool, PreferredDockFor(tool));
		return true;
	}


	/**
	 * @brief Whether a panel is docked or floating (drives the menu check marks)
	 * @param id Panel id
	 * @return True if visible
	 */
	public bool IsToolVisible(string id) {
		if (ToolById(id) is not { } tool) return false;
		return LayoutSerializer.ContainsVisible(m_rootDock, tool) || IsToolFloating(tool);
	}

	/**
	 * @brief Opens a data asset in the Data Editor, asking first if the current one has unsaved changes
	 * @param uid                   Asset uid
	 * @param virtualPath           Asset path shown in the header
	 * @param definition            Asset type definition
	 * @param contentSourceRealPath File to read content from instead of the asset (autosave recovery), or null
	 */
	public void OpenGenericEditor(
		string uid, string virtualPath, BaseAsset definition, string? contentSourceRealPath = null) {
		if (GenericEditorVm!.IsDirty)
			_ = OpenGenericEditorGated(uid, virtualPath, definition, contentSourceRealPath);
		else
			DoOpenGenericEditor(uid, virtualPath, definition, contentSourceRealPath);
	}

	/**
	 * @brief Loads the asset into the Data Editor and shows it
	 * @param uid                   Asset uid
	 * @param virtualPath           Asset path
	 * @param definition            Asset type definition
	 * @param contentSourceRealPath Alternative content file, or null
	 */
	private void DoOpenGenericEditor(
		string uid, string virtualPath, BaseAsset definition, string? contentSourceRealPath) {
		GenericEditorVm!.OpenFile(uid, virtualPath, definition, contentSourceRealPath);
		ShowRightTool(GenericEditorVm);
	}

	/**
	 * @brief Asks about unsaved Data Editor changes, then opens the new asset
	 * @param uid                   Asset uid
	 * @param virtualPath           Asset path
	 * @param definition            Asset type definition
	 * @param contentSourceRealPath Alternative content file, or null
	 * @return Completes after the answer
	 */
	private async Task OpenGenericEditorGated(
		string uid, string virtualPath, BaseAsset definition, string? contentSourceRealPath) {
		if (await GenericEditorVm!.ConfirmCloseCurrentAsync())
			DoOpenGenericEditor(uid, virtualPath, definition, contentSourceRealPath);
	}

	/**
	 * @brief Opens a schema in the Schema Editor, asking first if the current one has unsaved changes
	 * @param uid                   Schema uid
	 * @param virtualPath           Schema path
	 * @param contentSourceRealPath Alternative content file, or null
	 */
	public void OpenSchemaEditor(string uid, string virtualPath, string? contentSourceRealPath = null) {
		if (SchemaEditorVm!.IsDirty)
			_ = OpenSchemaEditorGated(uid, virtualPath, contentSourceRealPath);
		else
			DoOpenSchemaEditor(uid, virtualPath, contentSourceRealPath);
	}

	/**
	 * @brief Loads the schema and shows the Schema Editor
	 * @param uid                   Schema uid
	 * @param virtualPath           Schema path
	 * @param contentSourceRealPath Alternative content file, or null
	 */
	private void DoOpenSchemaEditor(string uid, string virtualPath, string? contentSourceRealPath) {
		SchemaEditorVm!.OpenFile(uid, virtualPath, contentSourceRealPath);
		ShowRightTool(SchemaEditorVm);
	}

	/**
	 * @brief Asks about unsaved Schema Editor changes, then opens the new schema
	 * @param uid                   Schema uid
	 * @param virtualPath           Schema path
	 * @param contentSourceRealPath Alternative content file, or null
	 * @return Completes after the answer
	 */
	private async Task OpenSchemaEditorGated(string uid, string virtualPath, string? contentSourceRealPath) {
		if (await SchemaEditorVm!.ConfirmCloseCurrentAsync())
			DoOpenSchemaEditor(uid, virtualPath, contentSourceRealPath);
	}
}
