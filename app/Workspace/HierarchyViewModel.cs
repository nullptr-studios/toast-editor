/**
 * @file HierarchyViewModel.cs
 * @author Xein
 * @date 09 Jun 2026
 * @brief Hierarchy panel view model: the node tree from the engine, selection, filtering and every node command
 * @ingroup editor_workspace
 */

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dock.Model.Mvvm.Controls;
using editor.Assets;
using editor.Components.Modals;
using editor.Engine;
using Proto.Events;
using editor.Components.Elements;

namespace editor.Workspace;

/**
 * @brief One node row in the Hierarchy panel, mirrored from the engine's UpdateHierarchyData
 *
 * Rows are kept across updates (matched by uid) so selection, fold state and rename boxes survive the
 * engine resending the whole tree after every change.
 * @mainthread
 * @ingroup editor_workspace
 */
public class HierarchyElement : INotifyPropertyChanged, IHierarchyRow {
	private double? m_visualHeight;
	public double VisualHeight {
		get => m_visualHeight ?? HierarchyConnectorLayer.RowHeight;
		set => SetField(ref m_visualHeight, (double?)value);
	}
	private string m_draftName = "";

	private bool m_isDropTarget;

	private bool m_isExpanded = true;

	private bool m_isRenaming;

	private bool m_isSelected;

	private string m_name = "";

	private bool m_enabled;

	private bool m_isPrefab;

	private int m_depth;

	/**
	 * @brief Builds a row and its children from engine data, restoring the saved fold state
	 * @param e      Node data from the engine
	 * @param owner  Hierarchy that owns the row
	 * @param parent Parent row, or null for the root
	 * @param isRoot True for the scene root
	 */
	public HierarchyElement(
		Proto.Events.HierarchyElement e, HierarchyViewModel owner, HierarchyElement? parent = null, bool isRoot = false) {
		Owner = owner;
		Parent = parent;
		Uid = e.Uid;
		IsRoot = isRoot;
		m_isExpanded = !owner.IsCollapsed(StateKey); // restore persisted fold state
		Update(e);
	}

	// s_icons and IconsFor use tuple types, which doxygen's C# parser can't handle, so they're kept out of
	// the docs. s_icons caches the three node icon sizes (1.5x, 1x, 2x) per icon name; IconsFor loads them
	// from Resources/node_icons, logging a warning and caching nulls when an icon is missing.
	private static readonly Dictionary<string, (Bitmap? Icon, Bitmap? Small, Bitmap? Large)> s_icons = [];

	private static (Bitmap? Icon, Bitmap? Small, Bitmap? Large) IconsFor(string type) {
		var iconName = ReflectionDatabase.ResolveIcon(type);
		if (s_icons.TryGetValue(iconName, out var icons)) return icons;
		try {
			icons = LoadIcons(iconName);
		} catch (Exception ex) {
			// a name that isn't in Resources/node_icons: show the default circle rather than an empty row
			Log.Warn($"Failed to open icon for {type}: {ex.Message}");
			icons = iconName == "Circle" ? default : IconsFor("");
		}
		s_icons[iconName] = icons;
		return icons;
	}

	private static (Bitmap? Icon, Bitmap? Small, Bitmap? Large) LoadIcons(string iconName) => (
		new Bitmap(AssetLoader.Open(new Uri($"avares://editor/Resources/node_icons/1.5x/{iconName}.png"))),
		new Bitmap(AssetLoader.Open(new Uri($"avares://editor/Resources/node_icons/1x/{iconName}.png"))),
		new Bitmap(AssetLoader.Open(new Uri($"avares://editor/Resources/node_icons/2x/{iconName}.png"))));

	/**
	 * @brief Applies new engine data to this row and reconciles its children
	 * @param e Node data from the engine
	 */
	internal void Update(Proto.Events.HierarchyElement e) {
		Name = e.Name;
		if (Type != e.Type) {
			Type = e.Type;
			Color = ReflectionDatabase.ResolveColor(e.Type);
			(Icon, SmallIcon, LargeIcon) = IconsFor(e.Type);
			Notify(nameof(Color));
			Notify(nameof(Icon));
			Notify(nameof(SmallIcon));
			Notify(nameof(LargeIcon));
		}
		IsPrefab = e.IsPrefab;
		PrefabUid = e.PrefabUid;
		Enabled = e.Enabled;

		// reuse existing child rows by uid, in order (a queue per uid in case of duplicates), so the
		// view keeps its row controls; only rows that are new get created
		var existing = new Dictionary<string, Queue<HierarchyElement>>();
		foreach (var child in Children) {
			if (!existing.TryGetValue(child.Uid, out var same)) existing[child.Uid] = same = new Queue<HierarchyElement>();
			same.Enqueue(child);
		}

		var children = new List<HierarchyElement>(e.Children.Count);
		foreach (var c in e.Children) {
			if (c is null) continue;
			if (existing.TryGetValue(c.Uid, out var same) && same.TryDequeue(out var kept)) {
				kept.Update(c);
				children.Add(kept);
			} else {
				children.Add(new HierarchyElement(c, Owner, this));
			}
		}

		// only touch the collection when the order or membership really changed
		if (!Children.SequenceEqual(children)) {
			Children.Clear();
			foreach (var child in children) Children.Add(child);
		}
	}

	public string Name {
		get => m_name;
		set => SetField(ref m_name, value);
	}

	public string Uid { get; }
	public string Type { get; private set; } = "";

	public bool Enabled {
		get => m_enabled;
		set => SetField(ref m_enabled, value);
	}

