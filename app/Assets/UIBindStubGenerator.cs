/**
 * @file UIBindStubGenerator.cs
 * @author Xein
 * @date 18 Jul 2026
 * @brief Writes Lua type stubs for the data bindings and events in the project's RmlUi documents
 * @ingroup editor_assets
 */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace editor.Assets;

/**
 * @brief Generates `cache/lua/ui_binds.d.lua` from every `.rml` file in the project roots
 *
 * Each document becomes a `UIBinds.<stem>` class with one `---@field` per
 * bound name, so a script that annotates a panel handle with
 * `---@type UIBinds.hud` gets completion. Names used by `data-checked` are
 * typed `boolean`, the rest `any`. Event handler names go in a comment
 * above the class. Two documents with the same file stem get a path hash
 * suffix.
 *
 * The scanner is a hand-rolled pass over the text, not an XML parser. It's
 * good enough for normal documents but can pick up odd names from unusual
 * expressions.
 *
 * Watching uses one FileSystemWatcher per project root, with a 250ms
 * debounce; generation runs on a timer thread.
 *
 * @ingroup editor_assets
 * @threadsafe
 * @see scripting_overview
 */
public static class UIBindStubGenerator {
	private const int DebounceMilliseconds = 250;

	private static readonly HashSet<string> ExpressionKeywords =
		["true", "false", "and", "or", "not", "it", "it_index", "ev"];

	private static readonly List<FileSystemWatcher> Watchers = [];
	private static readonly object WatchLock = new();
	private static Timer? s_debounceTimer;

	public static void StartWatching() {
		lock (WatchLock) {
			foreach (var watcher in Watchers) watcher.Dispose();
			Watchers.Clear();

			foreach (var root in ProjectContext.AllRoots
				         .Distinct(StringComparer.OrdinalIgnoreCase)) {
				if (!Directory.Exists(root)) continue;
				var watcher = new FileSystemWatcher(root, "*.rml") {
					IncludeSubdirectories = true,
					NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime,
					EnableRaisingEvents = true
				};
				watcher.Changed += OnRmlChanged;
				watcher.Created += OnRmlChanged;
				watcher.Deleted += OnRmlChanged;
				watcher.Renamed += OnRmlChanged;
				Watchers.Add(watcher);
			}
		}
	}

	public static void StopWatching() {
		lock (WatchLock) {
			s_debounceTimer?.Dispose();
			s_debounceTimer = null;
			foreach (var watcher in Watchers) watcher.Dispose();
			Watchers.Clear();
		}
	}

	/**
	 * @brief Restarts the debounce timer
	 * @param sender  Watcher
	 * @param e       Change
	 */
	private static void OnRmlChanged(object sender, FileSystemEventArgs e) {
		lock (WatchLock) {
			s_debounceTimer?.Dispose();
			s_debounceTimer = new Timer(_ => {
				try {
					Generate();
				} catch {
					/* a partial editor write will trigger another change */
				}
			}, null, DebounceMilliseconds, Timeout.Infinite);
		}
	}

	/**
	 * @brief Scans every `.rml` file and rewrites the stub file, does nothing before a project is open
	 *
	 * The file is written to a temp name and moved over, so the Lua language
	 * server never reads half a file.
	 */
	public static void Generate() {
		if (!ProjectContext.IsInitialized) return;

		// Sort by virtual path so output is stable, and count stems to spot clashes.
		var classes = new List<string>();
		var documents = EnumerateRmlFiles()
			.Select(file => new DocumentInfo(file,
				ProjectContext.ToVirtual(file) ?? Path.GetFullPath(file).Replace('\\', '/'),
				SanitizeStem(Path.GetFileNameWithoutExtension(file))))
			.OrderBy(d => d.VirtualPath, StringComparer.Ordinal)
			.ToList();
		var stemCounts = documents.GroupBy(d => d.Stem, StringComparer.Ordinal)
			.ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

		// One class per readable document; unreadable ones are skipped.
		foreach (var document in documents) {
			string text;
			try {
				text = File.ReadAllText(document.FilePath);
			} catch {
				continue;
			}

			var (binds, boolBinds, events) = Scan(text);
			var name = stemCounts[document.Stem] == 1
				? document.Stem
				: $"{document.Stem}_{StableSuffix(document.VirtualPath)}";

			classes.Add(EmitClass(name, binds, boolBinds, events));
		}

		// Header, classes, then a loose `ui_binds` field on the panel types.
		var sb = new StringBuilder();
		sb.AppendLine("---@meta");
		sb.AppendLine("-- Generated from project .rml documents — do not edit by hand.");
		sb.AppendLine("-- Annotate a panel handle to get completion, e.g. `---@type UIBinds.hud`.");
		sb.AppendLine();
		foreach (var c in classes) {
			sb.Append(c);
			sb.AppendLine();
		}

		sb.AppendLine("---@class Panel");
		sb.AppendLine("---@field ui_binds any");
		sb.AppendLine();
		sb.AppendLine("---@class Panel3D");
		sb.AppendLine("---@field ui_binds any");

		var dstDir = Path.Combine(ProjectContext.CachePath, "lua");
		Directory.CreateDirectory(dstDir);
		var dst = Path.Combine(dstDir, "ui_binds.d.lua");
		var temp = dst + ".tmp." + Guid.NewGuid().ToString("N");
		try {
			File.WriteAllText(temp, sb.ToString());
			File.Move(temp, dst, true);
		} finally {
			if (File.Exists(temp)) File.Delete(temp);
		}
	}

