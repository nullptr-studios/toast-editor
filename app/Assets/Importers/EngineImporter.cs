/**
 * @file EngineImporter.cs
 * @author Xein
 * @date 12 Dec 2026
 * @brief Importer backed by an engine asset type's C++ importer, plus the registry of those importers
 * @ingroup editor_assets
 */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using editor.Assets.Types;
using editor.Engine;
using Lucide.Avalonia;

namespace editor.Assets.Importers;

/**
 * @brief Wraps one reflected asset type that has an importer: its settings come from the type's reflected import settings struct, and the import runs in the engine
 *
 * Settings travel to the engine as a JSON object keyed by C++ field name.
 * Enums go as their integer index. Only bool, int, float and string fields
 * (and int fields with an Enum attribute) are shown; other field types
 * keep the engine's default.
 *
 * @ingroup editor_assets
 * @see @ref manual_assets
 */
public sealed class EngineImporter : IAssetImporter {
	private readonly ReflectedAsset m_type;
	private readonly List<Setting> m_settings = [];

	/**
	 * @brief Builds the settings from reflection defaults
	 * @param type  Reflected type with HasImporter set
	 */
	public EngineImporter(ReflectedAsset type) {
		m_type = type;
		foreach (var field in type.Info.ImportSettings ?? []) {
			var setting = Setting.From(field);
			if (setting is not null) m_settings.Add(setting);
		}
	}

	public string TypeName => m_type.Type;

	public IReadOnlyList<string> SupportedExtensions => m_type.Info.Sources ?? [];
	public string DisplayName => m_type.DisplayName;
	public LucideIconKind Icon => m_type.Icon;
	public BaseAsset PrimaryOutputType => m_type;

	public IReadOnlyList<BaseAsset> OutputTypes {
		get {
			var types = (m_type.Info.Outputs ?? []).Select(AssetTypeRegistry.ByType).OfType<BaseAsset>().ToList();
			return types.Count > 0 ? types : [m_type];
		}
	}

	/**
	 * @brief True when this type wins ImporterRegistry.OwnerOf() for the file
	 * @param filePath  Source file
	 * @return Ownership
	 */
	public bool CanHandle(string filePath) => ImporterRegistry.OwnerOf(filePath) == m_type.Type;

	/**
	 * @brief Settings for the import window
	 * @return Fresh adapters over the live values
	 */
	public IReadOnlyList<ImporterSetting> GetSettings() => m_settings.Select(s => s.Describe()).ToList();

	/**
	 * @brief Current settings as the JSON the engine and the meta's `import_settings` use
	 * @return JSON object text
	 */
	public string SettingsJson() {
		var json = new JsonObject();
		foreach (var setting in m_settings) json[setting.Name] = setting.ToJson();
		return json.ToJsonString();
	}

	/**
	 * @brief Restores settings from a meta's `import_settings`; unknown keys and bad JSON are ignored
	 * @param json  JSON text, or null
	 */
	public void LoadSettings(string? json) {
		if (string.IsNullOrWhiteSpace(json)) return;
		try {
			if (JsonNode.Parse(json) is not JsonObject values) return;
			foreach (var setting in m_settings)
				if (values[setting.Name] is { } value) setting.FromJson(value);
		} catch (JsonException) {
			// the settings stay the defaults
		}
	}

	/**
	 * @brief Runs the engine import on a pool thread, then writes a meta and a thumbnail per output
	 *
	 * The asset database is rebuilt at the end unless this is a staging
	 * import. A failed thumbnail is logged and skipped.
	 *
	 * @param realSourcePath  Source file
	 * @param ctx             Destination
	 * @param log             Log sink
	 * @param progress        Per-output progress, or null
	 * @return UIDs of the outputs
	 */
	public async Task<IReadOnlyList<string>> Import(
		string realSourcePath, ImportContext ctx, Action<string> log, Action<double>? progress = null) {
		// The engine writes the asset files; the editor owns the metas.
		log($"Importing {Path.GetFileName(realSourcePath)}...");
		Directory.CreateDirectory(ctx.DestDir);
		var settings = SettingsJson();
		var outputs = await Task.Run(() => EngineAssets.Import(m_type.Type, realSourcePath, ctx.DestDir, settings));

		var uids = new List<string>();
		var done = 0;
		foreach (var output in outputs) {
			var uid = output.Uid ?? UidGenerator.Generate();
			MetaFile.Write(output.Path, new MetaHeader {
				Uid = uid, Type = output.Type, Source = ctx.SourceVirtualPath, ImportType = m_type.Type, ImportSettings = settings
			});

			if (AssetTypeRegistry.ByType(output.Type) is { HasThumbnail: true } outputType) {
				try {
					await Task.Run(() => outputType.GenerateThumbnail(output.Path, uid));
				} catch (Exception ex) {
					log($"Thumbnail generation failed, continuing without one: {ex.Message}");
				}
			}

			log($"{output.Type} {Path.GetFileName(output.Path)}");
			uids.Add(uid);
			progress?.Invoke((double)++done / outputs.Count);
		}

		if (!ctx.IsStaging) AssetDatabase.RebuildAssetDatabase();
		progress?.Invoke(1.0);
		return uids;
	}