	public Bitmap? Icon { get; private set; }
	public Bitmap? SmallIcon { get; private set; }
	public Bitmap? LargeIcon { get; private set; }
	public string? Color { get; private set; }
	public bool IsRoot { get; private set; }

	public bool IsPrefab {
		get => m_isPrefab;
		set => SetField(ref m_isPrefab, value);
	}

	public string PrefabUid { get; set; } = "";

	public string StateKey => IsRoot ? HierarchyState.RootKey : Uid;
	public ObservableCollection<HierarchyElement> Children { get; set; } = [];
	public ObservableCollection<HierarchyElement> FilteredChildren { get; } = [];

	public IEnumerable<HierarchyElement> PickerChildren => IsPrefab ? [] : Children;

	public HierarchyViewModel Owner { get; }
	public HierarchyElement? Parent { get; }

	public bool IsInsidePrefab => Parent?.IsPrefab == true || Parent?.IsInsidePrefab == true;
	public bool CanAddChildren => !IsPrefab && !IsInsidePrefab;
	public bool CanContextBake => Owner.CanContextBake?.Invoke(this) == true;

	public int Depth {
		get => m_depth;
		set {
			if (m_depth == value) return;
			m_depth = value;
			Notify(nameof(Depth));
			Notify(nameof(ContentMargin));
		}
	}

	public int Index { get; set; }

	public Thickness ContentMargin =>
		new(HierarchyConnectorLayer.LeftPad + Depth * HierarchyConnectorLayer.IndentStep, 0, 0, 0);

	public bool IsExpanded {
		get => m_isExpanded;
		set {
			if (m_isExpanded == value) return;
			m_isExpanded = value;
			PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsExpanded)));
			PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsFolded)));
		}
	}

	public bool IsFolded => !IsExpanded && Children.Count > 0 && string.IsNullOrEmpty(Owner.FilterText);

	public bool IsSelected {
		get => m_isSelected;
		set => SetField(ref m_isSelected, value);
	}

	public bool IsDropTarget {
		get => m_isDropTarget;
		set => SetField(ref m_isDropTarget, value);
	}

	public bool IsRenaming {
		get => m_isRenaming;
		set => SetField(ref m_isRenaming, value);
	}

	public string DraftName {
		get => m_draftName;
		set {
			if (m_draftName == value) return;
			m_draftName = value;
			PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DraftName)));
		}
	}

	public event PropertyChangedEventHandler? PropertyChanged;

	/**
	 * @brief Raises PropertyChanged
	 * @param name Property name
	 */
	private void Notify(string name) {
		PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
	}

	/**
	 * @brief Sets a backing field and raises PropertyChanged if it changed
	 * @tparam T Field type
	 * @param field Backing field
	 * @param value New value
	 * @param name  Property name (filled in by the compiler)
	 */
	private void SetField<T>(ref T field, T value, [CallerMemberName] string? name = null) {
		if (EqualityComparer<T>.Default.Equals(field, value)) return;
		field = value;
		PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
	}

	/**
	 * @brief Fuzzy-filters this subtree
	 * @param query Filter text; empty shows everything
	 * @return True if this node or any descendant matches
	 */
	public bool ApplyFilter(string query) {
		FilteredChildren.Clear();

		if (string.IsNullOrEmpty(query)) {
			foreach (var child in Children) {
				child.ApplyFilter(query);
				FilteredChildren.Add(child);
			}

			return true;
		}

		foreach (var child in Children)
			if (child.ApplyFilter(query))
				FilteredChildren.Add(child);

		return FuzzyMatcher.Matches(Name, query) || FilteredChildren.Count > 0;
	}
}

/**
 * @brief The Hierarchy panel: shows the active scene tab's node tree and runs node commands
 *
 * The engine owns the tree. It sends UpdateHierarchyData after every change and the panel rebuilds
 * from it; commands only send proto events (WorkspaceCreateNode, WorkspaceMoveNodeTo, NodeChangeName,
 * ...) and wait for the next update. Selection goes back to the engine as SetFocusedNode (primary
 * node plus ExtraNodes), which drives the Inspector and the viewport gizmo.
 *
 * Context menu and shortcuts (when the panel has focus): Add Node Ctrl+A, Load Node Ctrl+Shift+A,
 * Cut Ctrl+X, Copy Ctrl+C, Paste Ctrl+V (as sibling), Paste as Child Ctrl+Shift+V, Change Type,
 * Rename F2, Duplicate Ctrl+D, Move Up Ctrl+Up, Move Down Ctrl+Down, Change Parent, Promote to Asset,
 * Save Ctrl+S, Save As Ctrl+Shift+S, Delete. After Add, Load, Paste and Duplicate the new node is
 * selected with its rename box open. The header has Add/Load buttons, a filter box, Expand/Collapse
 * All and a "show prefab children" toggle.
 *
 * Nodes inside a prefab instance are read-only: no rename, move, delete or drop.
 * @code
 * var hierarchy = new HierarchyViewModel(() => workspace);
 * hierarchy.SelectedChanged += node => Log.Info(node?.Name ?? "nothing");
 * hierarchy.FilterText = "light";
 * @endcode
 * @mainthread
 * @see HierarchyView, HierarchyElement
 * @ingroup editor_workspace
 */
public partial class HierarchyViewModel : Tool, IDisposable {
	// "end" -> engine inserts the node after the last sibling
	private const string MoveToEnd = "end";

	private readonly Listener m_listener;
	private bool m_clipboardIsCut;

	private string? m_clipboardUid;

	[ObservableProperty] private string m_filterText = "";

	private HierarchyState? m_hierState;
	private string? m_hierStateKey;

