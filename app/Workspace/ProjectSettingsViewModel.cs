/**
 * @file ProjectSettingsViewModel.cs
 * @author Xein
 * @date 22 Sep 2026
 * @brief Project Settings panel: the page tree on the left, setting cards on the right, search and save
 * @ingroup editor_workspace
 */

// ProjectSettingsViewModel.cs
// 22 Sep 2026, rewritten 24 Nov 2026
//

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dock.Model.Mvvm.Controls;
using editor.Assets;
using editor.Assets.Types;
using editor.Engine;
using editor.Extensions;
using editor.Settings;

namespace editor.Workspace;

/**
 * @brief Which top-level page a settings section belongs to
 * @ingroup editor_workspace
 */
public enum SettingsTab {
	General,
	Rendering,
	Physics,
	Editor,
	Extensions,

	Group
}

/**
 * @brief Hand-built pages that replace the generic setting cards
 * @ingroup editor_workspace
 */
public enum SettingsExtra {
	None,
	General,
	PhysicsLayers,
	AssetBrowser,
	Extensions
}

/**
 * @brief One entry in the settings page tree: a page, or a card/extra page under it
 * @ingroup editor_workspace
 */
public sealed class SettingsSection {
	public required string Name { get; init; }
	public required SettingsTab Tab { get; init; }

	public string? PageKey { get; init; }

	public string? CardKey { get; init; }

	public string? Category { get; init; }
	public SettingsExtra Extra { get; init; }

	public ObservableCollection<SettingsSection> Children { get; } = [];
}

/**
 * @brief A row in the settings tree on the left, with its own fold and selection state
 * @ingroup editor_workspace
 */
public sealed partial class SettingsNavItem : ObservableObject {
	[ObservableProperty] private bool m_isExpanded = true;
	[ObservableProperty] private bool m_isSelected;

	/**
	 * @brief Wraps a section
	 * @param section Section shown by the row
	 * @param depth   0 for pages, 1 for children
	 */
	public SettingsNavItem(SettingsSection section, int depth) {
		Section = section;
		Depth = depth;
	}

	public SettingsSection Section { get; }
	public int Depth { get; }
	public string Name => Section.Name;
	public bool HasChildren => Section.Children.Count > 0;
	public Thickness Indent => new(10 + (Depth * 20), 0, 0, 0);
}

/**
 * @brief One card of settings (a group from the engine's declarations), split into normal, advanced and debug rows
 *
 * Each card gets an accent color by its position on the page. Whether the card, its Advanced and its
 * Debug foldouts are open is remembered per project in SettingsPanelState. While searching, foldouts
 * with matches open on their own and that isn't saved.
 * @ingroup editor_workspace
 */
public sealed partial class SettingsCardViewModel : ObservableObject {
	private readonly List<SettingRow> m_normal;
	private readonly List<SettingRow> m_advanced;
	private readonly List<SettingRow> m_debug;

	private static readonly string[] s_accents = ["Red", "Orange", "Yellow", "Green", "Cyan", "Blue", "Magenta"];

	private readonly string m_stateKey;
	private bool m_restoring;
	private bool m_searching;

	/**
	 * @brief Builds the rows and restores fold state
	 * @param card    Card model from SettingsTree
	 * @param pageKey Page key, for the state key
	 * @param index   Position on the page; picks the accent color
	 * @param info    Project info block for the first card of the project page, titled "Project"; otherwise null
	 */
	public SettingsCardViewModel(SettingsCard card, string pageKey, int index, ProjectInfoViewModel? info = null) {
		Key = card.Key;
		Title = info is not null ? "Project" : card.Title;
		Info = info;
		ColorKey = s_accents[index % s_accents.Length];
		m_stateKey = pageKey + "/" + card.Key;
		m_normal = card.Normal.Select(SettingRow.Create).ToList();
		m_advanced = card.Advanced.Select(SettingRow.Create).ToList();
		m_debug = card.Debug.Select(SettingRow.Create).ToList();

		// how it was left the last time
		m_restoring = true;
		var state = SettingsPanelState.Current;
		Expanded = state.Get("card:" + m_stateKey, true);
		AdvancedExpanded = state.Get("advanced:" + m_stateKey, false);
		DebugExpanded = state.Get("debug:" + m_stateKey, true);
		m_restoring = false;
	}

	[ObservableProperty] private bool m_advancedExpanded;
	[ObservableProperty] private bool m_debugExpanded = true;
	[ObservableProperty] private bool m_expanded = true;

	public string Key { get; }
	public string Title { get; }
	public string ColorKey { get; }

