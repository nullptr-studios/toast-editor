/**
 * @file SignalConnectionWindow.axaml.cs
 * @author Xein
 * @date 08 Sep 2026
 * @brief The "Connect signal" dialog: pick a target node, a function on it, and bind its parameters
 * @ingroup editor_workspace
 */

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.ComponentModel;
using editor.Components.Elements;
using editor.Engine;
using Proto.Events;

namespace editor.Workspace;

/**
 * @brief One entry in the dialog's function list
 *
 * Incompatible or already-connected functions stay in the list at 45% opacity with the reason as tooltip.
 * @ingroup editor_workspace
 */
public sealed class SignalFunctionViewModel {
	/**
	 * @brief Wraps a callable and builds its signature text and color swatch
	 * @param callable Callable from reflection or from the engine
	 */
	public SignalFunctionViewModel(SignalCallable callable) {
		Source = callable;
		Signature = $"{callable.Name}({string.Join(", ", callable.Parameters.Select(p => $"{p.Name}: {SignalTypes.Display(p.Type)}"))})";
		Brush = CreateBrush(callable);
		DeclaringClass = callable.DeclaringClass;
	}

	public SignalCallable Source { get; }
	public string Name => Source.Name;
	public string Signature { get; }
	public bool IsEnabled => Source.Compatible && !Source.AlreadyConnected;
	public double Opacity => IsEnabled ? 1 : 0.45;
	public bool ForwardsArgs => Source.ForwardsArgs;
	public string DisabledReason => Source.DisabledReason;
	public IBrush Brush { get; }
	public string DeclaringClass { get; }
	public bool ShowHeader { get; set; }

	/**
	 * @brief Picks the swatch: SignalsViewModel's C++ or Lua brush, or a hard 50/50 diagonal split of both
	 * @param callable Callable
	 * @return The brush
	 */
	private static IBrush CreateBrush(SignalCallable callable) {
		if (callable.HasCpp && callable.HasLua) {
			return new LinearGradientBrush {
				StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
				EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
				GradientStops = {
					new GradientStop(ToColor(SignalsViewModel.SourceBrush(SignalConnectionSource.Cpp)), 0.499),
					new GradientStop(ToColor(SignalsViewModel.SourceBrush(SignalConnectionSource.Lua)), 0.5)
				}
			};
		}
		return SignalsViewModel.SourceBrush(callable.HasLua ? SignalConnectionSource.Lua : SignalConnectionSource.Cpp);
	}

	/**
	 * @brief Color of a solid brush, gray otherwise
	 * @param brush Brush
	 * @return Color
	 */
	private static Color ToColor(IBrush brush) => brush is ISolidColorBrush solid ? solid.Color : Colors.Gray;
}

// positional records confuse doxygen's C# parser (it reads the parameter list as a function), so the
// record is kept out of the docs
/**
 * @brief What the dialog returns on Connect
 * @param TargetUid Node to call
 * @param Function  Function to call on it
 * @param Bindings  One binding per parameter: a signal argument or a fixed value
 */
public sealed record SignalConnectionResult(
	string TargetUid, SignalFunctionViewModel Function, IReadOnlyList<ParamBinding> Bindings);

/**
 * @brief A row in the dialog's node tree, with the name split for search highlighting
 * @param element  Hierarchy node
 * @param segments Name pieces; matched ones are highlighted
 * @param children Child rows that survived the filter
 * @ingroup editor_workspace
 */
public sealed class SignalNodeRow(HierarchyElement element, IReadOnlyList<TextSegment> segments, IReadOnlyList<SignalNodeRow> children) {
	public HierarchyElement Element { get; } = element;
	public IReadOnlyList<TextSegment> Segments { get; } = segments;
	public IReadOnlyList<SignalNodeRow> Children { get; } = children;
}

/**
 * @brief State of the signal connection dialog
 *
 * Left: the scene tree with a fuzzy search box. Middle: the functions of the selected node, grouped by
 * declaring class with Lua first. Right: one slot per parameter of the selected function; drag a signal
 * argument chip onto a slot to forward it, or type a fixed value. Connect is enabled once every
 * parameter is bound.
 *
 * The function list fills in two steps: straight away from the C++ reflection database
 * (PopulateReflectedFunctions()), then replaced by the engine's answer to RequestSignalCallables, which
 * adds Lua functions and the "already connected" flags.
 * @mainthread
 * @ingroup editor_workspace
 */