	private bool m_pendingRenameAfterUpdate;
	private HashSet<string>? m_rowUidsSnapshot;
	private bool m_disposed;
	private ulong m_hierarchyHandle;

	private ulong m_followSelectionHandle;
	private readonly Func<WorkspaceViewModel?>? m_workspaceProvider;

	[ObservableProperty] private HierarchyElement? m_selectedNode;

	private readonly HashSet<string> m_selection = [];
	private bool m_editingSelection;

	[ObservableProperty] private bool m_showPrefabChildren;

	public HierarchyViewModel() : this(null) { }

	/**
	 * @brief Creates a hierarchy and subscribes to the engine's tree events
	 * @param workspace Workspace to follow for a secondary hierarchy, or null for the docked panel (follows the active tab)
	 */
	public HierarchyViewModel(Func<WorkspaceViewModel?>? workspace) {
		m_workspaceProvider = workspace;
		IsPrimary = workspace is null;
		if (IsPrimary) Current = this;
		m_listener = new Listener();
		Root.CollectionChanged += (_, _) => {
			OnPropertyChanged(nameof(HasNodes));
			OnPropertyChanged(nameof(ShowHeader));
		};

		WorkspaceViewModel.PlayModeChanged += OnPlayModeChanged;
		ExtensionEvents.Changed += OnExtensionsReloaded;

		// engine sends UpdateHierarchyData after every change (create, delete, move, rename...)
		// we post to the UI thread because engine callbacks come on the native tick thread
		// clicking a node in the viewport: unfold its parents and select it
		m_listener.Subscribe<NodePicked>(e => {
			Dispatcher.UIThread.Post(() => {
				if (m_disposed || ActiveWorkspace is not { } workspace || e.WorkspaceHandle != workspace.EffectiveHandle) return;
				var picked = string.IsNullOrEmpty(e.Node) ? null : Find(e.Node);
				for (var parent = picked?.Parent; parent is not null; parent = parent.Parent) parent.IsExpanded = true;
				SelectedNode = picked;
			});
		});

		// enable flags changed without a tree rebuild
		m_listener.Subscribe<HierarchyNodesEnabled>(e => {
			Dispatcher.UIThread.Post(() => {
				if (m_disposed || e.WorkspaceHandle != m_hierarchyHandle || Root.Count == 0) return;
				foreach (var node in e.Nodes) {
					if (FindByUidPath(node.Path) is { } element) element.Enabled = node.Enabled;
				}
			});
		});

		// full tree update: ignore other tabs, swap the fold state when the scene changes, reconcile rows,
		// restore the selection (by uid, else by name path after play mode), then open a rename box on a
		// freshly created node
		m_listener.Subscribe<UpdateHierarchyData>(e => {
			Dispatcher.UIThread.Post(() => {
				if (m_disposed || ActiveWorkspace is not { } workspace || e.WorkspaceHandle != workspace.EffectiveHandle) return;
				if (e.IsEmpty) {
					ClearState();
					return;
				}
				var followed = m_followSelectionHandle == e.WorkspaceHandle ? SelectedNode : null;
				var followedPath = followed is null ? null : PathOf(followed);
				m_followSelectionHandle = 0;
				var otherWorkspace = m_hierarchyHandle != e.WorkspaceHandle;
				if (otherWorkspace) {
					m_pendingRenameAfterUpdate = false;
					m_rowUidsSnapshot = null;
					if (followed is null) SelectedNode = null;
				}
				m_hierarchyHandle = e.WorkspaceHandle;
				var prevUid = SelectedNode?.Uid;

				var stateKey = workspace.BackingAssetUid ?? e.Root.Uid;
				if (m_hierStateKey != stateKey) {
					m_hierState = HierarchyState.Load(stateKey);
					m_hierStateKey = stateKey;
				}
				if (Root.Count == 1 && Root[0].Uid == e.Root.Uid) {
					Root[0].Update(e.Root);
				} else {
					Root.Clear();
					Root.Add(new HierarchyElement(e.Root, this, isRoot: true));
				}

				// restore selection after the tree updates so editing a node doesnt lose focus
				var restored = prevUid is null ? null : Find(Root, prevUid) ?? FindByPath(followedPath);
				// a scene seen for the first time starts with its root selected, so the Inspector shows something
				if (restored is null && m_seenWorkspaces.Add(e.WorkspaceHandle) && Root.Count > 0) restored = Root[0];
				if (!ReferenceEquals(restored, SelectedNode)) SelectedNode = restored;
				else if (otherWorkspace && restored is not null) Events.Send(new SetFocusedNode { Node = restored.Uid });
				if (Root.Count > 0 && e.WorkspaceHandle == workspace.Handle) workspace.SetRootNode(Root[0].Uid, Root[0].Type);
				m_selection.RemoveWhere(uid => Find(uid) is null);
				ApplyFilterToRoot();
				RebuildRows();
				HierarchyChanged?.Invoke();

				if (m_pendingRenameAfterUpdate && m_rowUidsSnapshot is not null) {
					m_pendingRenameAfterUpdate = false;
					var oldUids = m_rowUidsSnapshot;
					m_rowUidsSnapshot = null;
					var newNode = Rows.FirstOrDefault(r => !oldUids.Contains(r.Uid) && !r.IsRoot);
					if (newNode is not null) {
						SelectedNode = newNode;
						newNode.DraftName = newNode.Name;
						newNode.IsRenaming = true;
						RenameStarted?.Invoke(newNode);
					}
				}
			});
		});
	}

	public static HierarchyViewModel? Current { get; private set; }