	public ProjectInfoViewModel? Info { get; }
	public bool HasInfo => Info is not null;

	/**
	 * @brief Remembers the card fold state
	 * @param value New state
	 */
	partial void OnExpandedChanged(bool value) {
		if (!m_restoring) SettingsPanelState.Current.Set("card:" + m_stateKey, value, true);
	}

	/**
	 * @brief Remembers the Advanced fold state (not during search)
	 * @param value New state
	 */
	partial void OnAdvancedExpandedChanged(bool value) {
		if (!m_restoring && !m_searching) SettingsPanelState.Current.Set("advanced:" + m_stateKey, value, false);
	}

	/**
	 * @brief Remembers the Debug fold state (not during search)
	 * @param value New state
	 */
	partial void OnDebugExpandedChanged(bool value) {
		if (!m_restoring && !m_searching) SettingsPanelState.Current.Set("debug:" + m_stateKey, value, true);
	}

	public ObservableCollection<SettingRow> Normal { get; } = [];
	public ObservableCollection<SettingRow> Advanced { get; } = [];
	public ObservableCollection<SettingRow> Debug { get; } = [];

	public bool HasAdvanced => Advanced.Count > 0;
	public bool HasDebug => Debug.Count > 0;
	public bool IsVisible => Normal.Count + Advanced.Count + Debug.Count > 0 || (Info is not null && !m_searching);

	public IEnumerable<SettingRow> AllRows => m_normal.Concat(m_advanced).Concat(m_debug);

	/**
	 * @brief Filters the rows by a search query
	 * @param query        Search text, already trimmed; empty shows everything
	 * @param showAdvanced Include advanced rows without a search
	 * @param showDebug    Include debug rows without a search
	 */
	public void ApplyFilter(string query, bool showAdvanced, bool showDebug) {
		var searching = query.Length > 0;
		Fill(Normal, m_normal, query, true);
		Fill(Advanced, m_advanced, query, showAdvanced || searching);
		Fill(Debug, m_debug, query, showDebug || searching);

		m_searching = searching;
		if (searching) {
			if (Advanced.Count > 0) AdvancedExpanded = true;
			if (Debug.Count > 0) DebugExpanded = true;
		}

		OnPropertyChanged(nameof(HasAdvanced));
		OnPropertyChanged(nameof(HasDebug));
		OnPropertyChanged(nameof(IsVisible));
	}

	/**
	 * @brief Replaces a visible row list, skipping the update if nothing changed (keeps focus in edited fields)
	 * @param target Visible list
	 * @param source All rows
	 * @param query  Search text
	 * @param show   False empties the list
	 */
	private static void Fill(ObservableCollection<SettingRow> target, List<SettingRow> source, string query, bool show) {
		var wanted = show ? source.Where(r => query.Length == 0 || r.Matches(query)).ToList() : [];
		if (target.SequenceEqual(wanted)) return;
		target.Clear();
		foreach (var row in wanted) target.Add(row);
	}
}

/**
 * @brief The Project Settings panel (Window > Project Settings, always a floating window)
 *
 * The left tree lists the pages the engine declared (built from ToastSettings.Enumerate() by
 * SettingsTree), with Extensions second and Editor last. Pages with several cards get one child per card,
 * except the flat pages project, game and assets. Physics gets a Layers child, Editor an Asset Browser
 * child. Picking a page shows all its cards; picking a child shows one card or a hand-built page.
 *
 * Values are written to the engine as you edit them. While the panel is visible it re-reads every
 * shown value once a second (StartPolling() / StopPolling(), called by the view) so changes made from Lua
 * or the console show up. Save writes the settings file; Reset All goes back to defaults; Reload
 * re-reads the declarations.
 * @mainthread
 * @ingroup editor_workspace
 */
public partial class ProjectSettingsViewModel : Tool {
	public const string AssetBrowserCategory = "Asset Browser";
	private const string AssetBrowserCardKey = "editor/asset_browser";
	public const string PhysicsLayersCategory = "Layers";

	private static readonly HashSet<string> s_flatPages = ["project", "game", "assets"];

	private const string ProjectPage = "project";
	private const string PhysicsPage = "physics";
	private const string RendererPage = "renderer";

	private readonly DispatcherTimer m_refreshTimer;
	private List<SettingsPageModel> m_pages = [];

	[ObservableProperty] private string m_savePath = string.Empty;
	[ObservableProperty] private string m_searchText = string.Empty;
	[ObservableProperty] private SettingsSection? m_selectedSection;
	[ObservableProperty] private string m_statusMessage = string.Empty;