	/**
	 * @brief One reflected import setting and its current value
	 */
	private sealed class Setting {
		private readonly string m_label;
		private readonly string? m_tooltip;
		private readonly IReadOnlyList<string>? m_options;
		private object m_value;

		/**
		 * @brief Stores a parsed setting
		 * @param name     C++ field name (JSON key)
		 * @param kind     "bool", "int", "choice", "float" or "string"
		 * @param label    Shown label
		 * @param tooltip  Tooltip
		 * @param options  Choice entries
		 * @param value    Default value
		 */
		private Setting(string name, string kind, string label, string? tooltip, IReadOnlyList<string>? options, object value) {
			Name = name;
			Kind = kind;
			m_label = label;
			m_tooltip = tooltip;
			m_options = options;
			m_value = value;
		}

		public string Name { get; }
		private string Kind { get; }

		/**
		 * @brief Drops a first word that repeats the group, so "Textures" + "Texture Mipmaps" reads
		 * "Textures: Mipmaps" and fits the label column
		 * @param name  Field label
		 * @param group Group attribute
		 * @return The name without the repeated word, or unchanged when that would leave nothing
		 */
		private static string WithoutGroupWord(string name, string group) {
			var space = name.IndexOf(' ');
			if (space <= 0 || space == name.Length - 1) return name;
			var first = name[..space];
			var singular = group.EndsWith('s') ? group[..^1] : group;
			return first.Equals(group, StringComparison.OrdinalIgnoreCase) || first.Equals(singular, StringComparison.OrdinalIgnoreCase)
				? char.ToUpperInvariant(name[space + 1]) + name[(space + 2)..]
				: name;
		}

		/**
		 * @brief Parses a reflected field: type, Name/Group/Tooltip/Enum attributes and the C++ default
		 * @param field  Reflected field
		 * @return The setting, or null for a type the window can't edit
		 */
		public static Setting? From(FieldInfo field) {
			string? Attribute(string key) =>
				field.Attributes.ValueKind == JsonValueKind.Object && field.Attributes.TryGetProperty(key, out var values) &&
				values.ValueKind == JsonValueKind.Array && values.GetArrayLength() > 0
					? values[0].GetString()
					: null;

			var options = field.Attributes.ValueKind == JsonValueKind.Object && field.Attributes.TryGetProperty("Enum", out var list)
				? list.EnumerateArray().Select(o => o.GetString() ?? "").ToList()
				: null;
			var name = Attribute("Name") ?? field.Name;
			var label = Attribute("Group") is { Length: > 0 } group ? $"{group}: {WithoutGroupWord(name, group)}" : name;
			var tooltip = Attribute("Tooltip");
			var text = field.Default?.Trim() ?? "";

			switch (field.FieldType) {
				case "bool_t":
					return new Setting(field.Name, "bool", label, tooltip, null, text == "true");
				case "int_t" when options is { Count: > 0 }:
					return new Setting(field.Name, "choice", label, tooltip, options, EnumIndex(text, options));
				case "int_t":
					return new Setting(field.Name, "int", label, tooltip, null, int.TryParse(text, out var i) ? i : 0);
				case "float_t":
					return new Setting(field.Name, "float", label, tooltip, null,
						float.TryParse(text.TrimEnd('F', 'f'), System.Globalization.CultureInfo.InvariantCulture, out var f) ? f : 0f);
				case "string_t":
					return new Setting(field.Name, "string", label, tooltip, null, text.Trim('"'));
				default:
					return null; // something the engine keeps its default for
			}
		}

