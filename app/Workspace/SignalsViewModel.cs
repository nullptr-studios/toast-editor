/**
 * @file SignalsViewModel.cs
 * @author Xein
 * @date 08 Sep 2026
 * @brief The Signals panel: the selected node's signals, grouped by class, with their connections
 * @ingroup editor_workspace
 */

using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dock.Model.Mvvm.Controls;
using editor.Engine;
using Proto.Events;

namespace editor.Workspace;

/**
 * @brief A collapsible card for one class in the node's inheritance chain (or "Lua") and its signals
 * @ingroup editor_workspace
 */
public partial class SignalCardViewModel : ObservableObject {
	[ObservableProperty] private bool m_expanded = true;

	public string TypeName { get; init; } = "";
	public IBrush Color { get; init; } = Brushes.Gray;
	public Bitmap? Icon { get; init; }
	public ObservableCollection<SignalItemViewModel> Signals { get; } = [];
}

/**
 * @brief One signal row with its + (add connection) and clear-all buttons and its connection list
 * @ingroup editor_workspace
 */
public partial class SignalItemViewModel : ObservableObject {
	private readonly SignalsViewModel m_owner;

	/**
	 * @brief Creates the row
	 * @param owner         Signals panel
	 * @param nodeUid       Node that emits the signal
	 * @param declaringType Qualified class that declares it, or "Lua"
	 * @param info          Name and argument types
	 */
	public SignalItemViewModel(SignalsViewModel owner, string nodeUid, string declaringType, Engine.SignalInfo info) {
		m_owner = owner;
		NodeUid = nodeUid;
		DeclaringType = declaringType;
		Name = info.Name;
		Arguments = info.Arguments;
	}

	public string NodeUid { get; }
	public string DeclaringType { get; }
	public string Name { get; }
	public string[] Arguments { get; }
	// doxygen misreads the interpolated string below as a second "Arguments" property, so Signature is
	// kept out of the docs: it's the `name(type, type)` text shown on the row
	public string Signature => $"{Name}({string.Join(", ", Arguments.Select(SignalTypes.Display))})";
	public ObservableCollection<SignalConnectionViewModel> Connections { get; } = [];

	[RelayCommand]
	private Task AddConnection() => m_owner.AddConnectionAsync(this);

	[RelayCommand]
	private void RemoveAllConnections() {
		Events.Send(new ClearEditorSignalConnections { SourceNode = NodeUid, DeclaringType = DeclaringType, Signal = Name });
	}
}

/**
 * @brief One connection line under a signal: `Target:function()`, colored by where it was made
 *
 * Blue = connected in C++, magenta = in Lua, green = in the editor. Only green ones can be deleted here.
 * @ingroup editor_workspace
 */
public partial class SignalConnectionViewModel : ObservableObject {
	private readonly SignalItemViewModel m_signal;

	/**
	 * @brief Wraps an engine connection record
	 * @param signal     Owning signal
	 * @param connection Engine data
	 * @param isLast     True for the last line, which draws the tree connector's end
	 */
	public SignalConnectionViewModel(SignalItemViewModel signal, SignalConnection connection, bool isLast) {
		m_signal = signal;
		TargetUid = connection.TargetUid;
		TargetName = connection.TargetName;
		TargetType = connection.TargetType;
		Function = connection.Function;
		Source = connection.Source;
		Color = SignalsViewModel.SourceBrush(connection.Source);
		IsLast = isLast;
	}

	public string TargetUid { get; }
	public string TargetName { get; }
	public string TargetType { get; }
	public string Function { get; }
	public SignalConnectionSource Source { get; }
	public IBrush Color { get; }
	public bool IsLast { get; }
	public bool CanDelete => Source == SignalConnectionSource.Editor;
	public string Label => $"{TargetName}:{Function}()";
	public string Detail => $"{TargetName} ({TargetUid})";

	[RelayCommand(CanExecute = nameof(CanDelete))]
	private void Delete() {
		Events.Send(new RemoveSignalConnection {
			SourceNode = m_signal.NodeUid, DeclaringType = m_signal.DeclaringType, Signal = m_signal.Name,
			TargetNode = TargetUid, Function = Function
		});
	}
}

/**
 * @brief The Signals tool panel
 *
 * Follows the hierarchy selection. The C++ signals come from the reflection database, one card per class
 * from the node's own type up to `Node`; Lua signals and every connection come from the engine's
 * SignalState reply. The + on a signal opens SignalConnectionWindow and sends AddSignalConnection.
 * @mainthread
 * @ingroup editor_workspace
 */
public partial class SignalsViewModel : Tool, IDisposable {
	private readonly Listener m_listener = new();
	private string? m_nodeUid;

	[ObservableProperty] private bool m_hasSelection;
	[ObservableProperty] private bool m_hasSignals;
	[ObservableProperty] private string m_emptyMessage = "Select a node to see its signals";

	public SignalsViewModel() {
		HierarchyViewModel.SelectionChanged += OnSelectionChanged;
		m_listener.SubscribeOnUiThread<SignalState>(ApplyState);
	}

	public ObservableCollection<SignalCardViewModel> Cards { get; } = [];

	public void Dispose() {
		HierarchyViewModel.SelectionChanged -= OnSelectionChanged;
		m_listener.Dispose();
		GC.SuppressFinalize(this);
	}

	public void Refresh() {
		if (!string.IsNullOrEmpty(m_nodeUid)) Events.Send(new RequestSignalState { Node = m_nodeUid });
	}