	/**
	 * @brief Every `.rml` file under every project root
	 * @return Real paths
	 */
	private static IEnumerable<string> EnumerateRmlFiles() {
		var roots = ProjectContext.AllRoots;
		foreach (var root in roots) {
			if (!Directory.Exists(root)) continue;
			foreach (var file in Directory.EnumerateFiles(root, "*.rml", SearchOption.AllDirectories))
				yield return file;
		}
	}

	/**
	 * @brief Writes one LuaLS class
	 * @param name       Class suffix
	 * @param binds      Bound names, in order found
	 * @param boolBinds  Names typed boolean
	 * @param events     Event handler names
	 * @return Lua annotation text
	 */
	private static string EmitClass(string name, List<string> binds, HashSet<string> boolBinds, List<string> events) {
		var sb = new StringBuilder();
		if (events.Count > 0)
			sb.AppendLine($"-- events: {string.Join(", ", events.Select(e => e + "()"))}");
		sb.AppendLine($"---@class UIBinds.{name}");
		foreach (var bind in binds) {
			var type = boolBinds.Contains(bind) ? "boolean" : "any";
			sb.AppendLine($"---@field {bind} {type}");
		}

		return sb.ToString();
	}

	/**
	 * @brief Makes a file stem a valid identifier (others become `_`, leading digit gets `_`)
	 * @param stem  File stem
	 * @return Identifier
	 */
	private static string SanitizeStem(string stem) {
		var sb = new StringBuilder();
		foreach (var c in stem)
			sb.Append(char.IsLetterOrDigit(c) || c == '_' ? c : '_');
		var result = sb.ToString();
		if (result.Length == 0 || char.IsDigit(result[0])) result = "_" + result;
		return result;
	}

	/**
	 * @brief FNV-1a 32-bit hash of the path, as 8 hex digits
	 * @param virtualPath  Document path
	 * @return Suffix
	 */
	private static string StableSuffix(string virtualPath) {
		var hash = 2166136261;
		foreach (var b in Encoding.UTF8.GetBytes(virtualPath)) hash = (hash ^ b) * 16777619;
		return hash.ToString("x8");
	}

	/**
	 * @fn Scan(string rml)
	 * @brief Finds bound names and event handlers in a document
	 * @param rml  Document text
	 * @return Bound names, the boolean subset, and event names
	 */
	private static (List<string> binds, HashSet<string> boolBinds/**< Not a real member: part of the return tuple, which doxygen splits. */, List<string> events) Scan(string rml) {
		// Walk the text: skip comments, take `{{ expr }}` text bindings,
		// hand each tag to ScanTag(), skip everything else.
		var binds = new List<string>();
		var boolBinds = new HashSet<string>(StringComparer.Ordinal);
		var events = new List<string>();

		var i = 0;
		while (i < rml.Length) {
			if (Match(rml, i, "<!--")) {
				var end = rml.IndexOf("-->", i, StringComparison.Ordinal);
				i = end < 0 ? rml.Length : end + 3;
				continue;
			}

			if (Match(rml, i, "{{")) {
				var end = rml.IndexOf("}}", i, StringComparison.Ordinal);
				if (end < 0) break;
				CollectIdentifiers(rml.Substring(i + 2, end - i - 2), binds);
				i = end + 2;
				continue;
			}

			if (rml[i] == '<') {
				var tagEnd = rml.IndexOf('>', i);
				var tag = rml.Substring(i, (tagEnd < 0 ? rml.Length : tagEnd) - i);
				ScanTag(tag, binds, boolBinds, events);
				i = tagEnd < 0 ? rml.Length : tagEnd + 1;
				continue;
			}

			i++;
		}

		return (binds, boolBinds, events);
	}

