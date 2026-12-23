/**
 * @file ReflectionDatabase.cs
 * @author Xein
 * @date 19 Jun 2026
 * @brief Loads the reflection JSON the engine writes for each module: node types, their fields, methods, signals and asset types
 * @ingroup editor_engine
 */

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using editor.Assets;

namespace editor.Engine;

/**
 * @brief Base class of a reflected node
 * @param Name       Bare class name, e.g. `Node3D`
 * @param Namespace  C++ namespace, e.g. `toast`; null for the global namespace
 * @return The record
 * @ingroup editor_engine
 */
public record ParentInfo(
	[property: JsonPropertyName("name")] string Name,
	[property: JsonPropertyName("namespace")]
	string? Namespace
);

/**
 * @brief One reflected field, of a node or of an importer's settings
 * @param Name        C++ member name, e.g. `m_speed`
 * @param TypeName    C++ type as written
 * @param FieldType   Inspector widget kind the reflection tool picked (float, vec3, asset, enum...)
 * @param IsArray     True for `std::vector` fields
 * @param Attributes  Attribute map, e.g. `{"Name": ["Speed"], "Range": ["0", "10"]}`
 * @param Default     Default value as text, or null
 * @return The record
 * @ingroup editor_engine
 */
public record FieldInfo(
	[property: JsonPropertyName("name")] string Name,
	[property: JsonPropertyName("typename")]
	string TypeName,
	[property: JsonPropertyName("field_type")]
	string FieldType,
	[property: JsonPropertyName("is_array")]
	bool IsArray,
	[property: JsonPropertyName("attributes")]
	JsonElement Attributes,
	[property: JsonPropertyName("default")]
	string? Default
);

/**
 * @brief Named subgroup of fields inside a GroupInfo
 * @param Name    Subgroup title
 * @param Fields  Fields in declaration order
 * @return The record
 * @ingroup editor_engine
 */
public record SubgroupInfo(
	[property: JsonPropertyName("name")] string Name,
	[property: JsonPropertyName("fields")] FieldInfo[] Fields
);

/**
 * @brief Field group, shown as a collapsible section in the inspector
 * @param Name       Group title
 * @param Subgroups  Nested subgroups
 * @param Fields     Fields directly in the group
 * @return The record
 * @ingroup editor_engine
 */
public record GroupInfo(
	[property: JsonPropertyName("name")] string Name,
	[property: JsonPropertyName("subgroups")]
	SubgroupInfo[] Subgroups,
	[property: JsonPropertyName("fields")] FieldInfo[] Fields
);

/**
 * @brief Parameter of a reflected method
 * @param Name     Parameter name
 * @param Type     C++ type
 * @param Default  Default argument as text, or null
 * @return The record
 * @ingroup editor_engine
 */
public record ParameterInfo(
	[property: JsonPropertyName("name")] string Name,
	[property: JsonPropertyName("type")] string Type,
	[property: JsonPropertyName("default")]
	string? Default
);

/**
 * @brief Reflected method of a node, callable from signals and Lua
 * @param Name        Method name
 * @param ReturnType  C++ return type
 * @param Parameters  Parameters in order
 * @param Attributes  Attribute map
 * @return The record
 * @ingroup editor_engine
 */
public record FunctionInfo(
	[property: JsonPropertyName("name")] string Name,
	[property: JsonPropertyName("return_type")]
	string ReturnType,
	[property: JsonPropertyName("parameters")]
	ParameterInfo[] Parameters,
	[property: JsonPropertyName("attributes")]
	JsonElement Attributes
);

/**
 * @brief Signal a node declares
 * @param Name        Signal member name
 * @param TypeName    Full C++ signal type
 * @param Arguments   Argument types
 * @param Attributes  Attribute map
 * @return The record
 * @ingroup editor_engine
 */
public record SignalInfo(
	[property: JsonPropertyName("name")] string Name,
	[property: JsonPropertyName("typename")] string TypeName,
	[property: JsonPropertyName("arguments")] string[] Arguments,
	[property: JsonPropertyName("attributes")] JsonElement Attributes
);

/**
 * @brief Everything the editor knows about one node class
 * @param Name          Bare class name; the key of ReflectionDatabase.Nodes
 * @param Namespace     C++ namespace or null
 * @param Parent        Base node class, null for `Node` itself
 * @param Attributes    Class attributes (`Icon`, `Color`, ...)
 * @param Functions     Which tick functions the class overrides, by name
 * @param Groups        Field groups
 * @param GlobalFields  Fields outside any group
 * @param Methods       Reflected methods
 * @param Signals       Declared signals
 * @param SourceFile    Header the class came from
 * @return The record
 * @ingroup editor_engine
 */
