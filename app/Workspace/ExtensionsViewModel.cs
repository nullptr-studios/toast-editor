/**
 * @file ExtensionsViewModel.cs
 * @author Xein
 * @date 13 Dec 2026
 * @brief The Extensions page of Project Settings: add, enable, rebuild, override and remove extensions
 * @ingroup editor_workspace
 */

// ExtensionsViewModel.cs

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using editor.Assets;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using editor.Engine;
using editor.Extensions;

namespace editor.Workspace;

/**
 * @brief One extension card: header with icon, name, version and an enable switch; details when expanded
 * @ingroup editor_workspace
 */
public sealed partial class ExtensionCardViewModel : ObservableObject {
	private readonly ExtensionsViewModel m_owner;

	/**
	 * @brief Wraps one entry of the project's extension list
	 * @param info         Extension data
	 * @param editorStatus State of its editor-side C# extension, or null if it has none
	 * @param owner        The page
	 */
	public ExtensionCardViewModel(ExtensionInfo info, ExtensionStatus? editorStatus, ExtensionsViewModel owner) {
		m_owner = owner;
		Info = info;
		EditorStatus = editorStatus;
		m_expanded = owner.IsExpanded(info.Id);
	}

	[ObservableProperty] private bool m_expanded;

	partial void OnExpandedChanged(bool value) => m_owner.SetExpanded(Id, value);

	public bool EnabledValue {
		get => Info.Enabled;
		set {
			if (value == Info.Enabled || !CanToggle) return;
			_ = m_owner.SetEnabledAsync(this, value);
		}
	}

	public string Tooltip => Description.Length > 0 ? Description : Name;
	public bool HasAuthor => Author.Length > 0;
	public string AuthorLine => HasAuthor ? "by " + Author : "";
	public bool HasDescription => Description.Length > 0;

	public string StatusLine => string.Join(" · ", new[] { StatusText, IsDependency ? "dependency" : "" }.Where(p => p.Length > 0));

	public string AccentKey => Info.Enabled ? ColorKey : "TextMuted";

	public ExtensionInfo Info { get; }
	public ExtensionStatus? EditorStatus { get; }

	public string Id => Info.Id;
	public string Name => Info.Name.Length > 0 ? Info.Name : Info.Id;
	public string VersionText => "v" + Info.Version;
	public string Author => Info.Author;
	public string Description => Info.Description;
	public string ColorKey => Info.Color.Length > 0 ? Info.Color : "Blue";

	public Lucide.Avalonia.LucideIconKind IconKind {
		get {
			var pascal = string.Concat(Info.Icon.Split('-', '_').Select(p => p.Length == 0 ? p : char.ToUpperInvariant(p[0]) + p[1..]));
			return Enum.TryParse<Lucide.Avalonia.LucideIconKind>(pascal, true, out var kind) ? kind : Lucide.Avalonia.LucideIconKind.Puzzle;
		}
	}

	public bool IsLocal => Info.Override.Length > 0;
	public bool CanUseRepository => IsLocal && Info.Url.Length > 0;
	public string Source => IsLocal ? Info.Override : Info.Url.Length > 0 ? Info.Url : "(dependency)";
	public string SourceLabel => IsLocal ? "Local folder" : "Repository";
	public string Requested => Info.RequestedVersion.Length > 0 ? Info.RequestedVersion : "latest";
	public string Commit => Info.Commit.Length > 7 ? Info.Commit[..7] : Info.Commit;
	public bool HasCommit => Info.Commit.Length > 0 && !IsLocal;
	public bool CanRemove => Info.Required && !m_owner.IsProtected(Info.Id);
	public bool HasError => Info.Error.Length > 0;
	public string Error => Info.Error;
	public bool IsLoaded => Info.Loaded;
	public bool IsEnabled => Info.Enabled;
	// cloned extensions also live inside the project so the url is what marks the game
	private bool IsProjectGame => ExtensionList.IsProjectOwn(Info.Url);
	public bool CanToggle => !m_owner.IsProtected(Info.Id) && !IsProjectGame;
	public string StatusText => !Info.Enabled ? "Disabled" : Info.Loaded ? "" : Info.Error.Length > 0 ? "Error" : "Not loaded";
	public string StatusColor => !Info.Enabled ? "TextMuted" : Info.Loaded ? "Green" : Info.Error.Length > 0 ? "Red" : "TextMuted";
	public string Dependency => Info.Required ? "" : "dependency";
	public bool IsDependency => !Info.Required;