		/**
		 * @brief Index of an enum default among the display names
		 *
		 * The default comes as C++ text (`Compression::BC7`) while options are
		 * display names, so both are reduced to lowercase letters and digits
		 * before comparing. No match gives 0.
		 *
		 * @param text     C++ default
		 * @param options  Display names
		 * @return Index
		 */
		private static int EnumIndex(string text, IReadOnlyList<string> options) {
			if (int.TryParse(text, out var number)) return number;
			static string Normal(string s) => new(s.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
			var wanted = Normal(text[(text.LastIndexOf("::", StringComparison.Ordinal) + 1)..]);
			var found = options.ToList().FindIndex(o => Normal(o) == wanted);
			return Math.Max(found, 0);
		}

		/**
		 * @brief Adapter for the settings UI; choices show and accept display names
		 * @return The setting
		 */
		public ImporterSetting Describe() => Kind switch {
			"bool" => new ImporterSetting(m_label, SettingKind.Bool, () => m_value, v => m_value = v!, m_tooltip),
			"int" => new ImporterSetting(m_label, SettingKind.Int, () => m_value, v => m_value = Convert.ToInt32(v), m_tooltip),
			"float" => new ImporterSetting(m_label, SettingKind.Float, () => m_value, v => m_value = Convert.ToSingle(v), m_tooltip),
			"string" => new ImporterSetting(m_label, SettingKind.String, () => m_value, v => m_value = v?.ToString() ?? "", m_tooltip),
			_ => new ImporterSetting(m_label, SettingKind.Choice, () => m_options![(int)m_value],
				v => m_value = Math.Max(m_options!.ToList().IndexOf(v?.ToString() ?? ""), 0), m_tooltip, m_options)
		};

		/**
		 * @brief JSON value; a choice goes as its index because the engine reads the enumerator integer
		 * @return The node
		 */
		public JsonNode? ToJson() => m_value switch {
			bool b => b,
			int i => i,
			float f => f,
			_ => m_value.ToString()
		};

		/**
		 * @brief Loads a saved value; a value of the wrong shape keeps the default
		 * @param value  Saved node
		 */
		public void FromJson(JsonNode value) {
			try {
				m_value = Kind switch {
					"bool" => value.GetValue<bool>(),
					"int" or "choice" => value.GetValue<int>(),
					"float" => value.GetValue<float>(),
					_ => value.GetValue<string>()
				};
			} catch (Exception ex) when (ex is InvalidOperationException or FormatException) {
				// a setting the type no longer has that shape keeps its default
			}
		}
	}
}

/**
 * @brief Finds which engine importer owns a source file
 * @ingroup editor_assets
 */
public static class ImporterRegistry {
	private static IEnumerable<ReflectedAsset> WithImporter =>
		AssetTypeRegistry.All.OfType<ReflectedAsset>().Where(a => a.Info is { HasImporter: true, Sources.Length: > 0 });

	/**
	 * @brief One fresh importer per type, with default settings
	 * @return Importers
	 */
	public static List<IAssetImporter> CreateAll() => WithImporter.Select(a => (IAssetImporter)new EngineImporter(a)).ToList();

	public static HashSet<string> SourceExtensions =>
		new(WithImporter.SelectMany(a => a.Info.Sources!), StringComparer.OrdinalIgnoreCase);

	/**
	 * @brief Type that imports a file; the longest matching extension wins (`.tex.png` beats `.png`), then the type with fewer sources (the more specific importer)
	 * @param path  Source file
	 * @return Type name, or null when nothing imports it
	 */
	public static string? OwnerOf(string path) {
		var name = Path.GetFileName(path);
		return WithImporter
			.SelectMany(a => a.Info.Sources!.Where(s => name.EndsWith(s, StringComparison.OrdinalIgnoreCase)).Select(s => (Type: a.Type, Length: s.Length, Count: a.Info.Sources!.Length)))
			.OrderByDescending(m => m.Length)
			.ThenBy(m => m.Count)
			.Select(m => m.Type)
			.FirstOrDefault();
	}

	/**
	 * @brief First importer that takes a file
	 * @param importers  Candidates
	 * @param path       Source file
	 * @return Importer, or null
	 */
	public static IAssetImporter? For(IEnumerable<IAssetImporter> importers, string path) => importers.FirstOrDefault(i => i.CanHandle(path));
}