public record NodeInfo(
	[property: JsonPropertyName("name")] string Name,
	[property: JsonPropertyName("namespace")]
	string? Namespace,
	[property: JsonPropertyName("parent")] ParentInfo? Parent,
	[property: JsonPropertyName("attributes")]
	JsonElement Attributes,
	[property: JsonPropertyName("tick_functions")]
	Dictionary<string, bool> Functions,
	[property: JsonPropertyName("groups")] GroupInfo[] Groups,
	[property: JsonPropertyName("global_fields")]
	FieldInfo[] GlobalFields,
	[property: JsonPropertyName("methods")]
	FunctionInfo[] Methods,
	[property: JsonPropertyName("signals")]
	SignalInfo[] Signals,
	[property: JsonPropertyName("source_file")]
	string SourceFile
);

/**
 * @brief Asset type declared in C++ with reflection; AssetTypeRegistry wraps each in a ReflectedAsset
 * @param Type            Type name stored in `.meta` files
 * @param Name            C++ class name
 * @param Namespace       C++ namespace or null
 * @param DisplayName     Name in menus; falls back to the type
 * @param Extensions      File extensions, e.g. `[".tcurve"]`
 * @param Sources         Source extensions an importer takes, e.g. `[".png"]`
 * @param Icon            Lucide icon name
 * @param Color           Theme color key of the chip
 * @param Chip            Chip text on cards
 * @param Category        Group in the New menu and the filter popup
 * @param Editor          Editor tool that opens it
 * @param Schema          JSON schema path for the generic data editor
 * @param Creatable       Shown in the New menu
 * @param Editable        Double-click opens an editor
 * @param HasThumbnail    Engine renders a thumbnail
 * @param HasImporter     Engine has an importer for the Sources extensions
 * @param SourceFile      Header it came from
 * @param Outputs         Types an import can produce
 * @param ImportSettings  Fields of the importer settings
 * @param Loader          Loader name, informational
 * @param Attributes      Raw attribute map
 * @return The record
 * @ingroup editor_engine
 */
public record AssetInfo(
	[property: JsonPropertyName("type")] string Type,
	[property: JsonPropertyName("name")] string Name,
	[property: JsonPropertyName("namespace")] string? Namespace,
	[property: JsonPropertyName("display_name")] string? DisplayName,
	[property: JsonPropertyName("extensions")] string[]? Extensions,
	[property: JsonPropertyName("sources")] string[]? Sources,
	[property: JsonPropertyName("icon")] string? Icon,
	[property: JsonPropertyName("color")] string? Color,
	[property: JsonPropertyName("chip")] string? Chip,
	[property: JsonPropertyName("category")] string? Category,
	[property: JsonPropertyName("editor")] string? Editor,
	[property: JsonPropertyName("schema")] string? Schema,
	[property: JsonPropertyName("creatable")] bool Creatable,
	[property: JsonPropertyName("editable")] bool Editable,
	[property: JsonPropertyName("has_thumbnail")] bool HasThumbnail,
	[property: JsonPropertyName("has_importer")] bool HasImporter,
	[property: JsonPropertyName("source_file")] string? SourceFile,
	[property: JsonPropertyName("outputs")] string[]? Outputs = null,
	[property: JsonPropertyName("import_settings")] FieldInfo[]? ImportSettings = null,
	[property: JsonPropertyName("loader")] string? Loader = null,
	[property: JsonPropertyName("attributes")] JsonElement Attributes = default
);

/**
 * @brief Root of one `.toast/cache/reflect/<module>.json` file
 * @param Nodes   Node classes of the module
 * @param Events  Reflected events, kept raw; the editor doesn't use them yet
 * @param Assets  Asset types of the module, or null
 * @return The record
 * @ingroup editor_engine
 */
public record ReflectionFile(
	[property: JsonPropertyName("nodes")] NodeInfo[] Nodes,
	[property: JsonPropertyName("events")] JsonElement[] Events,
	[property: JsonPropertyName("assets")] AssetInfo[]? Assets
);

/**
 * @brief Node class in the inheritance tree used by the node type pickers
 * @param name  Bare class name
 * @param info  Reflection data
 * @ingroup editor_engine
 */