	public ProjectSettingsViewModel() {
		Sections = [];
		Cards = [];

		m_refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.0) };
		m_refreshTimer.Tick += (_, _) => RefreshLive();
		EditorExtensionManager.Instance.ExtensionPointsChanged += RebuildExtensionPanels;
		// a hot reload can add or drop settings groups; Load() only ran once, so a new extension's page
		// stayed missing until the project was reopened
		ExtensionEvents.Changed += () => {
			if (Sections.Count > 0) Load();
		};

		AssetBrowserSettings.Saved += ok => {
			// tags go to config/editor.toml, not the .toast the rest of the window saves to
			if (IsAssetBrowser) StatusMessage = ok ? $"Saved to {ProjectRelative(AssetBrowserSettings.TagsFile())}" : "Save failed";
		};
	}

	public ProjectInfoViewModel ProjectInfo { get; } = new();

	public ObservableCollection<SettingsNavItem> NavRows { get; } = [];

	private readonly Dictionary<SettingsSection, SettingsNavItem> m_navItems = [];

	public AssetBrowserSettingsViewModel AssetBrowser { get; } = new();

	public ExtensionsViewModel Extensions { get; } = new();

	public PhysicsLayersViewModel PhysicsLayers { get; } = new();

	public ObservableCollection<SettingsSection> Sections { get; }

	public ObservableCollection<SettingsCardViewModel> Cards { get; }

	public SettingsExtra ActiveExtra => SelectedSection?.Extra ?? SettingsExtra.None;
	public bool IsPhysicsLayers => ActiveExtra == SettingsExtra.PhysicsLayers;

	public bool ShowPhysicsLayers => IsPhysicsLayers || SelectedSection is { Extra: SettingsExtra.None, PageKey: PhysicsPage, CardKey: null };
	public bool IsAssetBrowser => ActiveExtra == SettingsExtra.AssetBrowser;
	public bool ShowExtensions => ActiveExtra == SettingsExtra.Extensions;

	public bool ShowAssetBrowser => IsAssetBrowser || SelectedSection is { Extra: SettingsExtra.None, PageKey: SettingsTree.EditorPage, CardKey: null };

	// panels extensions add to the root of the selected page
	public ObservableCollection<Control> ExtensionPanels { get; } = [];

	public bool ShowCards => ActiveExtra is SettingsExtra.None;

	public bool IsSearching => SearchText.Length > 0;
	public bool NothingToShow => ShowCards && Cards.Count == 0;

	public string EmptyMessage => IsSearching
		? "Nothing matches that."
		: "Nothing declared here yet. A system declares its parameters when it starts, so open a workspace.";

	public string SectionTitle => SelectedSection is null ? string.Empty : SelectedSection.CardKey is null ? SelectedSection.Name : $"{PageName(SelectedSection)} / {SelectedSection.Name}";


	/**
	 * @brief Rebuilds the tree and cards from the engine's declarations, keeping the selection if it still exists
	 */
	public void Load() {
		var previous = SelectedSection;

		var extensionNames = new Dictionary<string, string>();
		foreach (var extension in ExtensionList.Read())
			if (!string.IsNullOrEmpty(extension.Namespace)) extensionNames[extension.Namespace] = extension.Name;
		m_pages = SettingsTree.Build(ToastSettings.Enumerate(), extensionNames);

		Sections.Clear();

		foreach (var page in m_pages.Where(p => p.Key != SettingsTree.EditorPage)) Sections.Add(BuildRoot(page));

		Sections.Insert(Math.Min(1, Sections.Count), new SettingsSection {
			Name = "Extensions",
			Tab = SettingsTab.Extensions,
			PageKey = "extensions",
			Category = "Extensions",
			Extra = SettingsExtra.Extensions
		});
		Sections.Add(BuildEditorRoot(m_pages.FirstOrDefault(p => p.Key == SettingsTree.EditorPage)));

		PhysicsLayers.Reload();
		SavePath = ToastSettings.ActivePath;
		ProjectInfo.Load();

		SelectedSection = Flatten().FirstOrDefault(s => previous is not null && Same(s, previous)) ?? Sections[0];
		RebuildNav();
		RebuildCards();
	}

	public void StartPolling() {
		if (Sections.Count == 0) Load();
		m_refreshTimer.Start();
	}

	public void StopPolling() {
		m_refreshTimer.Stop();
	}

	/**
	 * @brief Jumps to a section, e.g. from the Asset Browser's settings button
	 * @param tab      Top-level page
	 * @param category Category of the child, or null for the page itself
	 */
	public void SelectSection(SettingsTab tab, string? category = null) {
		if (Sections.Count == 0) Load();
		SelectedSection = Flatten().FirstOrDefault(s => s.Tab == tab && s.Category == category) ?? SelectedSection;
	}

	/**
	 * @brief Every section, pages and children
	 * @return Sections in tree order
	 */
	private IEnumerable<SettingsSection> Flatten() => Sections.SelectMany(root => new[] { root }.Concat(root.Children));

	/**
	 * @brief Whether two sections point at the same place (sections are rebuilt on Load(), so references differ)
	 * @param a First
	 * @param b Second
	 * @return True if equal by keys
	 */
	private static bool Same(SettingsSection a, SettingsSection b) {
		return a.Tab == b.Tab && a.PageKey == b.PageKey && a.CardKey == b.CardKey && a.Extra == b.Extra && a.Category == b.Category;
	}

	/**
	 * @brief Name of the page a child belongs to
	 * @param section Child section
	 * @return Page name, or empty
	 */
	private string PageName(SettingsSection section) {
		var root = Sections.FirstOrDefault(r => r.Children.Contains(section));
		return root?.Name ?? string.Empty;
	}

	/**
	 * @brief Builds a page section with one child per card (unless flat), plus Layers under physics
	 * @param page Page model
	 * @return Section
	 */
	private static SettingsSection BuildRoot(SettingsPageModel page) {
		var tab = page.Key switch {
			PhysicsPage => SettingsTab.Physics,
			RendererPage => SettingsTab.Rendering,
			_ => SettingsTab.Group
		};
		var root = new SettingsSection { Name = page.Title, Tab = tab, PageKey = page.Key };
		if (page.Cards.Count > 1 && !s_flatPages.Contains(page.Key))
			foreach (var card in page.Cards)
			root.Children.Add(new SettingsSection {
				Name = card.Title,
				Tab = tab,
				PageKey = page.Key,
				CardKey = card.Key,
				Category = card.Key
			});

		if (page.Key == PhysicsPage)
			root.Children.Add(new SettingsSection {
				Name = PhysicsLayersCategory,
				Tab = SettingsTab.Physics,
				PageKey = page.Key,
				Category = PhysicsLayersCategory,
				Extra = SettingsExtra.PhysicsLayers
			});

		return root;
	}

	/**
	 * @brief Builds the Editor page with one child per preferences card plus Asset Browser
	 * @param preferences Editor preferences page, or null if none declared
	 * @return Section
	 */
	private static SettingsSection BuildEditorRoot(SettingsPageModel? preferences) {
		var root = new SettingsSection { Name = "Editor", Tab = SettingsTab.Editor, PageKey = SettingsTree.EditorPage };
		if (preferences is not null)
			// editor.asset_browser.* is drawn by the Asset Browser page below, so its card would be a second copy
			foreach (var card in preferences.Cards.Where(c => c.Key != AssetBrowserCardKey))
				root.Children.Add(new SettingsSection {
					Name = card.Title,
					Tab = SettingsTab.Editor,
					PageKey = SettingsTree.EditorPage,
					CardKey = card.Key,
					Category = card.Key
				});

		root.Children.Add(new SettingsSection {
			Name = AssetBrowserCategory,
			Tab = SettingsTab.Editor,
			PageKey = SettingsTree.EditorPage,
			Category = AssetBrowserCategory,
			Extra = SettingsExtra.AssetBrowser
		});
		return root;
	}

	/**
	 * @brief A path inside the project, written relative to it with forward slashes
	 * @param path Absolute path, or null
	 * @return `config/editor.toml` style path, or empty
	 */
	private static string ProjectRelative(string? path) {
		if (string.IsNullOrEmpty(path)) return "";
		return ProjectContext.IsInitialized ? Path.GetRelativePath(ProjectContext.ProjectPath, path).Replace('\\', '/') : Path.GetFileName(path);
	}

	private void RebuildCards() {
		Cards.Clear();

		if (SelectedSection is { Extra: SettingsExtra.None, PageKey: { } pageKey } section) {
			var page = m_pages.FirstOrDefault(p => p.Key == pageKey);
			if (page is not null)
				foreach (var card in page.Cards.Where(c => section.CardKey is null || c.Key == section.CardKey)) {
					var withInfo = pageKey == ProjectPage && card.Key == "project/";
					Cards.Add(new SettingsCardViewModel(card, pageKey, page.Cards.IndexOf(card), withInfo ? ProjectInfo : null));
				}
		}

		ApplyFilter();
	}

	private void ApplyFilter() {
		var query = SearchText.Trim();
		foreach (var card in Cards) card.ApplyFilter(query, true, true);

		foreach (var empty in Cards.Where(c => !c.IsVisible).ToList()) Cards.Remove(empty);

		OnPropertyChanged(nameof(NothingToShow));
		OnPropertyChanged(nameof(IsSearching));
		OnPropertyChanged(nameof(EmptyMessage));
	}

	/**
	 * @brief Rebuilds cards and extension panels and updates which page is visible
	 * @param value New section
	 */
	partial void OnSelectedSectionChanged(SettingsSection? value) {
		RebuildExtensionPanels();
		RebuildCards();
		OnPropertyChanged(nameof(ActiveExtra));
		OnPropertyChanged(nameof(ShowPhysicsLayers));
		foreach (var item in m_navItems.Values) item.IsSelected = value is not null && item.Section == value;
		OnPropertyChanged(nameof(IsPhysicsLayers));
		OnPropertyChanged(nameof(IsAssetBrowser));
		OnPropertyChanged(nameof(ShowAssetBrowser));
		OnPropertyChanged(nameof(ShowExtensions));
		OnPropertyChanged(nameof(ShowCards));
		OnPropertyChanged(nameof(SectionTitle));
		OnPropertyChanged(nameof(NothingToShow));
	}

	/**
	 * @brief Re-filters on every keystroke
	 * @param value New text
	 */
	partial void OnSearchTextChanged(string value) => ReapplyFilter();

	private void ReapplyFilter() {
		RebuildCards();
		OnPropertyChanged(nameof(NothingToShow));
	}

	private void RebuildNav() {
		var open = m_navItems.Where(p => p.Value.Depth == 0).GroupBy(p => p.Key.Name + "/" + p.Key.PageKey)
			.ToDictionary(g => g.Key, g => g.First().Value.IsExpanded);
		m_navItems.Clear();
		foreach (var root in Sections) {
			var item = new SettingsNavItem(root, 0);
			if (open.TryGetValue(root.Name + "/" + root.PageKey, out var expanded)) item.IsExpanded = expanded;
			m_navItems[root] = item;
			foreach (var child in root.Children) m_navItems[child] = new SettingsNavItem(child, 1);
		}

		SyncNavRows();
	}

	private void SyncNavRows() {
		NavRows.Clear();
		foreach (var root in Sections) {
			NavRows.Add(m_navItems[root]);
			if (!m_navItems[root].IsExpanded) continue;
			foreach (var child in root.Children) NavRows.Add(m_navItems[child]);
		}

		foreach (var item in m_navItems.Values) item.IsSelected = SelectedSection is not null && item.Section == SelectedSection;
	}

	/**
	 * @brief Tree click: selects the section and unfolds a folded page
	 * @param item Clicked row
	 */
	public void SelectNav(SettingsNavItem item) {
		SelectedSection = item.Section;
		if (item.Depth == 0 && !item.IsExpanded) {
			item.IsExpanded = true;
			SyncNavRows();
		}
	}

	/**
	 * @brief Fold arrow click
	 * @param item Page row
	 */
	public void ToggleNav(SettingsNavItem item) {
		item.IsExpanded = !item.IsExpanded;
		SyncNavRows();
	}

	private void RefreshLive() {
		foreach (var row in Cards.SelectMany(c => c.AllRows)) row.Reload(false);
	}

	[RelayCommand]
	private void Save() {
		var saved = ToastSettings.Save();
		if (saved) ProjectContext.RefreshLanguages();
		StatusMessage = saved ? $"Saved to {ToastSettings.ActivePath}" : "Save failed";
	}

	[RelayCommand]
	private void ResetAll() {
		ToastSettings.ResetAll();
		foreach (var row in Cards.SelectMany(c => c.AllRows)) row.Reload();
		PhysicsLayers.Reload();
		StatusMessage = "Reset to defaults";
	}

	[RelayCommand]
	private void Reload() {
		Load();
		StatusMessage = "Reloaded from the engine";
	}

	[RelayCommand]
	private void ClearSearch() {
		SearchText = string.Empty;
	}

	/**
	 * @brief Drops the extension panels, a control can't move to the next window's page while it's still in this one
	 */
	public void ReleaseExtensionPanels() => ExtensionPanels.Clear();

	public void RebuildExtensionPanels() {
		ExtensionPanels.Clear();
		if (SelectedSection is not { Extra: SettingsExtra.None, PageKey: { } pageKey, CardKey: null }) return;
		foreach (var panel in EditorExtensionManager.Instance.SettingsPanelsFor(pageKey)) {
			try {
				ExtensionPanels.Add(panel.Create());
			} catch (Exception ex) {
				Log.Warn($"[{panel.ExtensionId}] settings panel failed: {ex.Message}");
			}
		}
	}
}