	public bool HasEditorTools => EditorStatus is not null;
	public string EditorText => EditorStatus switch {
		null => "",
		{ State: ExtensionState.Building } => "Building",
		{ State: ExtensionState.Failed } s => "Failed",
		{ ToolCount: 1 } => "1 tool",
		var s => $"{s.ToolCount} tools"
	};

	public string EditorMessage => EditorStatus is { State: ExtensionState.Failed, Message: { } message } ? message : "";
	public bool HasEditorMessage => EditorMessage.Length > 0;

	[RelayCommand]
	private Task SetEnabled(bool enabled) => m_owner.SetEnabledAsync(this, enabled);

	[RelayCommand]
	private Task Recompile() => m_owner.RecompileAsync([Id]);

	[RelayCommand]
	private Task UseLocalFolder() => m_owner.PickLocalFolderAsync(this);

	[RelayCommand]
	private Task UseRepository() => m_owner.SetOverrideAsync(Id, "");

	[RelayCommand]
	private Task Remove() => m_owner.RemoveAsync(this);

	[RelayCommand]
	private void OpenFolder() {
		var folder = IsLocal ? Info.Override : Info.Source;
		if (Directory.Exists(folder)) System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = folder, UseShellExecute = true });
	}
}

/**
 * @brief View model for the Extensions settings page
 *
 * Lists every extension in the project except host extensions (`host:` URLs) and the game itself,
 * required ones first, then by name. Every change goes through ExtensionReload::RunAsync, which shows
 * progress and rebuilds; `Busy` blocks a second change meanwhile.
 * @mainthread
 * @ingroup editor_workspace
 */
public sealed partial class ExtensionsViewModel : ObservableObject {
	private static readonly HashSet<string> s_protected = [Ext.Editor];

	[ObservableProperty] private string m_newUrl = string.Empty;
	[ObservableProperty] private string m_newVersion = string.Empty;
	[ObservableProperty] private bool m_busy;

	public ObservableCollection<ExtensionCardViewModel> Cards { get; } = [];
	public bool IsEmpty => Cards.Count == 0;

	public ExtensionsViewModel() {
		EditorExtensionManager.Instance.StatusChanged += () => Dispatcher.UIThread.Post(Refresh);
	}

	/**
	 * @brief Whether an extension is protected
	 * @param id Extension id
	 * @return True for Ext.Editor
	 */
	public bool IsProtected(string id) => s_protected.Contains(id);

	private static readonly HashSet<string> s_expanded = [];

	/**
	 * @brief Whether a card was left expanded
	 * @param id Extension id
	 * @return True if expanded
	 */
	public bool IsExpanded(string id) => s_expanded.Contains(id);

	/**
	 * @brief Remembers a card's expanded state
	 * @param id       Extension id
	 * @param expanded New state
	 */
	public void SetExpanded(string id, bool expanded) {
		if (expanded) s_expanded.Add(id);
		else s_expanded.Remove(id);
	}

	public void Refresh() {
		var infos = ExtensionList.Read();
		Cards.Clear();
		var extensions = infos.Where(i => !i.Url.StartsWith("host:", StringComparison.Ordinal) && !ExtensionList.IsProjectOwn(i.Url));
		foreach (var info in extensions.OrderByDescending(i => i.Required).ThenBy(i => i.Name))
			Cards.Add(new ExtensionCardViewModel(info, EditorExtensionManager.Instance.StatusOf(info.Id), this));
		OnPropertyChanged(nameof(IsEmpty));
	}