public class NodeTreeItem(string name, NodeInfo info) {
	public string Name { get; } = name;
	public NodeInfo Info { get; } = info;
	public List<NodeTreeItem> Children { get; } = [];
}

/**
 * @brief In-memory copy of every reflected node and asset type of the loaded modules
 *
 * The engine's reflection step writes one JSON file per module into
 * `<project>/.toast/cache/reflect/`. Update() reads them all, merges node
 * classes by bare name (the last file wins on a clash) and builds the
 * inheritance tree rooted at `Node`. It's called at engine startup and after
 * every recompile (ToastEngine.ReloadGame()).
 *
 * Not thread-safe: Update() replaces the collections in place, so call it
 * on the UI thread like everything else that reads them.
 *
 * @ingroup editor_engine
 * @mainthread
 * @see @ref manual_reflection, @ref tools_reflection
 */
public static class ReflectionDatabase {
	public static Dictionary<string, NodeInfo>? Nodes;

	public static Dictionary<string, string> NodeOwners { get; } = [];
	public static NodeTreeItem? NodeTree;

	public static IReadOnlyList<AssetInfo> Assets { get; private set; } = [];

	/**
	 * @brief Re-reads every reflection file and refreshes AssetTypeRegistry
	 *
	 * A file that isn't valid JSON is skipped with a warning. Files that hold a
	 * bare array are the old format, a list of nodes with no assets.
	 * `type_index.json` is skipped.
	 */
	public static void Update() {
		var folder = Path.Combine(ProjectContext.EngineCachePath, "reflect");
		if (!Directory.Exists(folder)) return;

		// Pass 1: read every module file. The file name (without .json) is the
		// owner of the nodes in it. Owners are only recorded for the current
		// format; legacy array files leave their nodes ownerless.
		var all = new List<NodeInfo>();
		NodeOwners.Clear();
		var assets = new List<AssetInfo>();
		foreach (var file in Directory.EnumerateFiles(folder, "*.json")) {
			if (Path.GetFileName(file) == "type_index.json") continue;
			try {
				var json = File.ReadAllText(file);
				var owner = Path.GetFileNameWithoutExtension(file);
				var before = all.Count;
				using var document = JsonDocument.Parse(json);
				if (document.RootElement.ValueKind == JsonValueKind.Array) {
					if (JsonSerializer.Deserialize<NodeInfo[]>(json) is { } legacy) all.AddRange(legacy);
				} else if (JsonSerializer.Deserialize<ReflectionFile>(json) is { } reflection) {
					if (reflection.Nodes is not null) all.AddRange(reflection.Nodes);
					for (var i = before; i < all.Count; i++) NodeOwners[all[i].Name] = owner;
					if (reflection.Assets is not null) assets.AddRange(reflection.Assets);
				}
			} catch (JsonException ex) {
				Log.Warn($"{Path.GetFileName(file)} is not valid reflection: {ex.Message}");
			}
		}

		// Asset types are published even when no file had nodes. With no nodes we
		// bail out early and keep the previous Nodes and NodeTree, so a reflect
		// folder emptied mid-rebuild doesn't blank the pickers.
		Assets = assets;
		Assets_Registry_Refresh();

		if (all.Count == 0) return;

		// a name two extensions share keeps the last one
		var merged = new Dictionary<string, NodeInfo>();
		foreach (var node in all) merged[node.Name] = node;
		Nodes = merged;

		// Pass 2: link each node under its parent by bare name. A node whose
		// parent isn't reflected stays orphaned and so never appears in the tree.
		var treeItems = Nodes.ToDictionary(kv => kv.Key, kv => new NodeTreeItem(kv.Key, kv.Value));

		foreach (var (name, info) in Nodes)
			if (info.Parent is not null && treeItems.TryGetValue(info.Parent.Name, out var parentItem))
				parentItem.Children.Add(treeItems[name]);

		NodeTree = treeItems.GetValueOrDefault("Node");
	}

	private static void Assets_Registry_Refresh() => editor.Assets.Types.AssetTypeRegistry.Refresh();

	/**
	 * @brief Strips the namespace, since #Nodes is keyed by bare name
	 * @param typeName  `toast::Node3D` or `Node3D`
	 * @return `Node3D`
	 */
	private static string Bare(string typeName) {
		var i = typeName.LastIndexOf(':');
		return i >= 0 ? typeName[(i + 1)..] : typeName;
	}