	/**
	 * @brief Reads the attributes of one tag
	 *
	 * `data-event-*` and `on*="f(...)"` give event names. `data-for="x : list"`
	 * gives `list`. Other `data-*` attributes, except `data-model` and
	 * `data-loc-*`, give bound names. Only double-quoted values are read.
	 *
	 * @param tag        Tag text from `<` up to (not including) `>`
	 * @param binds      Receives bound names
	 * @param boolBinds  Receives `data-checked` names
	 * @param events     Receives event names
	 */
	private static void ScanTag(string tag, List<string> binds, HashSet<string> boolBinds, List<string> events) {
		// Attribute loop: skip the previous token, read name, expect ="value".
		var a = 0;
		while (a < tag.Length) {
			while (a < tag.Length && !char.IsWhiteSpace(tag[a])) a++;
			while (a < tag.Length && char.IsWhiteSpace(tag[a])) a++;
			var nameStart = a;
			while (a < tag.Length && tag[a] != '=' && !char.IsWhiteSpace(tag[a])) a++;
			var attr = tag.Substring(nameStart, a - nameStart);
			if (a >= tag.Length || tag[a] != '=') continue;
			a++;
			if (a >= tag.Length || tag[a] != '"') continue;
			a++;
			var valueStart = a;
			while (a < tag.Length && tag[a] != '"') a++;
			var value = tag.Substring(valueStart, a - valueStart);
			a++;

			if (attr.StartsWith("data-event-", StringComparison.Ordinal)) {
				CollectEventName(value, events);
			} else if (attr.StartsWith("on", StringComparison.Ordinal) && value.Contains('(')) {
				CollectEventName(value, events);
			} else if (attr == "data-for") {
				var colon = value.IndexOf(':');
				if (colon >= 0) CollectIdentifiers(value[(colon + 1)..], binds);
			} else if (attr.StartsWith("data-", StringComparison.Ordinal) && attr != "data-model" &&
			           !attr.StartsWith("data-loc-", StringComparison.Ordinal)) {
				CollectIdentifiers(value, binds);
				// data-checked round-trips a boolean, so mark its identifiers for the stub type
				if (attr == "data-checked")
					foreach (var name in ExtractIdentifiers(value))
						boolBinds.Add(name);
			}
		}
	}

	/**
	 * @brief Adds the expression's identifiers, without duplicates
	 * @param expression  Binding expression
	 * @param outList     Receives names
	 */
	private static void CollectIdentifiers(string expression, List<string> outList) {
		foreach (var id in ExtractIdentifiers(expression))
			if (!outList.Contains(id))
				outList.Add(id);
	}

	/**
	 * @brief Root names in an expression: skips quoted strings, function calls, keywords and the `.member` tail of `a.b.c`
	 * @param expression  Binding expression
	 * @return Names, possibly repeated
	 */
	private static IEnumerable<string> ExtractIdentifiers(string expression) {
		var i = 0;
		while (i < expression.Length) {
			var c = expression[i];
			if (c == '\'') {
				i++;
				while (i < expression.Length && expression[i] != '\'') i++;
				i++;
				continue;
			}

			if (char.IsLetter(c) || c == '_') {
				var start = i;
				while (i < expression.Length && (char.IsLetterOrDigit(expression[i]) || expression[i] == '_')) i++;
				var word = expression.Substring(start, i - start);
				if (i < expression.Length && expression[i] == '(') continue; // function call
				if (!ExpressionKeywords.Contains(word) && !char.IsDigit(word[0]))
					yield return word;
				while (i < expression.Length &&
				       (char.IsLetterOrDigit(expression[i]) || expression[i] == '_' || expression[i] == '.')) i++;
				continue;
			}

			i++;
		}
	}

	/**
	 * @brief Takes the leading identifier of a handler value (`on_click(1)` gives `on_click`)
	 * @param value   Attribute value
	 * @param events  Receives the name
	 */
	private static void CollectEventName(string value, List<string> events) {
		var start = 0;
		while (start < value.Length && char.IsWhiteSpace(value[start])) start++;
		var end = start;
		while (end < value.Length && (char.IsLetterOrDigit(value[end]) || value[end] == '_')) end++;
		if (end > start) {
			var name = value.Substring(start, end - start);
			if (!events.Contains(name)) events.Add(name);
		}
	}

	/**
	 * @brief Whether @p token occurs at @p i
	 * @param s      Text
	 * @param i      Position
	 * @param token  Token
	 * @return Match
	 */
	private static bool Match(string s, int i, string token) {
		return i + token.Length <= s.Length && string.CompareOrdinal(s, i, token, 0, token.Length) == 0;
	}

	/**
	 * @brief A document to scan
	 * @param FilePath     Real path
	 * @param VirtualPath  Virtual path (or absolute path with forward slashes)
	 * @param Stem         Sanitized file stem
	 * @return The record
	 */
	private sealed record DocumentInfo(string FilePath, string VirtualPath, string Stem);
}
