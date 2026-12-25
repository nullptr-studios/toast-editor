/**
 * @file InspectorViewModel.cs
 * @author Xein
 * @date 09 Jun 2026
 * @brief Inspector panel view model: builds class cards for the selected node and sends field edits to the engine
 * @ingroup editor_workspace
 */

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dock.Model.Mvvm.Controls;
using editor.Components.Elements;
using editor.Engine;
using Proto.Events;

namespace editor.Workspace;

// InspectorSection(Title, ColorKey, Icon, Fields) is one card of a custom inspector layout; Fields are
// field names or "group:<name>" entries. InspectorProfile(SectionsFor, FirstScriptOnly) lets an extension
// replace the class cards for some node types with its own sections, and show only the first script.
// Doxygen's C# parser can't read positional records, so both are kept out of the docs.
public sealed record InspectorSection(string Title, string ColorKey, string Icon, IReadOnlyList<string> Fields);

public sealed record InspectorProfile(Func<string, IReadOnlyList<InspectorSection>?> SectionsFor, bool FirstScriptOnly);

/**
 * @brief The Inspector panel: shows and edits the selected node's reflected fields and script variables
 *
 * Layout from top to bottom: a header (type icon, name, enabled checkbox; double-click the name to
 * rename), a filter box, warnings/errors from the node, one card per Lua script attached, then one
 * card per class in the node's inheritance chain, most derived first (e.g. DirectionalLight, Light,
 * Node3D, Node). Cards hold fields, colored groups, subgroups and buttons for methods tagged
 * `Button`. Fold state of every card and group is remembered per node (InspectorState).
 *
 * With several nodes selected only the classes they all share are shown, and script cards are hidden.
 * Nodes inside a prefab instance show read-only.
 *
 * Data flow: the engine streams InspectorContent and InspectorLuaContent for the focused node about 12
 * times a second; a field edited in the last 250 ms isn't overwritten. Edits go out as NodeChangeParam
 * or NodeChangeLuaParam right away, wrapped in a history transaction that commits after 450 ms
 * without typing (or when the field or selection changes), so a drag on a number becomes one undo step.
 * Right-click on a field, group or card offers Copy/Paste through InspectorClipboard; pastes are one
 * undo step each.
 * @mainthread
 * @see InspectorModels.cs, InspectorClipboard.cs, InspectorState
 * @ingroup editor_workspace
 */
public partial class InspectorViewModel : Tool, IDisposable, IInspectorClipboardHost {
	private static readonly string[] Palette =
		["Red", "Green", "Blue", "Magenta", "Orange", "Yellow", "Cyan", "Beige"];

	private static readonly HashSet<string> s_reservedNames = ["root", "world", "global"];
	private readonly DispatcherTimer m_editCommitTimer = new() { Interval = TimeSpan.FromMilliseconds(450) };

	private readonly Dictionary<string, FieldVM> m_fieldByParam = new();

	// ReSharper disable once PrivateFieldCanBeConvertedToLocalVariable
	private readonly Listener m_listener;
	private readonly List<ClassCardVM> m_luaCards = [];
	private uint m_builtLuaVersion;
	private string? m_builtType;
	private string? m_builtUid;
	private string? m_editField;
	private bool m_isPasteBatch;
	private ulong m_editTransaction;
	private ulong m_editWorkspaceHandle;
	[ObservableProperty] private bool m_enabled = true;
	[ObservableProperty] private bool m_isReadOnly;

	[ObservableProperty] private string m_filterText = "";
	[ObservableProperty] private bool m_hasMessages;
	[ObservableProperty] private bool m_hasSelection;
	[ObservableProperty] private string m_iconColorKey = "TextMuted";

	[ObservableProperty] private bool m_isEditingName;
	[ObservableProperty] private Bitmap? m_largeIcon;

	[ObservableProperty] private string m_name = "";
	[ObservableProperty] private string m_nameDraft = "";
	private ulong m_nextEditTransaction = 1;
	private InspectorState? m_state;
	private bool m_suppressEnabled;
	[ObservableProperty] private string m_typeDisplay = "";
	private string? m_uid;
	private readonly HierarchyViewModel? m_follow;
	private IReadOnlyList<InspectorSection>? m_sections;
	private HierarchyElement? m_selected;

	public InspectorViewModel() : this(null) { }