	public ObservableCollection<HierarchyElement> Root { get; } = [];

	public bool HasNodes => Root.Count > 0;

	public bool ShowHeader => IsPrimary && HasNodes;

	/**
	 * @brief Add/Load/Change Type/Promote only work in the docked panel
	 * @param target Unused
	 * @return True for the primary hierarchy
	 */
	private bool CanRestructure(HierarchyElement? target) {
		return IsPrimary;
	}

	public ObservableCollection<HierarchyElement> Rows { get; } = [];

	public WorkspaceViewModel? ActiveWorkspace =>
		m_workspaceProvider is not null ? m_workspaceProvider() : Factory is DockFactory f ? f.ActiveWorkspace : null;

	public bool IsPrimary { get; }

	public void MakeCurrent() {
		Current = this;
	}
	public ulong ActiveWorkspaceHandle => ActiveWorkspace?.EffectiveHandle ?? 0;
	public bool HasCurrentHierarchy => m_hierarchyHandle != 0 && m_hierarchyHandle == ActiveWorkspaceHandle;

	public Func<HierarchyElement, bool>? CanContextBake { get; set; }
	public Func<HierarchyElement, Task>? ContextBake { get; set; }

	public void Dispose() {
		m_disposed = true;
		WorkspaceViewModel.PlayModeChanged -= OnPlayModeChanged;
		ExtensionEvents.Changed -= OnExtensionsReloaded;
		m_listener.Dispose();
		if (ReferenceEquals(Current, this)) Current = null;
		GC.SuppressFinalize(this);
	}

	private void OnPlayModeChanged() {
		m_followSelectionHandle = SelectedNode is null ? 0 : ActiveWorkspaceHandle;
		SaveCommand.NotifyCanExecuteChanged();
		SaveAsCommand.NotifyCanExecuteChanged();
	}

	private void OnExtensionsReloaded() {
		if (SelectedNode is not null && ReferenceEquals(Current, this)) SendFocus();
	}

	public event Action? HierarchyChanged;

	private readonly HashSet<ulong> m_seenWorkspaces = [];
	public event Action<HierarchyElement>? RenameStarted;

	// raised whenever the selected node changes
	public static event Action<HierarchyElement?>? SelectionChanged;

	public event Action? SelectionSetChanged;
	public static event Action? MultiSelectionChanged;

	/**
	 * @brief Types of every selected node (the Inspector uses it for multi-edit)
	 * @return Type names
	 */
	public List<string> SelectionTypes() {
		return m_selection.Select(uid => Find(uid)?.Type).OfType<string>().ToList();
	}

	private void RaiseSelectionSetChanged() {
		SelectionSetChanged?.Invoke();
		if (IsPrimary) MultiSelectionChanged?.Invoke();
	}

	// raised whenever this hierarchy selects another node
	public event Action<HierarchyElement?>? SelectedChanged;

	// partial method hooked by the source generator -> fires when FilterText changes
	/**
	 * @brief Re-filters; typing a filter clears the selection
	 * @param value New filter
	 */
	partial void OnFilterTextChanged(string value) {
		// filtering drops the current selection so the search isn't anchored to a node
		if (!string.IsNullOrEmpty(value)) SelectedNode = null;
		ApplyFilterToRoot();
		RebuildRows();
	}

	/**
	 * @brief Rebuilds rows with or without prefab insides
	 * @param value New state
	 */
	partial void OnShowPrefabChildrenChanged(bool value) {
		RebuildRows();
		HierarchyChanged?.Invoke();
	}

	/**
	 * @brief Saved fold state of a node
	 * @param key Node state key
	 * @return True if it was collapsed
	 */
	internal bool IsCollapsed(string key) {
		return m_hierState?.Get(key, false) ?? false;
	}

	/**
	 * @brief Re-flattens the tree into Rows with the fewest collection changes
	 *
	 * Removes rows that are gone, then walks the new order moving or inserting rows, so the list
	 * keeps existing row controls (and their animations and focus).
	 */
	public void RebuildRows() {
		var rows = new List<HierarchyElement>(Rows.Count);
		var filtering = !string.IsNullOrEmpty(FilterText);
		foreach (var root in Root) Flatten(root, 0, filtering, rows);

		var keep = new HashSet<HierarchyElement>(rows);
		for (var i = Rows.Count - 1; i >= 0; i--)
			if (!keep.Contains(Rows[i]))
				Rows.RemoveAt(i);

		for (var i = 0; i < rows.Count; i++) {
			if (i < Rows.Count && ReferenceEquals(Rows[i], rows[i])) continue;
			var at = -1;
			for (var j = i + 1; j < Rows.Count; j++) {
				if (!ReferenceEquals(Rows[j], rows[i])) continue;
				at = j;
				break;
			}
			if (at >= 0) Rows.Move(at, i);
			else Rows.Insert(i, rows[i]);
		}
	}

	/**
	 * @brief Appends a node and its visible descendants
	 * @param node      Node
	 * @param depth     Indent level
	 * @param filtering A filter is active (ignores fold state)
	 * @param rows      Output list
	 */
	private void Flatten(HierarchyElement node, int depth, bool filtering, List<HierarchyElement> rows) {
		node.Depth = depth;
		node.Index = rows.Count;
		rows.Add(node);
		// stop recursing into prefab children unless the toggle is on
		if (node.IsPrefab && !ShowPrefabChildren) return;
		if (!filtering && !node.IsExpanded) return;
		foreach (var child in node.FilteredChildren) Flatten(child, depth + 1, filtering, rows);
	}