	/**
	 * @brief Runs one change through ExtensionReload with a progress title, then refreshes
	 * @param title  Progress title, e.g. "Enable toast-fmod"
	 * @param work   The command; returns false on failure
	 * @param builds Extensions whose build output to show; empty for none
	 * @return Completes when the reload finishes
	 */
	private async Task Run(string title, Func<bool> work, IReadOnlyList<ExtensionInfo>? builds = null) {
		if (Busy) return;
		Busy = true;
		try {
			await ExtensionReload.RunAsync(title, work, builds ?? []);
		} finally {
			Busy = false;
			Refresh();
		}
	}

	[RelayCommand]
	private Task Add() {
		var url = NewUrl.Trim();
		if (url.Length == 0) return Task.CompletedTask;
		var version = NewVersion.Trim();
		return Run($"Add {url}", () => ExtensionCommands.Add(url, version)).ContinueWith(_ => Dispatcher.UIThread.Post(() => {
			NewUrl = string.Empty;
			NewVersion = string.Empty;
		}));
	}

	[RelayCommand]
	public Task RecompileAll() => RecompileAsync([]);

	/**
	 * @brief Rebuilds some extensions
	 * @param ids Ids to rebuild; empty for all
	 * @return Completes after the rebuild
	 */
	public Task RecompileAsync(IReadOnlyList<string> ids) {
		var builds = ids.Count == 0 ? ExtensionReload.AllBuilds() : ExtensionList.Read().Where(e => ids.Contains(e.Id)).ToList();
		return Run(ids.Count == 1 ? $"Reload {builds.FirstOrDefault()?.Name ?? ids[0]}" : "Reload extensions", () => ExtensionCommands.Recompile(ids), builds);
	}

	/**
	 * @brief Builds an extension from a local folder, or back from its repository
	 * @param id     Extension id
	 * @param folder Local folder, or "" for the repository
	 * @return Completes after the rebuild
	 */
	public Task SetOverrideAsync(string id, string folder) {
		return Run(folder.Length > 0 ? "Build from the local folder" : "Go back to the repository", () => ExtensionCommands.SetOverride(id, folder));
	}

	/**
	 * @brief Enables or disables an extension, disabling unloads all editor extensions first
	 * @param card    Card
	 * @param enabled New state
	 * @return Completes after the rebuild
	 */
	public Task SetEnabledAsync(ExtensionCardViewModel card, bool enabled) {
		if (!enabled) EditorExtensionManager.Instance.UnloadAll();
		return Run($"{(enabled ? "Enable" : "Disable")} {card.Name}", () => ExtensionCommands.SetEnabled(card.Id, enabled));
	}

	/**
	 * @brief Removes an extension from the project
	 * @param card Card
	 * @return Completes after the rebuild
	 */
	public Task RemoveAsync(ExtensionCardViewModel card) {
		// unload the editor half first its tools point into the library
		EditorExtensionManager.Instance.UnloadAll();
		return Run($"Remove {card.Name}", () => ExtensionCommands.Remove(card.Id));
	}

	/**
	 * @brief Shows a folder picker and switches the extension to build from it
	 * @param card Card
	 * @return Completes after the rebuild, or when the picker is canceled
	 */
	public async Task PickLocalFolderAsync(ExtensionCardViewModel card) {
		if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime { MainWindow: { } owner }) return;
		var folders = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions {
			Title = $"Folder of {card.Name}",
			AllowMultiple = false
		});
		if (folders.Count == 0 || folders[0].TryGetLocalPath() is not { } path) return;
		await SetOverrideAsync(card.Id, path);
	}

	[RelayCommand]
	private async Task CheckUpdates() {
		if (Busy) return;
		Busy = true;
		try {
			await Task.Run(ExtensionCommands.CheckUpdates);
		} finally {
			Busy = false;
			Refresh();
		}
	}
}