public partial class SignalConnectionDialogViewModel : ObservableObject, IDisposable {
	private static ulong s_request;
	private readonly Listener? m_listener;
	private readonly SignalItemViewModel? m_signal;
	private ulong m_activeRequest;

	[ObservableProperty] private HierarchyElement? m_selectedNode;
	[ObservableProperty] private SignalFunctionViewModel? m_selectedFunction;
	[ObservableProperty] private string m_searchText = "";
	[ObservableProperty] private SignalNodeRow? m_selectedRow;
	[ObservableProperty] private string m_emptyMessage = "Select a node to see its functions";

	/**
	 * @brief Sets up the dialog for one signal
	 * @param hierarchy Hierarchy panel; its tree is the node list
	 * @param signal    Signal to connect
	 */
	public SignalConnectionDialogViewModel(HierarchyViewModel hierarchy, SignalItemViewModel signal) {
		m_signal = signal;
		m_listener = new Listener();
		SignalText = signal.Signature;
		Nodes = hierarchy.Root;
		SignalArgs = signal.Arguments.Select((type, index) => new SignalArgChip(index, type)).ToArray();
		m_listener.SubscribeOnUiThread<SignalCallables>(ApplyCallables);
		RebuildRows();
	}

	public string SignalText { get; }

	public ObservableCollection<HierarchyElement> Nodes { get; }
	public ObservableCollection<SignalNodeRow> NodeRows { get; } = [];
	public ObservableCollection<SignalFunctionViewModel> Functions { get; } = [];
	public ObservableCollection<SignalParameterViewModel> Parameters { get; } = [];
	public IReadOnlyList<SignalArgChip> SignalArgs { get; }
	public bool HasSignalArgs => SignalArgs.Count > 0;
	public bool HasParameters => Parameters.Count > 0;
	public bool ShowNoParameters => SelectedFunction is not null && Parameters.Count == 0;
	public bool CanAccept => SelectedNode is not null && SelectedFunction?.IsEnabled == true && Parameters.All(p => p.IsBound);

	public string AcceptHint {
		get {
			if (SelectedFunction is null || !SelectedFunction.IsEnabled) return "";
			var missing = Parameters.Where(p => !p.IsBound).Select(p => p.Name).ToArray();
			return missing.Length == 0 ? "" : $"Bind {string.Join(", ", missing)} to continue";
		}
	}

	partial void OnSearchTextChanged(string value) => RebuildRows();

	partial void OnSelectedRowChanged(SignalNodeRow? value) {
		if (value is not null) SelectedNode = value.Element;
	}

	private void RebuildRows() {
		NodeRows.Clear();
		foreach (var node in Nodes)
			if (BuildRow(node) is { } row)
				NodeRows.Add(row);

		SelectedRow = SelectedNode is null ? null : FindRow(NodeRows, SelectedNode);
	}

	/**
	 * @brief Builds a row; with a search, keeps nodes that match or have a matching descendant
	 * @param element Node
	 * @return Row, or null when filtered out
	 */
	private SignalNodeRow? BuildRow(HierarchyElement element) {
		var children = element.PickerChildren.Select(BuildRow).OfType<SignalNodeRow>().ToList();
		var own = string.IsNullOrWhiteSpace(SearchText) ? null : FuzzyMatcher.Segments(element.Name, SearchText);
		if (!string.IsNullOrWhiteSpace(SearchText) && own is null && children.Count == 0) return null;
		return new SignalNodeRow(element, own ?? [new TextSegment(element.Name, false)], children);
	}

	/**
	 * @brief Depth-first search for a node's row
	 * @param rows    Rows to search
	 * @param element Node
	 * @return Row, or null
	 */
	private static SignalNodeRow? FindRow(IEnumerable<SignalNodeRow> rows, HierarchyElement element) {
		foreach (var row in rows) {
			if (row.Element == element) return row;
			if (FindRow(row.Children, element) is { } found) return found;
		}

		return null;
	}

	partial void OnSelectedNodeChanged(HierarchyElement? value) {
		SelectedFunction = null;
		Functions.Clear();
		EmptyMessage = value is null ? "Select a node to see its functions" : "This node has no callable functions";
		RaiseAcceptChanged();
		if (value is null || m_signal is null) return;
		PopulateReflectedFunctions(value.Type);
		m_activeRequest = ++s_request;
		Events.Send(new RequestSignalCallables {
			Request = m_activeRequest, SourceNode = m_signal.NodeUid, DeclaringType = m_signal.DeclaringType,
			Signal = m_signal.Name, TargetNode = value.Uid
		});
	}