	/**
	 * @brief Folds or unfolds a node and saves the state
	 * @param node Node
	 */
	public void ToggleExpand(HierarchyElement node) {
		node.IsExpanded = !node.IsExpanded;
		m_hierState?.Set(node.StateKey, !node.IsExpanded); // store collapsed=true, expanded=false
		RebuildRows();
		HierarchyChanged?.Invoke();
	}

	[RelayCommand]
	private void ExpandAll() {
		foreach (var root in Root) SetSubtreeExpanded(root, true);
		RebuildRows();
		HierarchyChanged?.Invoke();
	}

	[RelayCommand]
	private void CollapseAll() {
		foreach (var root in Root) SetSubtreeExpanded(root, false);
		if (SelectedNode is { } sel) {
			SetSubtreeExpanded(sel, true);
			for (var p = sel.Parent; p is not null; p = p.Parent) SetExpanded(p, true);
		}

		RebuildRows();
		HierarchyChanged?.Invoke();
	}

	/**
	 * @brief Folds or unfolds a whole subtree
	 * @param node     Subtree root
	 * @param expanded New state
	 */
	private void SetSubtreeExpanded(HierarchyElement node, bool expanded) {
		SetExpanded(node, expanded);
		foreach (var c in node.Children) SetSubtreeExpanded(c, expanded);
	}

	/**
	 * @brief Folds or unfolds one node and saves the state
	 * @param node     Node
	 * @param expanded New state
	 */
	private void SetExpanded(HierarchyElement node, bool expanded) {
		node.IsExpanded = expanded;
		m_hierState?.Set(node.StateKey, !expanded);
	}

	/**
	 * @brief Whether candidate is node or below it (blocks dropping a node into itself)
	 * @param node      Subtree root
	 * @param candidate Node to look for
	 * @return True if found
	 */
	public static bool IsSelfOrDescendant(HierarchyElement node, HierarchyElement candidate) {
		if (ReferenceEquals(node, candidate)) return true;
		foreach (var c in node.Children)
			if (IsSelfOrDescendant(c, candidate))
				return true;
		return false;
	}

	/**
	 * @brief Drop onto a row: moves the dragged nodes to the end of its children
	 * @param dragged Node under the pointer when the drag started
	 * @param target  New parent
	 */
	public void DropInto(HierarchyElement dragged, HierarchyElement target) {
		foreach (var node in GetDragSet(dragged)) {
			if (node.Uid == target.Uid) continue;
			Events.Send(new WorkspaceMoveNodeTo { Target = node.Uid, NewParent = target.Uid, Predecessor = MoveToEnd });
		}
	}

	/**
	 * @brief Drop on a row's edge: moves the dragged nodes before or after it, keeping their order
	 * @param dragged Node under the pointer when the drag started
	 * @param target  Sibling to drop next to
	 * @param after   True to drop below it
	 */
	public void DropBeside(HierarchyElement dragged, HierarchyElement target, bool after) {
		if (target.Parent is not { } parent) return; // root has no siblings
		var siblings = parent.Children;
		var idx = siblings.IndexOf(target);
		if (idx < 0) return;

		var moving = GetDragSet(dragged);
		// "before" needs the nearest sibling above that isn't itself moving; each moved node then chains after the previous
		var predecessor = after ? target.Uid : "";
		if (!after) {
			for (var i = idx - 1; i >= 0; i--) {
				if (moving.Any(node => node.Uid == siblings[i].Uid)) continue;
				predecessor = siblings[i].Uid;
				break;
			}
		}

		var adjacent = after ? target.Uid : idx > 0 ? siblings[idx - 1].Uid : "";
		if (moving.Count == 1 && moving[0].Uid == adjacent) return; // already in place
		foreach (var node in moving) {
			Events.Send(new WorkspaceMoveNodeTo { Target = node.Uid, NewParent = parent.Uid, Predecessor = predecessor });
			predecessor = node.Uid;
		}
	}

	public int SelectionCount => m_selection.Count;

	/**
	 * @brief Whether a node is selected
	 * @param node Node
	 * @return True if selected
	 */
	public bool IsInSelection(HierarchyElement node) {
		return m_selection.Contains(node.Uid);
	}

	/**
	 * @brief Plain click: selects just this node
	 * @param node Node
	 */
	public void SelectOnly(HierarchyElement node) {
		m_selection.Clear();
		m_selection.Add(node.Uid);
		SetPrimary(node);
		SendFocus();
		RaiseSelectionSetChanged();
	}

	/**
	 * @brief Ctrl+click: adds or removes a node; removing the primary promotes another selected node
	 * @param node Node
	 */
	public void ToggleInSelection(HierarchyElement node) {
		if (m_selection.Add(node.Uid)) {
			SetPrimary(node);
		} else {
			m_selection.Remove(node.Uid);
			if (ReferenceEquals(SelectedNode, node))
				SetPrimary(m_selection.Select(uid => Find(uid)).FirstOrDefault(found => found is not null));
		}

		SendFocus();
		RaiseSelectionSetChanged();
	}

	/**
	 * @brief Shift+click: selects every visible row between the primary and this node
	 * @param node Node
	 */
	public void SelectRange(HierarchyElement node) {
		var anchor = SelectedNode is { } primary ? Rows.IndexOf(primary) : -1;
		var end = Rows.IndexOf(node);
		if (anchor < 0 || end < 0) {
			SelectOnly(node);
			return;
		}

		m_selection.Clear();
		for (var i = Math.Min(anchor, end); i <= Math.Max(anchor, end); i++) m_selection.Add(Rows[i].Uid);
		SendFocus();
		RaiseSelectionSetChanged();
	}

