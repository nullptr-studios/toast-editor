/**
 * @file AssetTypeRegistry.cs
 * @author Xein
 * @date 27 Jun 2026
 * @brief The list of asset types the editor knows: engine-reflected, built-in and extension ones
 * @ingroup editor_assets
 */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using editor.Engine;

namespace editor.Assets.Types;

/**
 * @brief Merged registry of asset types, rebuilt whenever reflection or extensions change
 *
 * Order of #All: engine-reflected types first (each merged with a
 * definition of the same name, see ReflectedAsset), then built-in and
 * extension definitions the engine doesn't know. On a name clash between
 * definitions the first one wins: built-ins before extensions, extensions in load
 * order.
 *
 * Not thread-safe: Refresh() swaps the published collections, and callers
 * on other threads may see the old ones for a moment, which is harmless.
 *
 * @ingroup editor_assets
 * @mainthread
 */
public static class AssetTypeRegistry {
	private static readonly List<BaseAsset> s_builtin = Assembly.GetExecutingAssembly()
		.GetTypes()
		.Where(t => t.IsSubclassOf(typeof(BaseAsset)) && !t.IsAbstract && t != typeof(ReflectedAsset))
		.Select(t => (BaseAsset)Activator.CreateInstance(t)!)
		.ToList();

	private static readonly Dictionary<string, IReadOnlyList<BaseAsset>> s_extension = [];

	/**
	 * @brief Replaces one extension's types and refreshes, called by EditorExtensionManager on load and unload
	 * @param extensionId  Extension's extension
	 * @param types        Its types; empty removes them
	 */
	public static void SetExtensionTypes(string extensionId, IReadOnlyList<BaseAsset> types) {
		if (types.Count == 0) {
			if (!s_extension.Remove(extensionId)) return;
		} else {
			s_extension[extensionId] = types.ToList();
		}

		Refresh();
	}

	private static IEnumerable<BaseAsset> Builtin => s_builtin.Concat(s_extension.Values.SelectMany(t => t));

	static AssetTypeRegistry() {
		Refresh();
	}

	public static IReadOnlyList<BaseAsset> All { get; private set; } = [];
	public static IReadOnlyList<(string Category, IReadOnlyList<BaseAsset> Types)> CreatableByCategory { get; private set; } = [];
	public static HashSet<string> Extensions { get; private set; } = new(StringComparer.OrdinalIgnoreCase);
	public static IReadOnlyDictionary<string, string> ExtensionTypes { get; private set; } = new Dictionary<string, string>();

	public static void Refresh() {
		var all = new List<BaseAsset>();
		var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		foreach (var info in ReflectionDatabase.Assets) {
			if (string.IsNullOrEmpty(info.Type) || !seen.Add(info.Type)) continue;
			var builtin = Builtin.FirstOrDefault(b => b.Type.Equals(info.Type, StringComparison.OrdinalIgnoreCase));
			all.Add(new ReflectedAsset(info, builtin));
		}

		all.AddRange(Builtin.Where(b => seen.Add(b.Type)));

		All = all;
		CreatableByCategory = all
			.Where(a => a.CanBeCreated)
			.GroupBy(a => a.Category)
			.Select(g => (g.Key, (IReadOnlyList<BaseAsset>)g.ToList()))
			.ToList();
		Extensions = new HashSet<string>(all.SelectMany(a => a.AllExtensions), StringComparer.OrdinalIgnoreCase);
		ExtensionTypes = all.SelectMany(a => a.AllExtensions.Select(e => (e, a.Type)))
			.GroupBy(p => p.e, StringComparer.OrdinalIgnoreCase)
			.ToDictionary(g => g.Key, g => g.First().Type, StringComparer.OrdinalIgnoreCase);
	}

	/**
	 * @brief Type for an extension
	 * @param ext  Extension with the dot, any case
	 * @return The type, or null
	 */
	public static BaseAsset? ByExtension(string ext) {
		return All.FirstOrDefault(a => a.AllExtensions.Any(e => e.Equals(ext, StringComparison.OrdinalIgnoreCase)));
	}

	/**
	 * @brief Type by name
	 * @param type  Type name, any case
	 * @return The type, or null
	 */
	public static BaseAsset? ByType(string type) {
		return All.FirstOrDefault(a => a.Type.Equals(type, StringComparison.OrdinalIgnoreCase));
	}

	/**
	 * @brief Type whose CppTypeNames include a C++ class name
	 * @param cppTypeName  e.g. `Material`
	 * @return The type, or null
	 */
	public static BaseAsset? ByCppTypeName(string cppTypeName) {
		return All.FirstOrDefault(a =>
			a.CppTypeNames.Any(n => n.Equals(cppTypeName, StringComparison.OrdinalIgnoreCase)));
	}

	/**
	 * @brief Extension of a file name, aware of two-dot extensions
	 *
	 * `player.schema.json` gives `.schema.json` because a type registers it;
	 * other names fall back to Path.GetExtension().
	 *
	 * @param filename  File name or path
	 * @return The extension with its dot
	 */
	public static string GetExtension(string filename) {
		foreach (var def in All)
			if (def.Extension.Count(c => c == '.') > 1 &&
			    filename.EndsWith(def.Extension, StringComparison.OrdinalIgnoreCase))
				return def.Extension;
		return Path.GetExtension(filename);
	}
}