	/**
	 * @brief Creates an Inspector; in the designer it fills itself with a sample DirectionalLight
	 * @param follow Hierarchy to follow, or null for the docked one
	 */
	public InspectorViewModel(HierarchyViewModel? follow) {
		m_follow = follow;
		if (Design.IsDesignMode) {
			m_listener = null!;
			try {
				const string fallbackJson = @"[
  {
    ""attributes"": {
      ""Icon"": [
        ""DirectionalLight""
      ]
    },
    ""functions"": {},
    ""tick_functions"": {},
    ""methods"": [],
    ""signals"": [],
    ""global_fields"": [],
    ""groups"": [],
    ""name"": ""DirectionalLight"",
    ""namespace"": ""toast"",
    ""parent"": {
      ""name"": ""Light"",
      ""namespace"": null
    },
    ""source_file"": ""toast/world/directional_light.hpp""
  },
  {
    ""attributes"": {
      ""Hidden"": [],
      ""Icon"": [
        ""PointLight""
      ]
    },
    ""functions"": {},
    ""tick_functions"": {},
    ""methods"": [],
    ""signals"": [],
    ""global_fields"": [],
    ""groups"": [],
    ""name"": ""Light"",
    ""namespace"": ""toast"",
    ""parent"": {
      ""name"": ""Node3D"",
      ""namespace"": null
    },
    ""source_file"": ""toast/world/light.hpp""
  },
  {
    ""attributes"": {
      ""Color"": [
        ""Red""
      ],
      ""Icon"": [
        ""BoxMesh""
      ]
    },
    ""functions"": {},
    ""tick_functions"": {},
    ""methods"": [],
    ""signals"": [],
    ""global_fields"": [
      {
        ""attributes"": {
          ""Unit"": [
            ""m""
          ]
        },
        ""default"": null,
        ""field_type"": ""vec3_t"",
        ""is_array"": false,
        ""name"": ""m_position"",
        ""typename"": ""glm::vec3""
      },
      {
        ""attributes"": {
          ""Unit"": [
            ""°""
          ]
        },
        ""default"": null,
        ""field_type"": ""quaternion_t"",
        ""is_array"": false,
        ""name"": ""m_rotation"",
        ""typename"": ""glm::quat""
      },
      {
        ""attributes"": {},
        ""default"": null,
        ""field_type"": ""vec3_t"",
        ""is_array"": false,
        ""name"": ""m_scale"",
        ""typename"": ""glm::vec3""
      }
    ],
    ""groups"": [],
    ""name"": ""Node3D"",
    ""namespace"": ""toast"",
    ""parent"": {
      ""name"": ""Node"",
      ""namespace"": null
    },
    ""source_file"": ""toast/world/node_3d.hpp""
  },
  {
    ""attributes"": {
      ""Icon"": [
        ""Circle""
      ]
    },
    ""functions"": {},
    ""tick_functions"": {},
    ""methods"": [],
    ""signals"": [],
    ""global_fields"": [
      {
        ""attributes"": {
          ""Hidden"": []
        },
        ""default"": null,
        ""field_type"": ""uid_t"",
        ""is_array"": false,
        ""name"": ""m_uid"",
        ""typename"": ""UID""
      },
      {
        ""attributes"": {
          ""Hidden"": []
        },
        ""default"": null,
        ""field_type"": ""string_t"",
        ""is_array"": false,
        ""name"": ""m_name"",
        ""typename"": ""std::string""
      },
      {
        ""attributes"": {
          ""Hidden"": []
        },
        ""default"": ""false"",
        ""field_type"": ""bool_t"",
        ""is_array"": false,
        ""name"": ""m_local_enabled"",
        ""typename"": ""bool""
      },
      {
        ""attributes"": {
          ""InspectorNoModify"": [],
          ""Name"": [
            ""Parent""
          ]
        },
        ""default"": null,
        ""field_type"": ""uid_t"",
        ""is_array"": false,
        ""name"": ""m_parent"",
        ""typename"": ""Box<Node>""
      },
      {
        ""attributes"": {
          ""InspectorNoModify"": [],
          ""Name"": [
            ""Prefab""
          ]
        },
        ""default"": null,
        ""field_type"": ""uid_t"",
        ""is_array"": false,
        ""name"": ""m_source_prefab"",
        ""typename"": ""assets::Handle<assets::Prefab>""
      }
    ],
    ""groups"": [],
    ""name"": ""Node"",
    ""namespace"": ""toast"",
    ""parent"": null,
    ""source_file"": ""toast/world/node.hpp""
  }
]";
				var engine = JsonSerializer.Deserialize<NodeInfo[]>(fallbackJson);
				if (engine != null) ReflectionDatabase.Nodes = engine.ToDictionary(n => n.Name);
			} catch {
			}

			m_uid = "preview";
			Name = "Neptune Sun";
			TypeDisplay = "renderer::DirectionalLight";
			IconColorKey = ReflectionDatabase.Nodes != null ? ReflectionDatabase.ResolveColor(TypeDisplay) : "TextMuted";
			var iconName = ReflectionDatabase.ResolveIcon(TypeDisplay);
			try {
				LargeIcon = new Bitmap(
					AssetLoader.Open(new Uri($"avares://editor/Resources/node_icons/2x/{iconName}.png")));
			} catch (Exception ex) {
				Log.Warn($"Failed to load icon for {TypeDisplay} ({iconName}): {ex.Message}");
				LargeIcon = new Bitmap(AssetLoader.Open(new Uri("avares://editor/Resources/node_icons/2x/Circle.png")));
			}

			SetEnabledSuppressed(true);
			IsEditingName = false;
			HasSelection = true;

			Rebuild(m_uid, TypeDisplay, InspectorState.CreateTransient());

			if (m_fieldByParam.TryGetValue("m_position", out var posField)) posField.ApplyEngineString("1.5 2.0 -3.5");
			if (m_fieldByParam.TryGetValue("m_rotation", out var rotField)) rotField.ApplyEngineString("0 45 90");
			if (m_fieldByParam.TryGetValue("m_scale", out var scaleField)) scaleField.ApplyEngineString("1 1 1");
			if (m_fieldByParam.TryGetValue("m_parent", out var parentField)) parentField.ApplyEngineString("1001");
			UpdateMessages([
				new InspectorMessage { Message = "This node uses a fallback shadow map.", Error = false },
				new InspectorMessage { Message = "A light texture could not be loaded.", Error = true }
			]);
			return;
		}

		m_listener = new Listener();
		m_editCommitTimer.Tick += (_, _) => CommitFieldEdit();

		// engine streams the focused node's values at ~12fps; ignore frames for a different node
		// field values, name, enabled flag and messages for the focused node
		m_listener.Subscribe<InspectorContent>(e => Dispatcher.UIThread.Post(() => {
			if (!HasSelection || e.Uid != m_builtUid) return;

			if (!IsEditingName) Name = e.Name;
			SetEnabledSuppressed(e.Enabled);

			foreach (var p in e.Parameters) {
				if (!m_fieldByParam.TryGetValue(p.Name, out var vm)) continue;
				vm.ApplyEngineOptions(p.Options);
				// don't clobber a value the user is actively editing
				if ((DateTime.UtcNow - vm.LastEdit).TotalMilliseconds < 250) continue;
				vm.ApplyEngineString(p.Value);
			}

			UpdateMessages(e.Messages);
		}));