	/**
	 * @brief Selection callback; may come from any thread, so it posts to the UI thread
	 * @param node New selection
	 */
	private void OnSelectionChanged(HierarchyElement? node) => Dispatcher.UIThread.Post(() => Select(node));

	/**
	 * @brief Builds the C++ cards for a node by walking its reflected class chain, then requests the state
	 * @param node Selected node, or null
	 */
	private void Select(HierarchyElement? node) {
		m_nodeUid = node?.Uid;
		Cards.Clear();
		HasSelection = node is not null;
		HasSignals = false;
		EmptyMessage = node is null ? "Select a node to see its signals" : "This node has no signals";
		if (node is null || ReflectionDatabase.Nodes is null) return;
		var type = Bare(node.Type);
		while (ReflectionDatabase.Nodes.TryGetValue(type, out var info)) {
			if (info.Signals.Length > 0) {
				var card = new SignalCardViewModel {
					TypeName = info.Name, Color = ResourceBrush(ReflectionDatabase.ResolveColor(info.Name)),
					Icon = LoadIcon(ReflectionDatabase.ResolveIcon(info.Name))
				};
				var declaringType = ReflectionDatabase.QualifiedName(info);
				foreach (var signal in info.Signals)
					card.Signals.Add(new SignalItemViewModel(this, node.Uid, declaringType, signal));
				Cards.Add(card);
			}
			if (info.Parent is null) break;
			type = Bare(info.Parent.Name);
		}
		HasSignals = Cards.Count > 0;
		Refresh();
	}

	/**
	 * @brief Adds Lua signals and refreshes every connection list from the engine's reply
	 * @param state Engine reply; ignored if it's for another node
	 */
	private void ApplyState(SignalState state) {
		if (state.Node != m_nodeUid) return;
		// Lua signals aren't in the reflection database: create the Lua card on first sight and add any
		// signal it doesn't have yet (the script may have gained signals since the last reply)
		foreach (var entry in state.Signals.Where(entry => entry.DeclaringType == "Lua")) {
			var card = Cards.FirstOrDefault(item => item.TypeName == "Lua");
			if (card is null) {
				card = new SignalCardViewModel { TypeName = "Lua", Color = ResourceBrush("Magenta"), Icon = LoadIcon("Circle") };
				Cards.Insert(0, card);
			}
			if (!card.Signals.Any(item => item.Name == entry.Signal))
				card.Signals.Add(new SignalItemViewModel(this, state.Node, "Lua", new Engine.SignalInfo(entry.Signal, $"Signal{entry.Arguments.Count}", entry.Arguments.ToArray(), default)));
		}
		// connections are replaced wholesale; entries for signals we don't show are skipped
		foreach (var signal in Cards.SelectMany(card => card.Signals)) signal.Connections.Clear();
		foreach (var entry in state.Signals) {
			var signal = Cards.SelectMany(card => card.Signals)
				.FirstOrDefault(item => item.DeclaringType == entry.DeclaringType && item.Name == entry.Signal);
			if (signal is null) continue;
			for (var i = 0; i < entry.Connections.Count; ++i)
				signal.Connections.Add(new SignalConnectionViewModel(signal, entry.Connections[i], i == entry.Connections.Count - 1));
		}
	}

	/**
	 * @brief Opens the connection dialog and sends AddSignalConnection for the result
	 * @param signal Signal to connect
	 * @return Completes when the dialog closes
	 */
	internal async Task AddConnectionAsync(SignalItemViewModel signal) {
		if (App.MainWindow is not { } owner || HierarchyViewModel.Current is not { } hierarchy) return;
		var result = await SignalConnectionWindow.ShowAsync(owner, hierarchy, signal);
		if (result is null) return;
		var add = new AddSignalConnection {
			SourceNode = signal.NodeUid, DeclaringType = signal.DeclaringType, Signal = signal.Name,
			TargetNode = result.TargetUid, Function = result.Function.Name, ForwardsArgs = result.Function.ForwardsArgs
		};
		add.Bindings.AddRange(result.Bindings);
		Events.Send(add);
	}

	/**
	 * @brief Color for a connection source: Lua magenta, editor green, C++ blue
	 * @param source Source
	 * @return Theme brush
	 */
	internal static IBrush SourceBrush(SignalConnectionSource source) {
		var key = source switch {
			SignalConnectionSource.Lua => "Magenta", SignalConnectionSource.Editor => "Green", _ => "Blue"
		};
		return ResourceBrush(key);
	}

	/**
	 * @brief Theme brush lookup, gray if missing
	 * @param key Resource key
	 * @return The brush
	 */
	private static IBrush ResourceBrush(string key) {
		return Application.Current?.TryGetResource(key, null, out var value) == true && value is IBrush brush
			? brush
			: Brushes.Gray;
	}

	/**
	 * @brief Loads `Resources/node_icons/1x/<name>.png`
	 * @param name Icon name
	 * @return Bitmap, or null if missing
	 */
	private static Bitmap? LoadIcon(string name) {
		try { return new Bitmap(AssetLoader.Open(new Uri($"avares://editor/Resources/node_icons/1x/{name}.png"))); }
		catch { return null; }
	}

	/**
	 * @brief Strips the namespace
	 * @param type Qualified type
	 * @return Bare name
	 */
	private static string Bare(string type) {
		var index = type.LastIndexOf(':');
		return index < 0 ? type : type[(index + 1)..];
	}
}