	private void SendFocus() {
		var focus = new SetFocusedNode { Node = SelectedNode?.Uid ?? "" };
		foreach (var uid in m_selection)
			if (uid != SelectedNode?.Uid) focus.ExtraNodes.Add(uid);
		Events.Send(focus);
	}

	/**
	 * @brief Changes the primary node without resetting the selection set
	 * @param node New primary, or null
	 */
	private void SetPrimary(HierarchyElement? node) {
		m_editingSelection = true;
		SelectedNode = node;
		m_editingSelection = false;
	}

	/**
	 * @brief Nodes a drag moves: the whole selection if the dragged node is in it, else just that node
	 *
	 * Children of selected nodes are skipped (they move with their parent), as are the root and
	 * prefab insides; the list is in tree order.
	 * @param dragged Node the drag started on
	 * @return Nodes to move
	 */
	public List<HierarchyElement> GetDragSet(HierarchyElement dragged) {
		var set = new List<HierarchyElement>();
		if (m_selection.Count > 1 && m_selection.Contains(dragged.Uid)) {
			foreach (var root in Root) Collect(root, false);
		}

		void Collect(HierarchyElement node, bool underSelected) {
			var selected = !node.IsRoot && m_selection.Contains(node.Uid);
			if (selected && !underSelected && !node.IsInsidePrefab) set.Add(node);
			foreach (var child in node.Children) Collect(child, underSelected || selected);
		}

		return set.Count > 0 ? set : [dragged];
	}

	/**
	 * @brief Resets the selection set (unless multi-selecting), tells the engine, and raises the events
	 * @param value New primary node
	 */
	partial void OnSelectedNodeChanged(HierarchyElement? value) {
		if (!m_editingSelection) {
			m_selection.Clear();
			if (value is not null) m_selection.Add(value.Uid);
		}

		// tell the engine which node to stream inspector data for ("" clears the focus)
		SendFocus();
		SelectedChanged?.Invoke(value);
		if (IsPrimary) SelectionChanged?.Invoke(value);
	}

	private void ApplyFilterToRoot() {
		foreach (var root in Root) root.ApplyFilter(FilterText);
	}

	public void Clear() {
		if (Dispatcher.UIThread.CheckAccess()) ClearState();
		else Dispatcher.UIThread.Post(() => ClearState());
	}

	// keepSelection leaves the selected element in place until the next tree replaces it
	/**
	 * @brief Drops the tree and its state
	 * @param keepSelection Leave the selected element until the next tree replaces it
	 */
	private void ClearState(bool keepSelection = false) {
		Root.Clear();
		Rows.Clear();
		if (!keepSelection) SelectedNode = null;
		m_hierState = null;
		m_hierStateKey = null;
		m_hierarchyHandle = 0;
		m_pendingRenameAfterUpdate = false;
		m_rowUidsSnapshot = null;
		HierarchyChanged?.Invoke();
	}

	/**
	 * @brief Name path from the root to a node, for matching it in a different tree
	 * @param node Node
	 * @return Names, root excluded
	 */
	private static List<string> PathOf(HierarchyElement node) {
		var path = new List<string>();
		for (var current = node; current.Parent is not null; current = current.Parent) path.Add(current.Name);
		path.Reverse();
		return path;
	}

	/**
	 * @brief Finds a node by name path
	 * @param path Names from PathOf(), or null
	 * @return Node, or null
	 */
	private HierarchyElement? FindByPath(List<string>? path) {
		if (path is null || Root.Count == 0) return null;
		var current = Root[0];
		foreach (var name in path) {
			current = current.Children.FirstOrDefault(c => c.Name == name);
			if (current is null) return null;
		}

		return current;
	}

	/**
	 * @brief Finds a node by uid path, root uid first
	 * @param path Uids from the root down
	 * @return Node, or null
	 */
	private HierarchyElement? FindByUidPath(IReadOnlyList<string> path) {
		if (path.Count == 0 || Root.Count == 0 || Root[0].Uid != path[0]) return null;
		var current = Root[0];
		for (var i = 1; i < path.Count && current is not null; i++) {
			HierarchyElement? next = null;
			foreach (var child in current.Children) {
				if (child.Uid != path[i]) continue;
				next = child;
				break;
			}
			current = next;
		}
		return current;
	}

	/**
	 * @brief Finds a node by uid
	 * @param uid Node uid
	 * @return Node, or null
	 */
	public HierarchyElement? Find(string uid) {
		return Find(Root, uid);
	}

	/**
	 * @brief Depth-first uid search
	 * @param elements Rows to search
	 * @param uid      Node uid
	 * @return Node, or null
	 */
	private static HierarchyElement? Find(IEnumerable<HierarchyElement> elements, string uid) {
		foreach (var el in elements) {
			if (el.Uid == uid) return el;
			if (Find(el.Children, uid) is { } found) return found;
		}

		return null;
	}

	// explicit arg -> selected node -> root, fallback chain for all hierarchy commands
	/**
	 * @brief Node a command acts on: the argument, else the selection, else the root; null if the tree is stale
	 * @param target Node from the context menu, or null for a shortcut
	 * @return Node, or null
	 */
	private HierarchyElement? Target(HierarchyElement? target) {
		if (ActiveWorkspace is not { } workspace || workspace.EffectiveHandle != m_hierarchyHandle) return null;
		return target ?? SelectedNode ?? (Root.Count > 0 ? Root[0] : null);
	}