	partial void OnSelectedFunctionChanged(SignalFunctionViewModel? value) {
		foreach (var parameter in Parameters) parameter.PropertyChanged -= OnParameterChanged;
		Parameters.Clear();
		if (value is not null) {
			foreach (var parameter in value.Source.Parameters) {
				var item = new SignalParameterViewModel(parameter.Name, parameter.Type, SignalArgs);
				item.PropertyChanged += OnParameterChanged;
				Parameters.Add(item);
			}
		}
		OnPropertyChanged(nameof(HasParameters));
		OnPropertyChanged(nameof(ShowNoParameters));
		RaiseAcceptChanged();
	}

	/**
	 * @brief Refreshes the Connect state when a slot's bound state changes
	 * @param sender The parameter
	 * @param e      Which property changed
	 */
	private void OnParameterChanged(object? sender, PropertyChangedEventArgs e) {
		if (e.PropertyName is nameof(SignalParameterViewModel.IsBound)) RaiseAcceptChanged();
	}

	private void RaiseAcceptChanged() {
		OnPropertyChanged(nameof(CanAccept));
		OnPropertyChanged(nameof(AcceptHint));
	}

	/**
	 * @brief Binds a signal argument to a parameter if the types fit (SignalTypes::CanFeed)
	 * @param parameter Slot
	 * @param argIndex  Signal argument index
	 * @return False if out of range or the types don't fit
	 */
	public bool TryBind(SignalParameterViewModel parameter, int argIndex) {
		if (argIndex < 0 || argIndex >= SignalArgs.Count) return false;
		if (!SignalTypes.CanFeed(SignalArgs[argIndex].Type, parameter.Type)) return false;
		parameter.BoundArg = argIndex;
		return true;
	}

	/**
	 * @brief Same check as TryBind() without binding; drives the drag-over cursor
	 * @param parameter Slot
	 * @param argIndex  Signal argument index
	 * @return True if the drop would be accepted
	 */
	public bool CanBind(SignalParameterViewModel parameter, int argIndex) =>
		argIndex >= 0 && argIndex < SignalArgs.Count && SignalTypes.CanFeed(SignalArgs[argIndex].Type, parameter.Type);

	public IReadOnlyList<ParamBinding> CreateBindings() => Parameters.Select(p => p.ToBinding()).ToArray();

	/**
	 * @brief Replaces the reflected list with the engine's, keeping the selected function by name
	 *
	 * Stale answers (older request or another node) are dropped. An empty answer keeps the reflected list.
	 * @param response Engine reply
	 */
	private void ApplyCallables(SignalCallables response) {
		if (response.Request != m_activeRequest || response.TargetNode != SelectedNode?.Uid) return;
		if (!string.IsNullOrEmpty(response.Error)) {
			// the engine can't resolve
			// drop every connection it has
			SelectedFunction = null;
			Functions.Clear();
			EmptyMessage = response.Error;
			return;
		}
		if (response.Callables.Count > 0) {
			// replacing the items drops the ListBox selection so restore it by name
			var selected = SelectedFunction?.Name;
			Replace(response.Callables.Select(callable => new SignalFunctionViewModel(callable)));
			SelectedFunction = Functions.FirstOrDefault(function => function.Name == selected);
		}
		EmptyMessage = Functions.Count == 0 ? "This node has no callable functions" : "";
	}