	/**
	 * @brief Walks the parent chain of @p typeName looking for @p baseTypeName, namespaces are ignored
	 * @param typeName      Type to test
	 * @param baseTypeName  Base to look for
	 * @return True if equal or derived; false when either is empty or unknown
	 */
	public static bool IsTypeOrSubtypeOf(string? typeName, string? baseTypeName) {
		if (Nodes is null || string.IsNullOrEmpty(typeName) || string.IsNullOrEmpty(baseTypeName)) return false;

		var target = Bare(baseTypeName);
		var current = Bare(typeName);

		while (true) {
			if (current == target) return true;
			if (!Nodes.TryGetValue(current, out var info) || info.Parent is null) return false;
			current = Bare(info.Parent.Name);
		}
	}

	/**
	 * @brief `namespace::Name`, or just the name
	 * @param info  Node class
	 * @return Qualified name
	 */
	public static string QualifiedName(NodeInfo info) {
		return string.IsNullOrEmpty(info.Namespace) ? info.Name : $"{info.Namespace}::{info.Name}";
	}

	/**
	 * @brief True when an attribute is present
	 *
	 * Attributes serialize as `{ "Name": ["x"], "ReadOnly": [] }`. The older
	 * array form, `["ReadOnly"]`, is still accepted.
	 *
	 * @param attrs  Attribute element
	 * @param name   Attribute name
	 * @return Presence
	 */
	public static bool HasAttr(JsonElement attrs, string name) {
		return attrs.ValueKind switch {
			JsonValueKind.Object => attrs.TryGetProperty(name, out _),
			JsonValueKind.Array => attrs.EnumerateArray()
				.Any(e => e.ValueKind == JsonValueKind.String && e.GetString() == name),
			_ => false
		};
	}

	/**
	 * @brief First string argument of an attribute
	 * @param attrs  Attribute element
	 * @param name   Attribute name
	 * @return The argument, or null
	 */
	public static string? GetAttr(JsonElement attrs, string name) {
		var args = GetAttrArgs(attrs, name);
		return args.Length > 0 ? args[0] : null;
	}

	/**
	 * @brief Every string argument of an attribute; non-strings are dropped
	 * @param attrs  Attribute element
	 * @param name   Attribute name
	 * @return Arguments, empty when absent
	 */
	public static string[] GetAttrArgs(JsonElement attrs, string name) {
		if (attrs.ValueKind != JsonValueKind.Object || !attrs.TryGetProperty(name, out var v)) return [];
		if (v.ValueKind != JsonValueKind.Array) return [];
		return v.EnumerateArray()
			.Where(e => e.ValueKind == JsonValueKind.String)
			.Select(e => e.GetString()!)
			.ToArray();
	}

	/**
	 * @brief Theme color of a node type: its own `Color` attribute or the nearest parent's
	 * @param typeName  Node type
	 * @return Color key, "TextMuted" by default
	 */
	public static string ResolveColor(string? typeName) {
		if (Nodes is not null && !string.IsNullOrEmpty(typeName)) {
			var current = Bare(typeName);
			while (Nodes.TryGetValue(current, out var info)) {
				var color = GetAttr(info.Attributes, "Color");
				// an unknown key gives a transparent brush and the icon vanishes, so fall back to gray
				if (!string.IsNullOrEmpty(color)) return IsThemeColor(color) ? color : "TextMuted";
				if (info.Parent is null) break;
				current = Bare(info.Parent.Name);
			}
		}

		return "TextMuted";
	}

	/**
	 * @brief True when @p key names a brush in the editor theme (EditorColors.axaml), or when there's no app to ask
	 * @param key  Color key
	 * @return Whether the key resolves
	 */
	private static bool IsThemeColor(string key) {
		if (Avalonia.Application.Current is not { } app) return true;
		return app.Resources.TryGetResource(key, Avalonia.Styling.ThemeVariant.Dark, out var r) && r is Avalonia.Media.IBrush;
	}

	/**
	 * @brief Icon of a node type: a file name (no extension) from Resources/node_icons, which holds Godot's editor icons;
	 * inherited the same way as ResolveColor()
	 * @param typeName  Node type
	 * @return Icon name, "Circle" by default
	 */
	public static string ResolveIcon(string? typeName) {
		if (Nodes is not null && !string.IsNullOrEmpty(typeName)) {
			var current = Bare(typeName);
			while (Nodes.TryGetValue(current, out var info)) {
				var icon = GetAttr(info.Attributes, "Icon");
				if (!string.IsNullOrEmpty(icon)) return icon;
				if (info.Parent is null) break;
				current = Bare(info.Parent.Name);
			}
		}

		return "Circle";
	}
}