	/**
	 * @brief Add Node (Ctrl+A): pick a type, create it as a child, then rename it
	 * @param target Parent, or null
	 * @return Completes after the type dialog
	 */
	[RelayCommand(CanExecute = nameof(CanRestructure))]
	private async Task AddNode(HierarchyElement? target) {
		var t = Target(target);
		if (t is null || t.IsPrefab || t.IsInsidePrefab) return;

		if (App.MainWindow is not { } owner) return;
		var type = await new NodeTypeTree().ShowDialog<string?>(owner);
		if (type is null) return;

		SetExpanded(t, true);
		m_rowUidsSnapshot = new HashSet<string>(Rows.Select(r => r.Uid));
		m_pendingRenameAfterUpdate = true;
		Events.Send(new WorkspaceCreateNode { Parent = t.Uid, Type = type });
	}

	/**
	 * @brief Load Node (Ctrl+Shift+A): pick a .node asset and spawn it as a child
	 * @param target Parent, or null
	 * @return Completes after the asset dialog
	 */
	[RelayCommand(CanExecute = nameof(CanRestructure))]
	private async Task LoadNode(HierarchyElement? target) {
		var t = Target(target);
		if (t is null || t.IsPrefab || t.IsInsidePrefab) return;

		if (App.MainWindow is not { } owner) return;
		var uid = await new AssetList("Node").ShowDialog<string?>(owner);
		if (uid is null) return;

		SetExpanded(t, true);
		m_rowUidsSnapshot = new HashSet<string>(Rows.Select(r => r.Uid));
		m_pendingRenameAfterUpdate = true;
		Events.Send(new WorkspaceSpawn { Parent = t.Uid, IsUri = false, Uid = uid });
	}

	/**
	 * @brief Cut (Ctrl+X): copies the node; the next paste removes the original
	 * @param target Node, or null
	 */
	[RelayCommand]
	private void Cut(HierarchyElement? target) {
		var t = Target(target);
		if (t is null || t.IsRoot || t.IsInsidePrefab) return;
		m_clipboardUid = t.Uid;
		m_clipboardIsCut = true;
		Events.Send(new WorkspaceCopyNode { Source = t.Uid });
	}

	/**
	 * @brief Copy (Ctrl+C): the engine keeps the copied subtree
	 * @param target Node, or null
	 */
	[RelayCommand]
	private void Copy(HierarchyElement? target) {
		var t = Target(target);
		if (t is null || t.IsInsidePrefab) return;
		m_clipboardUid = t.Uid;
		m_clipboardIsCut = false;
		Events.Send(new WorkspaceCopyNode { Source = t.Uid });
	}

	/**
	 * @brief Paste (Ctrl+V): pastes as a sibling of the target
	 * @param target Node, or null
	 */
	[RelayCommand]
	private void Paste(HierarchyElement? target) {
		var selected = Target(target);
		PasteInto(selected?.Parent ?? selected);
	}

	/**
	 * @brief Paste as Child (Ctrl+Shift+V)
	 * @param target New parent, or null
	 */
	[RelayCommand]
	private void PasteAsChild(HierarchyElement? target) {
		PasteInto(Target(target));
	}

	/**
	 * @brief Sends WorkspacePasteNode, then removes the original for a cut (refused if pasting a cut node into itself)
	 * @param t Parent
	 */
	private void PasteInto(HierarchyElement? t) {
		if (m_clipboardUid is null) return;
		if (t is null || t.IsPrefab || t.IsInsidePrefab) return;
		if (m_clipboardIsCut && Find(m_clipboardUid) is { } source && IsSelfOrDescendant(source, t)) return;
		SetExpanded(t, true);

		m_rowUidsSnapshot = new HashSet<string>(Rows.Select(r => r.Uid));
		m_pendingRenameAfterUpdate = true;
		Events.Send(new WorkspacePasteNode { Parent = t.Uid });
		if (m_clipboardIsCut) {
			Events.Send(new WorkspaceRemoveNode { Target = m_clipboardUid });
			m_clipboardUid = null;
			m_clipboardIsCut = false;
		}
	}

	/**
	 * @brief Rename (F2): opens the rename box
	 * @param target Node, or null
	 */
	[RelayCommand(CanExecute = nameof(CanRename))]
	private void Rename(HierarchyElement? target) {
		var t = Target(target);
		if (t is null) return;
		t.DraftName = t.Name;
		t.IsRenaming = true;
		RenameStarted?.Invoke(t);
	}

	/**
	 * @brief The root can't be renamed
	 * @param target Node, or null
	 * @return True if renamable
	 */
	private bool CanRename(HierarchyElement? target) {
		var t = target ?? SelectedNode;
		return t is not null && !t.IsRoot;
	}

	/**
	 * @brief Change Type: pick a new node type and convert the node
	 * @param target Node, or null
	 * @return Completes after the dialog
	 */
	[RelayCommand(CanExecute = nameof(CanRestructure))]
	private async Task ChangeType(HierarchyElement? target) {
		var t = Target(target);
		if (t is null || t.IsPrefab || t.IsInsidePrefab) return;

		if (App.MainWindow is not { } owner) return;
		var type = await new NodeTypeTree().ShowDialog<string?>(owner);
		if (type is null) return;

		Events.Send(new NodeChangeType { Node = t.Uid, Type = type });
	}

	/**
	 * @brief Duplicate (Ctrl+D): copies the node next to itself and opens its rename box
	 * @param target Node, or null
	 */
	[RelayCommand]
	private void Duplicate(HierarchyElement? target) {
		var t = Target(target);
		if (t is null || t.IsRoot || t.IsInsidePrefab) return;
		m_rowUidsSnapshot = new HashSet<string>(Rows.Select(r => r.Uid));
		m_pendingRenameAfterUpdate = true;
		Events.Send(new WorkspaceDuplicateNode { Source = t.Uid, Parent = t.Parent?.Uid ?? "" });
	}