	/**
	 * @brief Lists the C++ methods of a node type and its base classes from the reflection database
	 *
	 * Walks up the parent chain; a name seen on a derived class hides the base version. Methods that return
	 * a value, or take a parameter SignalTypes can't bind (containers), are listed but disabled.
	 * @param typeName Node type, possibly namespaced (`toast::Node3D`)
	 */
	private void PopulateReflectedFunctions(string typeName) {
		if (ReflectionDatabase.Nodes is null) return;
		var seen = new HashSet<string>();
		var found = new List<SignalFunctionViewModel>();
		var type = Bare(typeName);
		while (ReflectionDatabase.Nodes.TryGetValue(type, out var info)) {
			foreach (var method in info.Methods) {
				if (!seen.Add(method.Name)) continue;
				var returnsVoid = NormalizeType(method.ReturnType) == "void";
				var container = method.Parameters.FirstOrDefault(p => !SignalTypes.IsBindable(p.Type));
				var callable = new SignalCallable {
					Name = method.Name,
					DeclaringClass = type,
					HasCpp = true,
					Compatible = returnsVoid && container is null,
					ForwardsArgs = method.Parameters.Length > 0,
					DisabledReason = !returnsVoid ? "The function returns a value"
						: container is null ? "" : $"Parameter '{container.Name}' is a container, which cannot be bound"
				};
				callable.Parameters.AddRange(method.Parameters.Select(p => new SignalParameter { Name = p.Name, Type = p.Type }));
				found.Add(new SignalFunctionViewModel(callable));
			}
			if (info.Parent is null) break;
			type = Bare(info.Parent.Name);
		}
		Replace(found);
		EmptyMessage = Functions.Count == 0 ? "This node has no callable functions" : "";
	}

	/**
	 * @brief Fills Functions grouped by class (Lua first, then in first-seen order), names sorted case-insensitively
	 * @param incoming New functions
	 */
	private void Replace(IEnumerable<SignalFunctionViewModel> incoming) {
		var all = incoming.ToList();
		var classes = all.Select(function => function.DeclaringClass).Distinct().ToList();
		if (classes.Remove("Lua")) classes.Insert(0, "Lua");

		Functions.Clear();
		foreach (var declaringClass in classes) {
			var first = true;
			foreach (var function in all.Where(function => function.DeclaringClass == declaringClass)
				         .OrderBy(function => function.Name, StringComparer.OrdinalIgnoreCase)) {
				function.ShowHeader = first;
				first = false;
				Functions.Add(function);
			}
		}
	}

	/**
	 * @brief Strips the namespace
	 * @param type E.g. `toast::Node3D`
	 * @return E.g. `Node3D`
	 */
	private static string Bare(string type) {
		var index = type.LastIndexOf(':');
		return index < 0 ? type : type[(index + 1)..];
	}

	/**
	 * @brief Removes `const`, `&` and spaces so `const void &` compares as `void`
	 * @param type C++ type text
	 * @return Normalized text
	 */
	private static string NormalizeType(string type) {
		return type.Replace("const", "", StringComparison.Ordinal)
			.Replace("&", "", StringComparison.Ordinal)
			.Replace(" ", "", StringComparison.Ordinal);
	}

	public void Dispose() {
		foreach (var parameter in Parameters) parameter.PropertyChanged -= OnParameterChanged;
		m_listener?.Dispose();
	}
}

/**
 * @brief The modal dialog window, handles dragging argument chips onto parameter slots
 *
 * Chips and slots are found by their XAML `Tag` ("arg-chip", "param-slot"). A drag starts after the
 * pointer moves 4 px with the left button down.
 * @ingroup editor_workspace
 */
public partial class SignalConnectionWindow : Window {
	private static readonly DataFormat<SignalArgChip> s_argFormat =
		DataFormat.CreateInProcessFormat<SignalArgChip>("toast-signal-arg");

	private Point m_pressPoint;
	private SignalArgChip? m_pressedChip;
	private PointerPressedEventArgs? m_pressArgs;

	public SignalConnectionWindow() {
		InitializeComponent();
		AddHandler(DragDrop.DragOverEvent, OnDragOverSlot);
		AddHandler(DragDrop.DropEvent, OnDropSlot);
		AddHandler(PointerPressedEvent, OnChipPressed, RoutingStrategies.Bubble, true);
		AddHandler(PointerMovedEvent, OnChipMoved, RoutingStrategies.Bubble, true);
		AddHandler(PointerReleasedEvent, OnChipReleased, RoutingStrategies.Bubble, true);
	}

	/**
	 * @brief Shows the dialog and returns the user's choice
	 * @param owner     Parent window
	 * @param hierarchy Hierarchy panel (node tree)
	 * @param signal    Signal to connect
	 * @return The connection, or null when canceled
	 */
	public static async Task<SignalConnectionResult?> ShowAsync(Window owner, HierarchyViewModel hierarchy, SignalItemViewModel signal) {
		using var vm = new SignalConnectionDialogViewModel(hierarchy, signal);
		var window = new SignalConnectionWindow { DataContext = vm };
		return await window.ShowDialog<SignalConnectionResult?>(owner);
	}

