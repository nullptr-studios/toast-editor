/**
 * @file SettingsTree.cs
 * @author Xein
 * @date 24 Nov 2026
 * @brief Turns the engine's flat list of setting keys into the pages and cards of the settings window
 * @ingroup editor_settings
 */

using System;
using System.Collections.Generic;
using System.Linq;
using editor.Engine;

namespace editor.Settings;

/**
 * @brief One card on a settings page: the settings of one group and subgroup
 *
 * A key `renderer.shadows.cascades` lands in card `renderer/shadows`. Rows
 * are split by SettingKind into the always-visible list and the folded
 * Advanced and Debug sections.
 *
 * @ingroup editor_settings
 */
public sealed class SettingsCard {
	public required string Key { get; init; }
	public required string Title { get; init; }

	public List<SettingDescriptor> Normal { get; } = [];

	public List<SettingDescriptor> Advanced { get; } = [];
	public List<SettingDescriptor> Debug { get; } = [];

	public IEnumerable<SettingDescriptor> All => Normal.Concat(Advanced).Concat(Debug);
}

/**
 * @brief One page in the settings navigation (Project, Game, Rendering, Editor...)
 * @ingroup editor_settings
 */
public sealed class SettingsPageModel {
	public required string Key { get; init; }
	public required string Title { get; init; }
	public List<SettingsCard> Cards { get; } = [];
}

/**
 * @brief Rules for laying out engine settings: which page, which card, what label
 *
 * The engine only hands over dotted keys like `time.fixed.rate`. The first
 * segment is the group (one `params::Group<"time">` in C++), the rest is the
 * id. Mostly a group is a page, with a few exceptions hard-coded here:
 * `project` and `gameplay` map to the Project and Game pages,
 * `project.max_tick_rate` moves to Game under a "Timing" card, and every
 * SettingKind::User setting (per-user preferences such as camera speed) goes
 * to the Editor page whatever its group. The physics layer name lists are
 * left out because the window has a dedicated table for them.
 *
 * If you add a settings group in an extension, it shows up as its own page named
 * after the group, with no editor change needed.
 *
 * @see @ref editor_settings, @ref manual_settings
 * @ingroup editor_settings
 */
public static class SettingsTree {
	public const string EditorPage = "editor";
	public const string ProjectPage = "project";
	public const string GamePage = "game";

	private static readonly HashSet<string> s_custom = ["physics.layers.names", "physics.layers.abbreviations"];

	private static readonly Dictionary<string, string> s_pageOfGroup = new() {
		["project"] = ProjectPage,
		["gameplay"] = GamePage,
		["ui"] = "ui"
	};

	private static readonly Dictionary<string, string> s_pageOfKey = new() {
		["project.max_tick_rate"] = GamePage
	};

	private static readonly Dictionary<string, string> s_pageTitles = new() {
		[ProjectPage] = "Project",
		[GamePage] = "Game",
		["ui"] = "UI",
		["renderer"] = "Rendering",
		[EditorPage] = "Editor"
	};

	private static readonly HashSet<string> s_acronyms = new(StringComparer.OrdinalIgnoreCase) {
		"gi", "ui", "hdr", "ssr", "ssao", "taa", "fxaa", "rt", "ao", "lod", "fov", "ik", "hud", "vfx", "sdf", "pbr"
	};

	/**
	 * @brief Checks whether a key has its own UI and is left out of the generic cards
	 * @param key  Full setting key
	 * @return True for the physics layer name and abbreviation lists
	 */
	public static bool IsCustom(string key) => s_custom.Contains(key);

	/**
	 * @brief Returns the group: everything before the first dot
	 * @param key  Full key, e.g. `time.fixed.rate`
	 * @return `time`; the whole key if it has no dot
	 */
	public static string GroupOf(string key) {
		var dot = key.IndexOf('.');
		return dot < 0 ? key : key[..dot];
	}

	/**
	 * @brief Returns the id inside the group: everything after the first dot
	 * @param key  Full key, e.g. `time.fixed.rate`
	 * @return `fixed.rate`; the whole key if it has no dot
	 */
	public static string IdOf(string key) {
		var dot = key.IndexOf('.');
		return dot < 0 ? key : key[(dot + 1)..];
	}

	/**
	 * @brief Formats one key segment for display: `max_steps` becomes `Max steps`, `hdr` becomes `HDR`
	 * @param segment  One dotted segment
	 * @return Display text
	 */
	public static string Pretty(string segment) {
		if (segment.Length == 0) return segment;
		if (s_acronyms.Contains(segment)) return segment.ToUpperInvariant();
		var spaced = segment.Replace('_', ' ');
		return char.ToUpperInvariant(spaced[0]) + spaced[1..];
	}

	/**
	 * @brief Formats a dotted path: `shadows.cascades` becomes `Shadows / Cascades`
	 * @param path  Dotted path
	 * @return Display text
	 */
	public static string PrettyPath(string path) => string.Join(" / ", path.Split('.', StringSplitOptions.RemoveEmptyEntries).Select(Pretty));

	/**
	 * @brief Row label for a setting
	 *
	 * Uses the `.name` from the C++ Meta when it's set to something other
	 * than the id itself; otherwise prettifies the last segment of the key.
	 *
	 * @param descriptor  Setting
	 * @return Label text
	 */
	public static string LabelOf(SettingDescriptor descriptor) {
		var id = IdOf(descriptor.Key);
		if (descriptor.Label.Length > 0 && descriptor.Label != id) return descriptor.Label;
		var dot = id.LastIndexOf('.');
		return Pretty(dot < 0 ? id : id[(dot + 1)..]);
	}