	/**
	 * @brief Move Up (Ctrl+Up) among siblings
	 * @param target Node, or null
	 */
	[RelayCommand]
	private void MoveUp(HierarchyElement? target) {
		var t = Target(target);
		if (t?.Parent is not { } parent || t.IsInsidePrefab) return;
		var siblings = parent.Children;
		var i = siblings.IndexOf(t);
		if (i <= 0) return;
		// predecessor is i-2 (the node before the one we're skipping over)
		// empty string means "insert at the start"
		var before = i - 2 >= 0 ? siblings[i - 2].Uid : "";
		Events.Send(new WorkspaceMoveNodeTo { Target = t.Uid, NewParent = parent.Uid, Predecessor = before });
	}

	/**
	 * @brief Move Down (Ctrl+Down) among siblings
	 * @param target Node, or null
	 */
	[RelayCommand]
	private void MoveDown(HierarchyElement? target) {
		var t = Target(target);
		if (t?.Parent is not { } parent || t.IsInsidePrefab) return;
		var siblings = parent.Children;
		var i = siblings.IndexOf(t);
		if (i < 0 || i >= siblings.Count - 1) return;
		// move after i+1 (the node below us becomes our predecessor)
		Events.Send(new WorkspaceMoveNodeTo
			{ Target = t.Uid, NewParent = parent.Uid, Predecessor = siblings[i + 1].Uid });
	}

	/**
	 * @brief Change Parent: pick a new parent from a tree dialog
	 * @param target Node, or null
	 * @return Completes after the dialog
	 */
	[RelayCommand]
	private async Task ChangeParent(HierarchyElement? target) {
		var t = Target(target);
		if (t?.Parent is not { } prevParent || t.IsInsidePrefab) return;

		if (App.MainWindow is not { } owner) return;
		var w = new HierarchyTree(Root, t);
		var newParent = await w.ShowDialog<string?>(owner);
		if (newParent is null || newParent == t.Uid || newParent == prevParent.Uid) return;

		Events.Send(new WorkspaceMoveNodeTo { Target = t.Uid, NewParent = newParent, Predecessor = MoveToEnd });
	}

	/**
	 * @brief Promote to asset: saves the node subtree as a new .node file and replaces it with an instance
	 *
	 * Creates the empty file and its .meta, rebuilds the asset database, then asks the engine to write it.
	 * @param target Node, or null
	 * @return Completes after the save dialog
	 */
	[RelayCommand(CanExecute = nameof(CanRestructure))]
	private async Task Promote(HierarchyElement? target) {
		var t = Target(target);
		if (t is null || t.IsRoot || t.IsPrefab || t.IsInsidePrefab) return;

		var virtualPath = await App.Modals.ShowSaveFile(t.Name);
		if (virtualPath is null) return;

		var realPath = ProjectContext.Resolve(virtualPath);
		Directory.CreateDirectory(Path.GetDirectoryName(realPath)!);
		File.WriteAllBytes(realPath, Array.Empty<byte>());
		var uid = UidGenerator.Generate();
		MetaFile.Write(realPath, new MetaHeader { Uid = uid, Type = "node" });
		AssetDatabase.RebuildAssetDatabase();
		Events.Send(new ReloadAssetsManifest());
		Events.Send(new WorkspacePromoteNode { Target = t.Uid, Path = virtualPath });
	}

	/**
	 * @brief Eye toggle on a row: flips the node's enabled flag
	 * @param target Node, or null
	 */
	[RelayCommand]
	private void ToggleEnabled(HierarchyElement? target) {
		var t = target ?? SelectedNode;
		if (t is null || t.IsInsidePrefab) return;
		Events.Send(new NodeEnabled { Node = t.Uid, Enabled = !t.Enabled });
	}

	// saving is locked while any tab is in play mode
	/**
	 * @brief Saving is locked while any tab is playing
	 * @return True when nothing plays
	 */
	private static bool CanSave() {
		return !WorkspaceViewModel.AnyPlayActive;
	}

	/**
	 * @brief Save (Ctrl+S) the active scene
	 * @param target Unused
	 * @return Completes after saving
	 */
	[RelayCommand(CanExecute = nameof(CanSave))]
	private async Task Save(HierarchyElement? target) {
		if (ActiveWorkspace is { } ws) await ws.Save();
	}

	/**
	 * @brief Save As (Ctrl+Shift+S)
	 * @param target Unused
	 * @return Completes after saving
	 */
	[RelayCommand(CanExecute = nameof(CanSave))]
	private async Task SaveAs(HierarchyElement? target) {
		if (ActiveWorkspace is { } ws) await ws.SaveAs();
	}

	/**
	 * @brief Delete: removes the node (not the root, not during a rename, not inside a prefab)
	 * @param target Node
	 */
	[RelayCommand]
	private void Delete(HierarchyElement? target) {
		if (Rows.Any(r => r.IsRenaming)) return;
		if (target is null || Root.Count == 0 || target == Root[0] || target.IsInsidePrefab) return;
		Events.Send(new WorkspaceRemoveNode { Target = target.Uid });
	}

	/**
	 * @brief Runs the extension bake action for a node
	 * @param target Node
	 * @return Completes when the bake finishes
	 */
	[RelayCommand]
	private async Task BakeContext(HierarchyElement? target) {
		if (target is not null && CanContextBake?.Invoke(target) == true && ContextBake is not null)
			await ContextBake(target);
	}
}