	private SignalConnectionDialogViewModel? Vm => DataContext as SignalConnectionDialogViewModel;

	/**
	 * @brief Cancel button
	 * @param sender Unused
	 * @param e      Unused
	 */
	private void OnCancel(object? sender, RoutedEventArgs e) => Close(null);

	/**
	 * @brief Connect button: closes with the result if everything is bound
	 * @param sender Unused
	 * @param e      Unused
	 */
	private void OnAccept(object? sender, RoutedEventArgs e) {
		if (Vm is { CanAccept: true, SelectedNode: { } node, SelectedFunction: { } function } vm)
			Close(new SignalConnectionResult(node.Uid, function, vm.CreateBindings()));
	}

	/**
	 * @brief Remembers a left press on a chip
	 * @param sender Unused
	 * @param e      Press event
	 */
	private void OnChipPressed(object? sender, PointerPressedEventArgs e) {
		if (e.Source is not Visual source || FindChip(source) is not { } chip ||
		    !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
		m_pressedChip = chip;
		m_pressArgs = e;
		m_pressPoint = e.GetPosition(this);
	}

	/**
	 * @brief Starts the drag once the pointer has moved 4 px (16 squared) from the press
	 * @param sender Unused
	 * @param e      Move event
	 */
	private async void OnChipMoved(object? sender, PointerEventArgs e) {
		if (m_pressedChip is null || m_pressArgs is null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
		var delta = e.GetPosition(this) - m_pressPoint;
		if (delta.X * delta.X + delta.Y * delta.Y < 16) return;

		var chip = m_pressedChip;
		var args = m_pressArgs;
		m_pressedChip = null;
		m_pressArgs = null;

		var data = new DataTransfer();
		data.Add(DataTransferItem.Create(s_argFormat, chip));
		await DragDrop.DoDragDropAsync(args, data, DragDropEffects.Copy);
	}

	/**
	 * @brief Forgets the press
	 * @param sender Unused
	 * @param e      Unused
	 */
	private void OnChipReleased(object? sender, PointerReleasedEventArgs e) {
		m_pressedChip = null;
		m_pressArgs = null;
	}

	/**
	 * @brief Checks whether a drag carries a chip that fits the slot under the pointer
	 * @param e         Drag event
	 * @param parameter Receives the slot, if any
	 * @param chip      Receives the chip, if any
	 * @return True if the drop would bind
	 */
	private bool Accepts(DragEventArgs e, out SignalParameterViewModel? parameter, out SignalArgChip? chip) {
		parameter = null;
		chip = e.DataTransfer.TryGetValue(s_argFormat);
		if (chip is null || Vm is not { } vm) return false;
		parameter = e.Source is Visual source ? FindParameter(source) : null;
		return parameter is not null && vm.CanBind(parameter, chip.Index);
	}

	/**
	 * @brief Walks up from @p source to a control tagged "arg-chip"
	 * @param source Hit visual
	 * @return Its chip, or null
	 */
	private static SignalArgChip? FindChip(Visual source) {
		for (Visual? current = source; current is not null; current = current.GetVisualParent()) {
			if (current is Control { Tag: "arg-chip", DataContext: SignalArgChip chip }) return chip;
		}
		return null;
	}

	/**
	 * @brief Walks up from @p source to a control tagged "param-slot"
	 * @param source Hit visual
	 * @return Its parameter, or null
	 */
	private static SignalParameterViewModel? FindParameter(Visual source) {
		for (Visual? current = source; current is not null; current = current.GetVisualParent()) {
			if (current is Control { Tag: "param-slot", DataContext: SignalParameterViewModel parameter }) return parameter;
		}
		return null;
	}

	/**
	 * @brief Shows a copy cursor over a slot that fits, a "no" cursor elsewhere
	 * @param sender Unused
	 * @param e      Drag event
	 */
	private void OnDragOverSlot(object? sender, DragEventArgs e) {
		e.DragEffects = Accepts(e, out _, out _) ? DragDropEffects.Copy : DragDropEffects.None;
		e.Handled = true;
	}

	/**
	 * @brief Binds the dropped chip to the slot
	 * @param sender Unused
	 * @param e      Drop event
	 */
	private void OnDropSlot(object? sender, DragEventArgs e) {
		if (Accepts(e, out var parameter, out var chip) && Vm is { } vm) vm.TryBind(parameter!, chip!.Index);
		e.Handled = true;
	}
}