		// exported script variables stream beside the reflected fields
		// script variables; a new schema version or script count rebuilds the script cards
		m_listener.Subscribe<InspectorLuaContent>(e => Dispatcher.UIThread.Post(() => {
			if (!HasSelection || e.Uid != m_builtUid) return;

			var shownScripts = m_sections is not null && Profile?.FirstScriptOnly == true ? Math.Min(e.Scripts.Count, 1) : e.Scripts.Count;
			if (e.SchemaVersion != m_builtLuaVersion || shownScripts != m_luaCards.Count) {
				RebuildLuaCards(e);
				return;
			}

			foreach (var f in e.Scripts.SelectMany(AllFields)) {
				if (!m_fieldByParam.TryGetValue(f.Path, out var vm)) continue;
				if ((DateTime.UtcNow - vm.LastEdit).TotalMilliseconds < 250) continue;
				vm.ApplyEngineString(f.Value);
			}
		}));

		ExtensionEvents.Changed += OnExtensionsReloaded;
		if (m_follow is not null) {
			m_follow.SelectedChanged += OnSelectionChanged;
			m_follow.SelectionSetChanged += OnMultiSelectionChanged;
			if (m_follow.SelectedNode is { } followed) OnSelectionChanged(followed);
		} else {
			HierarchyViewModel.SelectionChanged += OnSelectionChanged;
			HierarchyViewModel.MultiSelectionChanged += OnMultiSelectionChanged;
			if (HierarchyViewModel.Current?.SelectedNode is { } sel) OnSelectionChanged(sel);
		}
	}

	public InspectorProfile? Profile { get; init; }

	public bool ShowHeader => HasSelection && Profile is null;

	/**
	 * @brief Updates ShowHeader
	 * @param value New state
	 */
	partial void OnHasSelectionChanged(bool value) {
		OnPropertyChanged(nameof(ShowHeader));
	}

	public ObservableCollection<ClassCardVM> Cards { get; } = [];
	public ObservableCollection<InspectorMessage> Messages { get; } = [];

	public void Dispose() {
		CommitFieldEdit();
		ExtensionEvents.Changed -= OnExtensionsReloaded;
		if (m_follow is not null) {
			m_follow.SelectedChanged -= OnSelectionChanged;
			m_follow.SelectionSetChanged -= OnMultiSelectionChanged;
		} else {
			HierarchyViewModel.SelectionChanged -= OnSelectionChanged;
			HierarchyViewModel.MultiSelectionChanged -= OnMultiSelectionChanged;
		}
		if (!Design.IsDesignMode) m_listener.Dispose();
		GC.SuppressFinalize(this);
	}

	/**
	 * @brief Re-filters the cards
	 * @param value New filter
	 */
	partial void OnFilterTextChanged(string value) {
		ApplyFilter();
	}

	/**
	 * @brief Header checkbox: sends NodeEnabled
	 * @param value New state
	 */
	partial void OnEnabledChanged(bool value) {
		if (m_suppressEnabled || m_uid is null || IsReadOnly) return;
		Events.Send(new NodeEnabled { Node = m_uid, Enabled = value });
	}

	/**
	 * @brief Sets the checkbox without sending an event
	 * @param value Engine value
	 */
	private void SetEnabledSuppressed(bool value) {
		m_suppressEnabled = true;
		Enabled = value;
		m_suppressEnabled = false;
	}

	/**
	 * @brief Replaces the message list if it changed
	 * @param messages Messages from the engine
	 */
	private void UpdateMessages(IEnumerable<InspectorMessage> messages) {
		var next = messages.ToArray();
		if (Messages.Count == next.Length && Messages.Zip(next)
		    .All(pair => pair.First.Error == pair.Second.Error && pair.First.Message == pair.Second.Message))
			return;

		Messages.Clear();
		foreach (var message in next)
			Messages.Add(new InspectorMessage { Error = message.Error, Message = message.Message });
		HasMessages = Messages.Count > 0;
	}

	/**
	 * @brief Shows a new node (or nothing), rebuilding cards only when the node or its type changed
	 * @param node Selected row, or null
	 */
	private void OnSelectionChanged(HierarchyElement? node) {
		CommitFieldEdit();
		Dispatcher.UIThread.Post(() => {
			UpdateMessages([]);
			if (node is null) {
				HasSelection = false;
				Cards.Clear();
				m_fieldByParam.Clear();
				m_luaCards.Clear();
				m_builtLuaVersion = 0;
				m_builtUid = null;
				m_builtType = null;
				m_uid = null;
				m_selected = null;
				IsReadOnly = false;
				return;
			}

			m_uid = node.Uid;
			m_selected = node;
			IsReadOnly = node.IsInsidePrefab;
			Name = node.Name;
			TypeDisplay = node.Type;
			IconColorKey = ReflectionDatabase.ResolveColor(node.Type);
			var iconName = ReflectionDatabase.ResolveIcon(node.Type);
			try {
				LargeIcon = new Bitmap(
					AssetLoader.Open(new Uri($"avares://editor/Resources/node_icons/2x/{iconName}.png")));
			} catch (Exception ex) {
				Log.Warn($"Failed to load icon for {node.Type} ({iconName}): {ex.Message}");
				LargeIcon = new Bitmap(AssetLoader.Open(new Uri("avares://editor/Resources/node_icons/2x/Circle.png")));
			}

			SetEnabledSuppressed(node.Enabled);
			IsEditingName = false;
			HasSelection = true;

			// only rebuild the card structure when the node or its type actually changes
			if (node.Uid != m_builtUid || node.Type != m_builtType) Rebuild(node);
		});
	}

	private HierarchyViewModel? SelectionSource => m_follow ?? HierarchyViewModel.Current;
	private bool IsMultiSelection => SelectionSource is { SelectionCount: > 1 };

	private void OnExtensionsReloaded() {
		if (m_selected is { } node && HasSelection) Rebuild(node);
	}

	private void OnMultiSelectionChanged() {
		Dispatcher.UIThread.Post(() => {
			if (m_selected is { } node && HasSelection) Rebuild(node);
		});
	}

	private void ShowCommonClassesOnly() {
		if (SelectionSource is not { SelectionCount: > 1 } source) return;
		HashSet<string>? common = null;
		foreach (var type in source.SelectionTypes()) {
			var chain = new HashSet<string>();
			var current = Bare(type);
			while (ReflectionDatabase.Nodes!.TryGetValue(current, out var info)) {
				chain.Add(info.Name);
				if (info.Parent is null) break;
				current = Bare(info.Parent.Name);
			}

			if (common is null) common = chain;
			else common.IntersectWith(chain);
		}

		if (common is null) return;
		for (var i = Cards.Count - 1; i >= 0; i--)
			if (!Cards[i].IsPlain && !common.Contains(Cards[i].TypeName))
				Cards.RemoveAt(i);
	}

	/**
	 * @brief Rebuilds the cards for a node with its saved fold state
	 * @param node Node row
	 */
	private void Rebuild(HierarchyElement node) {
		Rebuild(node.Uid, node.Type, InspectorState.Load(node.Uid));
	}

	/**
	 * @brief Rebuilds every card for a node
	 * @param uid   Node uid
	 * @param type  Node type
	 * @param state Fold state to use
	 */
	private void Rebuild(string uid, string type, InspectorState state) {
		Cards.Clear();
		m_fieldByParam.Clear();
		m_luaCards.Clear();
		m_builtLuaVersion = 0;
		if (ReflectionDatabase.Nodes is null) return;

		m_state = state;
		var colorCounter = 0;
		m_sections = Profile?.SectionsFor(Bare(type));

		if (m_sections is not null) {
			BuildProfiledCards(Bare(type), m_sections);
			m_builtUid = uid;
			m_builtType = type;
			ApplyFilter();
			return;
		}


		// walk the inheritance chain most-derived -> base
		var current = Bare(type);
		while (ReflectionDatabase.Nodes.TryGetValue(current, out var info)) {
			Cards.Add(BuildCard(info, ref colorCounter, HiddenGroups(Bare(type), info.Name)));
			if (info.Parent is null) break;
			current = Bare(info.Parent.Name);
		}

		ShowCommonClassesOnly();
		m_builtUid = uid;
		m_builtType = type;
		ApplyFilter();
	}

	/**
	 * @brief Builds a profile's cards: collects every field and group up the chain, then fills each section
	 * @param type     Bare type name
	 * @param sections Profile sections
	 */
	private void BuildProfiledCards(string type, IReadOnlyList<InspectorSection> sections) {
		var fields = new Dictionary<string, FieldInfo>();
		var groups = new Dictionary<string, List<FieldInfo>>();
		var current = type;
		while (ReflectionDatabase.Nodes!.TryGetValue(current, out var info)) {
			foreach (var field in info.GlobalFields) fields.TryAdd(field.Name, field);
			foreach (var group in info.Groups) {
				var all = group.Fields.Concat(group.Subgroups.SelectMany(s => s.Fields)).ToList();
				foreach (var field in all) fields.TryAdd(field.Name, field);
				if (!groups.ContainsKey(group.Name)) groups[group.Name] = all;
			}
			if (info.Parent is null) break;
			current = Bare(info.Parent.Name);
		}

		foreach (var section in sections) {
			var card = new ClassCardVM(section.Title, section.ColorKey, section.Icon, $"profile:{type}/{section.Title}", m_state!, this) { IsPlain = true };
			foreach (var name in section.Fields) {
				if (name.StartsWith("group:", StringComparison.Ordinal)) {
					if (groups.TryGetValue(name[6..], out var members))
						foreach (var member in members) AddField(card.Fields, member);
				} else if (fields.TryGetValue(name, out var field)) {
					AddField(card.Fields, field);
				}
			}
			if (card.Fields.Count > 0) Cards.Add(card);
		}
	}

	private static readonly string[] s_noGroups = [];
	private static readonly string[] s_ambientLightHidden = ["Optimization", "Area"];

	// ambient light has no position, shadow or shape, so Light's shadow/cull and area groups mean nothing there
	/**
	 * @brief Groups to hide on a card
	 * @param type      Node's bare type
	 * @param cardClass Class the card is for
	 * @return Group names
	 */
	private static string[] HiddenGroups(string type, string cardClass) =>
		type == "AmbientLight" && cardClass == "Light" ? s_ambientLightHidden : s_noGroups;

	/**
	 * @brief Builds one class card: top-level fields, groups with subgroups, and buttons for `Button` methods
	 *
	 * Only void methods without parameters get a button. A method with `EditorAction` runs an editor
	 * action (EditorActions) instead of calling the engine.
	 * @param info          Class info
	 * @param colorCounter  Group color index, advanced per group
	 * @param hiddenGroups  Groups to skip
	 * @return The card
	 */
	private ClassCardVM BuildCard(NodeInfo info, ref int colorCounter, string[] hiddenGroups) {
		// class cards show the bare type name; the namespaced form lives in the header label only
		var typeName = info.Name;
		var card = new ClassCardVM(typeName, ReflectionDatabase.ResolveColor(typeName),
			ReflectionDatabase.ResolveIcon(typeName), $"class:{typeName}", m_state!, this);

		foreach (var f in info.GlobalFields) AddField(card.Fields, f);

		foreach (var g in info.Groups) {
			if (hiddenGroups.Contains(g.Name)) continue;
			var colorKey = Palette[colorCounter++ % Palette.Length];
			var group = new GroupVM(g.Name, colorKey, $"group:{typeName}/{g.Name}", m_state!, this);
			foreach (var f in g.Fields) AddField(group.Fields, f);

			foreach (var sg in g.Subgroups) {
				var sub = new SubgroupVM(sg.Name, $"sub:{typeName}/{g.Name}/{sg.Name}", m_state!, this);
				foreach (var f in sg.Fields) AddField(sub.Fields, f);
				group.Subgroups.Add(sub);
			}

			card.Groups.Add(group);
		}

		foreach (var method in info.Methods) {
			if (!ReflectionDatabase.HasAttr(method.Attributes, "Button") ||
			    method.ReturnType.Trim() != "void" || method.Parameters.Length != 0)
				continue;
			var customLabel = ReflectionDatabase.GetAttr(method.Attributes, "Button");
			var label = string.IsNullOrWhiteSpace(customLabel)
				? InspectorFormat.MethodDisplayName(method.Name)
				: customLabel;
			// EditorAction buttons run in the editor instead of calling the engine
			var action = ReflectionDatabase.GetAttr(method.Attributes, "EditorAction");
			card.Buttons.Add(string.IsNullOrWhiteSpace(action)
				? new ButtonVM(label, method.Name, OnButtonInvoked)
				: new ButtonVM(label, action, OnEditorActionInvoked));
		}

		return card;
	}

	/**
	 * @brief Adds a field unless `Hidden`; layer masks get linked to their excluded-mask partner
	 * @param target List to add to
	 * @param info   Field info
	 */
	private void AddField(ObservableCollection<FieldVM> target, FieldInfo info) {
		if (ReflectionDatabase.HasAttr(info.Attributes, "Hidden")) return;
		var vm = new FieldVM(info);
		vm.AttachClipboardHost(this);
		vm.NodeUid = IsReadOnly ? "" : m_uid ?? ""; // inside a prefab instance nothing is editable
		vm.Edited += OnFieldEdited;
		m_fieldByParam[vm.ParameterName] = vm;

		if (vm.IsLayers) {
			LinkLayerFields(vm);
			if (vm.IsLayersPartner) return; // the excluded mask receives engine values
			var rowsKey = $"layers:{info.Name}";
			vm.LayerRows = m_state!.GetInt(rowsKey, vm.LayerRows);
			vm.PropertyChanged += (_, e) => {
				if (e.PropertyName == nameof(FieldVM.LayerRows)) m_state?.SetInt(rowsKey, vm.LayerRows);
			};
			vm.LayersEdited += OnLayersEdited;
		}

		target.Add(vm);
	}

	/**
	 * @brief Pairs an included-layers field with its excluded-layers partner
	 * @param field New layers field
	 */
	private void LinkLayerFields(FieldVM field) {
		foreach (var candidate in m_fieldByParam.Values) {
			if (!candidate.IsLayers || ReferenceEquals(candidate, field)) continue;
			if (field.IsLayersPartner && candidate.LayersPartnerName == field.ParameterName) candidate.LayersPartner = field;
			else if (candidate.IsLayersPartner && field.LayersPartnerName == candidate.ParameterName) field.LayersPartner = candidate;
		}
	}

	/**
	 * @brief Writes both masks of a layer field as one undo step
	 * @param field Included-mask field
	 * @param masks New masks
	 */
	private void OnLayersEdited(FieldVM field, LayerMasks masks) {
		var edits = new List<(FieldVM, string)> { (field, unchecked((int)masks.Included).ToString(CultureInfo.InvariantCulture)) };
		if (field.LayersPartner is { } partner)
			edits.Add((partner, unchecked((int)masks.Excluded).ToString(CultureInfo.InvariantCulture)));
		ApplyPasteBatch(edits, $"{field.DisplayName} changed");
	}

	/**
	 * @brief Sends an edited value to the engine inside an edit transaction
	 * @param field Field
	 * @param value Engine string
	 */
	private void OnFieldEdited(FieldVM field, string value) {
		if (m_uid is null || IsReadOnly) return;
		if (!m_isPasteBatch) BeginFieldEdit(field);
		if (field.IsLua)
			Events.Send(new NodeChangeLuaParam { Node = m_uid, Path = field.ParameterName, Value = value });
		else
			Events.Send(new NodeChangeParam { Node = m_uid, Parameter = field.ParameterName, Value = value });
	}

	/**
	 * @brief Opens (or keeps open) the history transaction for a field edit and restarts the 450 ms commit timer
	 *
	 * Editing a different field or tab commits the previous transaction first.
	 * @param field Field being edited
	 */
	private void BeginFieldEdit(FieldVM field) {
		var handle = HierarchyViewModel.Current?.ActiveWorkspaceHandle ?? 0;
		if (handle == 0 || m_uid is null) return;
		if (m_editTransaction != 0 &&
		    (m_editWorkspaceHandle != handle || m_editField != field.ParameterName)) CommitFieldEdit();
		if (m_editTransaction == 0) {
			m_editTransaction = m_nextEditTransaction++;
			m_editWorkspaceHandle = handle;
			m_editField = field.ParameterName;
			HierarchyViewModel.Current?.ActiveWorkspace?.History.SetTransactionOpen(true);
		}

		Events.Send(new WorkspaceHistoryTransaction {
			WorkspaceHandle = handle,
			Transaction = m_editTransaction,
			Phase = WorkspaceHistoryTransaction.Types.Phase.Begin,
			Operation = HistoryOperation.HistoryChangeValue,
			Node = m_uid,
			Subject = $"{field.ParameterName} changed"
		});
		m_editCommitTimer.Stop();
		m_editCommitTimer.Start();
	}

	private void CommitFieldEdit() {
		m_editCommitTimer.Stop();
		if (m_editTransaction == 0) return;
		Events.Send(new WorkspaceHistoryTransaction {
			WorkspaceHandle = m_editWorkspaceHandle,
			Transaction = m_editTransaction,
			Phase = WorkspaceHistoryTransaction.Types.Phase.Commit
		});
		HierarchyViewModel.Current?.ActiveWorkspace?.History.SetTransactionOpen(false);
		m_editTransaction = 0;
		m_editWorkspaceHandle = 0;
		m_editField = null;
	}

	/**
	 * @brief Card button: calls the method on the node
	 * @param function Method name
	 */
	private void OnButtonInvoked(string function) {
		if (m_uid is not null && !IsReadOnly) Events.Send(new NodeCallFunction { Node = m_uid, Function = function });
	}

	/**
	 * @brief Card button with EditorAction: runs it in the editor
	 * @param action Action name
	 */
	private void OnEditorActionInvoked(string action) {
		if (m_selected is not null) EditorActions.Invoke(action, m_selected);
	}

	// script cards sit above the class cards
	/**
	 * @brief Rebuilds the script cards (one per script, magenta), above the class cards or below a profile's
	 * @param e Script data
	 */
	private void RebuildLuaCards(InspectorLuaContent e) {
		foreach (var card in m_luaCards) Cards.Remove(card);
		m_luaCards.Clear();
		// lua paths always contain ':', reflected C++ names never do
		foreach (var key in m_fieldByParam.Keys.Where(k => k.Contains(':')).ToList()) m_fieldByParam.Remove(key);
		// scripts belong to one node
		if (IsMultiSelection) return;

		var insertAt = 0;
		var colorCounter = 0;
		var scripts = m_sections is not null && Profile?.FirstScriptOnly == true ? e.Scripts.Take(1) : e.Scripts;
		if (m_sections is not null) insertAt = Cards.Count;
		foreach (var script in scripts) {
			var title = m_sections is not null ? $"Script parameters ({ScriptStem(script.Script)})" : ScriptStem(script.Script);
			var card = new ClassCardVM(title, "Magenta", "Circle", $"lua:{title}", m_state!, this) { IsPlain = m_sections is not null };

			foreach (var f in script.Fields) AddLuaField(card.Fields, f);

			foreach (var g in script.Groups) {
				var colorKey = Palette[colorCounter++ % Palette.Length];
				var group = new GroupVM(g.Name, colorKey, $"group:lua/{title}/{g.Name}", m_state!, this);
				foreach (var f in g.Fields) AddLuaField(group.Fields, f);

				foreach (var sg in g.Subgroups) {
					var sub = new SubgroupVM(sg.Name, $"sub:lua/{title}/{g.Name}/{sg.Name}", m_state!, this);
					foreach (var f in sg.Fields) AddLuaField(sub.Fields, f);
					group.Subgroups.Add(sub);
				}

				card.Groups.Add(group);
			}

			Cards.Insert(insertAt++, card);
			m_luaCards.Add(card);
		}

		m_builtLuaVersion = e.SchemaVersion;
		ApplyFilter();
	}

	/**
	 * @brief Adds a script variable unless hidden
	 * @param target List to add to
	 * @param info   Variable info
	 */
	private void AddLuaField(ObservableCollection<FieldVM> target, LuaField info) {
		if (info.Hidden) return;
		var vm = new FieldVM(info);
		vm.AttachClipboardHost(this);
		vm.NodeUid = IsReadOnly ? "" : m_uid ?? ""; // inside a prefab instance nothing is editable
		vm.Edited += OnFieldEdited;
		target.Add(vm);
		m_fieldByParam[vm.ParameterName] = vm;
	}

	/**
	 * @brief Every variable of a script, groups and subgroups included
	 * @param script Script card data
	 * @return Variables
	 */
	private static IEnumerable<LuaField> AllFields(LuaScriptCard script) {
		return script.Fields
			.Concat(script.Groups.SelectMany(g => g.Fields
				.Concat(g.Subgroups.SelectMany(s => s.Fields))));
	}

	// "scripts/player_controller.lua" -> "player_controller"
	/**
	 * @brief File name without folder or extension
	 * @param path Script path
	 * @return Stem
	 */
	private static string ScriptStem(string path) {
		var slash = Math.Max(path.LastIndexOf('/'), path.LastIndexOf('\\'));
		var name = slash >= 0 ? path[(slash + 1)..] : path;
		var dot = name.LastIndexOf('.');
		return dot > 0 ? name[..dot] : name;
	}

	/**
	 * @brief Copies a field, or one component of a vector
	 * @param field     Field
	 * @param component Component index, or null for the whole value
	 * @return Completes after writing the clipboard
	 */
	async Task IInspectorClipboardHost.CopyFieldAsync(FieldVM field, int? component) {
		if (!IsCurrentField(field)) return;
		var value = component is { } index
			? InspectorClipboardConverter.CaptureComponent(field, index)
			: InspectorClipboardConverter.Capture(field);
		var scope = field.IsArray && component is null
			? InspectorClipboardScope.Array
			: InspectorClipboardScope.Value;
		var payload = new InspectorClipboardPayload(
			InspectorClipboardPayload.CurrentVersion, scope, null, value, null);
		var text = field.IsArray ? string.Join('\n', field.ArrayItems.Select(item => item.EngineValue)) : value.EngineValue;
		await InspectorClipboardService.WriteAsync(payload, text);
	}

	/**
	 * @brief Pastes into a field or one component
	 * @param field     Field
	 * @param component Component index, or null
	 * @return Completes after pasting
	 */
	async Task IInspectorClipboardHost.PasteFieldAsync(FieldVM field, int? component) {
		if (!field.Editable || !IsCurrentField(field)) return;
		var uid = m_uid;
		var payload = await InspectorClipboardService.ReadAsync();
		if (uid is null || uid != m_uid || !IsCurrentField(field) || payload is null ||
		    !TryPrepareFieldPaste(field, component, payload, out var value)) return;

		ApplyPasteBatch([(field, value)], $"{field.DisplayName} pasted");
	}

	/**
	 * @brief Whether the clipboard fits a field (enables the Paste item)
	 * @param field     Field
	 * @param component Component index, or null
	 * @return True if pastable
	 */
	async Task<bool> IInspectorClipboardHost.CanPasteFieldAsync(FieldVM field, int? component) {
		if (!field.Editable || !IsCurrentField(field)) return false;
		var uid = m_uid;
		var payload = await InspectorClipboardService.ReadAsync();
		return uid is not null && uid == m_uid && IsCurrentField(field) && payload is not null &&
		       TryPrepareFieldPaste(field, component, payload, out _);
	}

	/**
	 * @brief Copies one array element
	 * @param array Array field
	 * @param item  Element
	 * @return Completes after writing the clipboard
	 */
	async Task IInspectorClipboardHost.CopyArrayItemAsync(FieldVM array, object? item) {
		if (!IsCurrentField(array) || item is not FieldVM field || !array.ArrayItems.Contains(field)) return;
		var payload = new InspectorClipboardPayload(
			InspectorClipboardPayload.CurrentVersion,
			InspectorClipboardScope.Value,
			null,
			InspectorClipboardConverter.Capture(field),
			null);
		await InspectorClipboardService.WriteAsync(payload, field.EngineValue);
	}

	/**
	 * @brief Pastes over one array element
	 * @param array Array field
	 * @param item  Element
	 * @return Completes after pasting
	 */
	async Task IInspectorClipboardHost.PasteArrayItemAsync(FieldVM array, object? item) {
		if (!IsCurrentField(array) || item is not FieldVM { Editable: true } field || !array.ArrayItems.Contains(field))
			return;
		var uid = m_uid;
		var payload = await InspectorClipboardService.ReadAsync();
		if (uid is null || uid != m_uid || !IsCurrentField(array) || !array.ArrayItems.Contains(field) ||
		    payload is not { Scope: InspectorClipboardScope.Value, Value: { } source } ||
		    !InspectorClipboardConverter.TryConvert(field, source, out var value)) return;
		ApplyPasteBatch([(field, value)], $"{array.DisplayName} element pasted");
	}

	/**
	 * @brief Whether the clipboard fits an array element
	 * @param array Array field
	 * @param item  Element
	 * @return True if pastable
	 */
	async Task<bool> IInspectorClipboardHost.CanPasteArrayItemAsync(FieldVM array, object? item) {
		if (!IsCurrentField(array) || item is not FieldVM { Editable: true } field || !array.ArrayItems.Contains(field))
			return false;
		var uid = m_uid;
		var payload = await InspectorClipboardService.ReadAsync();
		return uid is not null && uid == m_uid && IsCurrentField(array) && array.ArrayItems.Contains(field) &&
		       payload is { Scope: InspectorClipboardScope.Value, Value: { } source } &&
		       InspectorClipboardConverter.TryConvert(field, source, out _);
	}

	/**
	 * @brief Appends the clipboard value (or array) to an array
	 * @param array Array field
	 * @return Completes after pasting
	 */
	async Task IInspectorClipboardHost.AppendArrayPasteAsync(FieldVM array) {
		if (!array.Editable || !IsCurrentField(array)) return;
		var uid = m_uid;
		var payload = await InspectorClipboardService.ReadAsync();
		if (uid is null || uid != m_uid || !IsCurrentField(array) || payload is null ||
		    !InspectorClipboardConverter.TryAppend(array, payload, out var value)) return;
		ApplyPasteBatch([(array, value)], $"{array.DisplayName} appended");
	}

	/**
	 * @brief Whether appending would change the array
	 * @param array Array field
	 * @return True if it would
	 */
	async Task<bool> IInspectorClipboardHost.CanAppendArrayPasteAsync(FieldVM array) {
		if (!array.Editable || !IsCurrentField(array)) return false;
		var uid = m_uid;
		var payload = await InspectorClipboardService.ReadAsync();
		return uid is not null && uid == m_uid && IsCurrentField(array) && payload is not null &&
		       InspectorClipboardConverter.TryAppend(array, payload, out var value) &&
		       !InspectorFormat.ValuesEqual(WidgetKind.Array, array.EngineValue, value);
	}

	/**
	 * @brief Copies every field of a card, group or subgroup (text form: "Name = value" lines)
	 * @param scope Card, group or subgroup
	 * @return Completes after writing the clipboard
	 */
	async Task IInspectorClipboardHost.CopyScopeAsync(IInspectorClipboardScope scope) {
		if (!IsCurrentScope(scope)) return;
		var fields = scope.ClipboardFields.ToArray();
		var payloadFields = fields
			.Select(field => new InspectorClipboardField(field.ParameterName,
				InspectorClipboardConverter.Capture(field)))
			.ToArray();
		var payload = new InspectorClipboardPayload(
			InspectorClipboardPayload.CurrentVersion,
			scope.ClipboardScope,
			scope.ScopeKey,
			null,
			payloadFields);
		var text = string.Join('\n', fields.Select(field => $"{field.DisplayName} = {field.EngineValue}"));
		await InspectorClipboardService.WriteAsync(payload, text);
	}

	/**
	 * @brief Pastes a copied card/group onto the same kind of card/group
	 * @param scope Target
	 * @return Completes after pasting
	 */
	async Task IInspectorClipboardHost.PasteScopeAsync(IInspectorClipboardScope scope) {
		if (!IsCurrentScope(scope)) return;
		var uid = m_uid;
		var payload = await InspectorClipboardService.ReadAsync();
		if (uid is null || uid != m_uid || !IsCurrentScope(scope) || payload is null ||
		    !TryPrepareScopePaste(scope, payload, out var updates)) return;
		ApplyPasteBatch(updates, $"{scope.ScopeName} pasted");
	}

	/**
	 * @brief Whether the clipboard holds a matching card/group with something to change
	 * @param scope Target
	 * @return True if pastable
	 */
	async Task<bool> IInspectorClipboardHost.CanPasteScopeAsync(IInspectorClipboardScope scope) {
		if (!IsCurrentScope(scope)) return false;
		var uid = m_uid;
		var payload = await InspectorClipboardService.ReadAsync();
		return uid is not null && uid == m_uid && IsCurrentScope(scope) && payload is not null &&
		       TryPrepareScopePaste(scope, payload, out var updates) && updates.Count > 0;
	}

	/**
	 * @brief Converts a clipboard payload to a value for a field or component
	 * @param field     Target field
	 * @param component Component index, or null
	 * @param payload   Clipboard payload
	 * @param value     Engine string to write
	 * @return True if it fits
	 */
	private static bool TryPrepareFieldPaste(
		FieldVM field, int? component, InspectorClipboardPayload payload, out string value) {
		value = "";
		if (payload.Value is not { } source) return false;
		if (component is { } index) {
			if (payload.Scope != InspectorClipboardScope.Value) return false;
			// scalar payloads target the clicked component vector payloads replace the whole value
			return InspectorClipboardConverter.TryConvertComponent(field, index, source, out value) ||
			       InspectorClipboardConverter.TryConvert(field, source, out value);
		}

		var expectedScope = field.IsArray ? InspectorClipboardScope.Array : InspectorClipboardScope.Value;
		return payload.Scope == expectedScope && InspectorClipboardConverter.TryConvert(field, source, out value);
	}

	// TryPrepareScopePaste and ApplyPasteBatch take tuple lists, which doxygen's C# parser can't match to
	// their docs. TryPrepareScopePaste checks a copied card/group matches field for field (same names and
	// shapes) and converts every editable value. ApplyPasteBatch drops unchanged or read-only values, then
	// writes the rest inside one HistoryPaste transaction so the paste is a single undo step.
	private static bool TryPrepareScopePaste(
		IInspectorClipboardScope scope,
		InspectorClipboardPayload payload,
		out List<(FieldVM Field, string Value)> updates) {
		updates = [];
		if (payload.Fields is not { } sources || payload.Scope != scope.ClipboardScope ||
		    payload.ScopeId != scope.ScopeKey) return false;
		var targets = scope.ClipboardFields.ToArray();
		if (targets.Length != sources.Length) return false;
		for (var i = 0; i < targets.Length; i++)
			if (targets[i].ParameterName != sources[i].ParameterName ||
			    !InspectorClipboardConverter.SameShape(targets[i], sources[i].Value)) return false;
		for (var i = 0; i < targets.Length; i++) {
			if (!targets[i].Editable) continue;
			if (!InspectorClipboardConverter.TryConvert(targets[i], sources[i].Value, out var value)) return false;
			updates.Add((targets[i], value));
		}
		return true;
	}

	private void ApplyPasteBatch(IEnumerable<(FieldVM Field, string Value)> requested, string subject) {
		if (m_uid is null) return;
		var updates = requested
			.Where(update => update.Field.Editable && IsCurrentField(update.Field) &&
			                 !InspectorFormat.ValuesEqual(update.Field.Kind, update.Field.EngineValue, update.Value))
			.ToArray();
		if (updates.Length == 0) return;

		CommitFieldEdit();
		var handle = HierarchyViewModel.Current?.ActiveWorkspaceHandle ?? 0;
		if (handle == 0) return;
		var transaction = m_nextEditTransaction++;
		HierarchyViewModel.Current?.ActiveWorkspace?.History.SetTransactionOpen(true);
		Events.Send(new WorkspaceHistoryTransaction {
			WorkspaceHandle = handle,
			Transaction = transaction,
			Phase = WorkspaceHistoryTransaction.Types.Phase.Begin,
			Operation = HistoryOperation.HistoryPaste,
			Node = m_uid,
			Subject = subject
		});

		m_isPasteBatch = true;
		try {
			foreach (var (field, value) in updates) field.ApplyPastedEngineString(value);
		} finally {
			m_isPasteBatch = false;
			Events.Send(new WorkspaceHistoryTransaction {
				WorkspaceHandle = handle,
				Transaction = transaction,
				Phase = WorkspaceHistoryTransaction.Types.Phase.Commit
			});
			HierarchyViewModel.Current?.ActiveWorkspace?.History.SetTransactionOpen(false);
		}
	}

	/**
	 * @brief Whether a field (or array element) still belongs to the shown node; guards async pastes
	 * @param field Field
	 * @return True if current
	 */
	private bool IsCurrentField(FieldVM field) {
		return m_fieldByParam.Values.Any(candidate => ReferenceEquals(candidate, field) ||
			candidate.ArrayItems.Any(item => ReferenceEquals(item, field)));
	}

	/**
	 * @brief Whether a card/group/subgroup is still shown
	 * @param scope Scope
	 * @return True if current
	 */
	private bool IsCurrentScope(IInspectorClipboardScope scope) {
		foreach (var card in Cards) {
			if (ReferenceEquals(card, scope)) return true;
			foreach (var group in card.Groups) {
				if (ReferenceEquals(group, scope)) return true;
				if (group.Subgroups.Any(subgroup => ReferenceEquals(subgroup, scope))) return true;
			}
		}

		return false;
	}

	private void ApplyFilter() {
		foreach (var card in Cards) card.ApplyFilter(FilterText);
	}

	// header rename
	[RelayCommand]
	private void BeginRename() {
		if (!HasSelection || IsReadOnly) return;
		NameDraft = Name;
		IsEditingName = true;
	}

	public async void CommitRename() {
		if (!IsEditingName) return;
		IsEditingName = false;
		var n = NameDraft.Trim();
		if (n.Length == 0 || n == Name || m_uid is null) return;
		if (s_reservedNames.Contains(n)) {
			await App.Modals.ShowWarning("Reserved Name",
				$"'{n}' is a reserved keyword and cannot be used as a node name.");
			return;
		}

		Events.Send(new NodeChangeName { Node = m_uid, Name = n });
	}

	public void CancelRename() {
		IsEditingName = false;
	}

	// toast::Camera -> Camera
	/**
	 * @brief Strips the namespace ("toast::Camera" becomes "Camera")
	 * @param typeName Type name
	 * @return Bare name
	 */
	private static string Bare(string typeName) {
		var i = typeName.LastIndexOf(':');
		return i >= 0 ? typeName[(i + 1)..] : typeName;
	}
}