	/**
	 * @brief Page id for a group
	 * @param group  Group name
	 * @return The mapped page, or the group itself
	 */
	public static string PageOf(string group) => s_pageOfGroup.TryGetValue(group, out var page) ? page : group;

	/**
	 * @brief Page id for a key, honouring per-key moves before the group mapping
	 * @param key  Full key
	 * @return Page id
	 */
	public static string PageOfKey(string key) => s_pageOfKey.TryGetValue(key, out var page) ? page : PageOf(GroupOf(key));

	/**
	 * @brief Navigation title for a page
	 * @param page  Page id
	 * @return Fixed title, or the prettified id
	 */
	public static string TitleOfPage(string page) => s_pageTitles.TryGetValue(page, out var title) ? title : TitleOfGroup(page);

	private static IReadOnlyDictionary<string, string> s_extensionNames = new Dictionary<string, string>();

	/**
	 * @brief Title for a settings group: the extension's own name when the group is its namespace
	 *
	 * Otherwise an extension's page or card would be labeled with its raw namespace, `edr` as "Edr".
	 * @param group Group id
	 * @return Extension name, or the prettified id
	 */
	public static string TitleOfGroup(string group) =>
		s_extensionNames.TryGetValue(group, out var name) && !string.IsNullOrWhiteSpace(name) ? name : Pretty(group);

	/**
	 * @brief Sorts settings into pages and cards
	 *
	 * Pages and cards come out in the order their first setting appears in
	 * `descriptors` (engine registration order), except that the Editor page
	 * always goes last. A card with no Normal rows gets its Advanced rows
	 * promoted (or Debug, if there are no Advanced ones), so you never see an
	 * empty card with only a fold in it.
	 *
	 * `Kind::hidden` params (SettingKind.Hidden) are left out. SettingDescriptor.Hidden is not used for that: the engine also
	 * sets it for lists and vectors, which have rows of their own.
	 *
	 * @param descriptors     Settings from ToastSettings.Enumerate()
	 * @param extensionNames  Extension names by namespace, for titles; null keeps the last ones
	 * @return Pages, each with its cards filled
	 */
	public static List<SettingsPageModel> Build(IEnumerable<SettingDescriptor> descriptors, IReadOnlyDictionary<string, string>? extensionNames = null) {
		if (extensionNames is not null) s_extensionNames = extensionNames;
		var all = descriptors.Where(d => !IsCustom(d.Key) && d.Kind != SettingKind.Hidden).ToList();
		var pages = new List<SettingsPageModel>();

		// Pages are created lazily on first use, which is what keeps them in
		// registration order.
		SettingsPageModel PageFor(string key) {
			var existing = pages.FirstOrDefault(p => p.Key == key);
			if (existing is not null) return existing;
			var created = new SettingsPageModel { Key = key, Title = TitleOfPage(key) };
			pages.Add(created);
			return created;
		}

		// Count how many distinct groups feed each page (user preferences
		// excluded, they all go to Editor). A page fed by one group can use short
		// card titles ("General", "Shadows"); a shared page needs the group in
		// the title ("Renderer / Shadows") to tell cards apart.
		var groupsPerPage = all
			.Where(d => d.Kind != SettingKind.User)
			.Select(d => (Group: GroupOf(d.Key), Page: PageOfKey(d.Key)))
			.Distinct()
			.GroupBy(d => d.Page)
			.ToDictionary(g => g.Key, g => g.Count());

		// Place each setting. The subgroup is the id minus its last segment, so
		// `fixed.rate` and `fixed.max_steps` share a "Fixed" card and top-level
		// ids share the group's "General" card. User preferences from groups
		// other than `editor` always count as shared, since they sit on the
		// Editor page next to editor's own cards.
		foreach (var descriptor in all) {
			var group = GroupOf(descriptor.Key);
			var id = IdOf(descriptor.Key);
			var subgroup = id.Contains('.') ? id[..id.LastIndexOf('.')] : string.Empty;

			var isPreference = descriptor.Kind == SettingKind.User;
			var page = PageFor(isPreference ? EditorPage : PageOfKey(descriptor.Key));
			var shared = groupsPerPage.GetValueOrDefault(page.Key) > 1 || (isPreference && group != "editor");

			var cardKey = $"{group}/{subgroup}";
			var title = subgroup.Length == 0
				? shared ? TitleOfGroup(group) : "General"
				: shared ? $"{TitleOfGroup(group)} / {PrettyPath(subgroup)}" : PrettyPath(subgroup);

			if (s_pageOfKey.ContainsKey(descriptor.Key)) title = "Timing";

			var card = page.Cards.FirstOrDefault(c => c.Key == cardKey);
			if (card is null) {
				card = new SettingsCard { Key = cardKey, Title = title };
				page.Cards.Add(card);
			}

			switch (descriptor.Kind) {
				case SettingKind.Advanced: card.Advanced.Add(descriptor); break;
				case SettingKind.Debug: card.Debug.Add(descriptor); break;
				default: card.Normal.Add(descriptor); break;
			}
		}

		// Promote folded rows on cards that would otherwise show nothing until
		// you open a fold.
		foreach (var card in pages.SelectMany(p => p.Cards)) {
			if (card.Normal.Count > 0) continue;
			if (card.Advanced.Count > 0) {
				card.Normal.AddRange(card.Advanced);
				card.Advanced.Clear();
			} else {
				card.Normal.AddRange(card.Debug);
				card.Debug.Clear();
			}
		}

		// Preferences go after all project settings in the navigation.
		var editor = pages.FirstOrDefault(p => p.Key == EditorPage);
		if (editor is not null) {
			pages.Remove(editor);
			pages.Add(editor);
		}

		return pages;
	}
}
