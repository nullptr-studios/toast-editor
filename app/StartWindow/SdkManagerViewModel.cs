/**
 * @file SdkManagerViewModel.cs
 * @author Xein
 * @date 12 Dec 2026
 * @brief View model of the Manage SDKs dialog
 * @ingroup editor_start
 */

// SdkManagerViewModel.cs

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using editor.Install;

namespace editor.StartWindow;

/**
 * @brief One row in the Manage SDKs list: a released version or a custom folder
 *
 * Version rows have Version set and Folder null. Custom rows have Folder set.
 * The `Can*` / `Is*` getters drive which buttons the row shows.
 *
 * @ingroup editor_start
 */
public partial class SdkEntry : ObservableObject {
	public required string Title { get; init; }
	public required string Subtitle { get; init; }

	public Version? Version { get; init; }

	public string? Folder { get; init; }

	public bool IsCustom => Folder != null;

	[ObservableProperty] [NotifyPropertyChangedFor(nameof(CanRemove))] [NotifyPropertyChangedFor(nameof(CanDownload))]
	[NotifyPropertyChangedFor(nameof(IsDownloaded))] [NotifyPropertyChangedFor(nameof(IsNotDownloaded))]
	private bool m_isInstalled;

	[ObservableProperty] private bool m_isSelected;
	[ObservableProperty] [NotifyPropertyChangedFor(nameof(CanDownload))] private bool m_isBusy;
	[ObservableProperty] private string m_progress = "";

	public bool CanRemove => IsCustom || IsInstalled;

	public bool IsDownloaded => !IsCustom && IsInstalled;

	public bool IsNotDownloaded => !IsCustom && !IsInstalled;

	public bool CanDownload => !IsCustom && !IsInstalled && !IsBusy;
}

/**
 * @brief Drives the Manage SDKs dialog: lists versions and custom folders, downloads, selects and removes
 *
 * The list merges three sources: versions installed under SdkManager.InstallDir,
 * releases fetched from GitHub by LoadAsync(), and the custom folders from
 * SdkManager.CustomFolders. Every command ends with Rebuild(), which throws the
 * rows away and makes them again from SdkManager's state.
 *
 * Use on a version that isn't downloaded downloads it first, then selects it.
 * A failed download leaves the old selection in place and puts the error in
 * Status.
 *
 * @mainthread
 * @see SdkManager
 * @ingroup editor_start
 */
public partial class SdkManagerViewModel : ViewModelBase {
	private IReadOnlyList<SdkRelease> m_releases = [];
	private readonly bool m_live;
	private Window? m_window;

	[ObservableProperty] private string m_status = "";
	[ObservableProperty] private string m_current = "";
	[ObservableProperty] [NotifyPropertyChangedFor(nameof(HasUpdate))] private SdkRelease? m_update;

	public bool HasUpdate => Update != null;

	public ObservableCollection<SdkEntry> Entries { get; } = [];

	public SdkManagerViewModel() {
		Current = "Toast Engine v3.1.0 (axolotl)";
		Update = new SdkRelease(new Version(3, 2, 0), "toast-sdk-3.2.0-windows-x64.zip", "");
		Entries.Add(new SdkEntry { Title = "v3.2.0", Subtitle = "Not downloaded", Version = new Version(3, 2, 0) });
		Entries.Add(new SdkEntry { Title = "v3.1.0", Subtitle = "Downloaded", Version = new Version(3, 1, 0), IsInstalled = true, IsSelected = true });
		Entries.Add(new SdkEntry { Title = "v3.0.0", Subtitle = "Downloaded", Version = new Version(3, 0, 0), IsInstalled = true });
		Entries.Add(new SdkEntry { Title = "toast-engine/build", Subtitle = @"C:\Code\toast-engine\build\windows\x64\debug", Folder = @"C:\Code\toast-engine\build\windows\x64\debug" });
	}

	/**
	 * @brief Real constructor, lists what's on disk straight away; call LoadAsync() for GitHub releases
	 * @param window  The dialog, used as the folder picker's owner
	 */
	public SdkManagerViewModel(Window window) {
		m_live = true;
		m_window = window;
		Rebuild();
	}

	/**
	 * @brief Fetches the releases from GitHub and rebuilds the list, the window calls it on Opened
	 *
	 * Offline, the dialog still works with local SDKs and says so in Status.
	 *
	 * @return Task that finishes after the rebuild
	 */
	public async Task LoadAsync() {
		Status = "Fetching releases...";
		try {
			m_releases = await SdkManager.FetchReleasesAsync();
			Status = m_releases.Count == 0 ? "No published SDK releases found." : "";
		} catch (Exception e) {
			m_releases = [];
			Status = $"Could not fetch releases ({e.Message}), only the SDKs on this machine are listed.";
		}
		Rebuild();
	}

	private void Rebuild() {
		if (!m_live) return;
		Current = SdkManager.Label;

		var installed = SdkManager.Installed();
		var inUse = SdkManager.IsCustom ? null : SdkManager.CurrentVersion;
		Entries.Clear();

		foreach (var version in installed.Concat(m_releases.Select(r => r.Version)).Distinct().OrderDescending()) {
			var isInstalled = installed.Contains(version);
			Entries.Add(new SdkEntry {
				Title = $"v{version}",
				Subtitle = isInstalled ? "Downloaded" : "Not downloaded",
				Version = version,
				IsInstalled = isInstalled,
				IsSelected = version == inUse
			});
		}

		foreach (var folder in SdkManager.CustomFolders) {
			Entries.Add(new SdkEntry {
				Title = Path.GetFileName(folder.TrimEnd('\\', '/')) is { Length: > 0 } name ? name : folder,
				Subtitle = folder,
				Folder = folder,
				IsSelected = SdkManager.CustomPath is { } custom && Path.GetFullPath(folder) == custom
			});
		}

		var latest = m_releases.FirstOrDefault();
		Update = latest != null && !installed.Contains(latest.Version) ? latest : null;
	}

	/**
	 * @brief Downloads a version row's release, showing progress on the row
	 * @param entry  Version row, does nothing if its release wasn't fetched
	 * @return Task that finishes when installed
	 * @throws Exception rethrows the download error after putting it in Status
	 */
	private async Task Download(SdkEntry entry) {
		var release = m_releases.FirstOrDefault(r => r.Version == entry.Version);
		if (release is null) return;
		entry.IsBusy = true;
		try {
			await SdkManager.InstallAsync(release, new Progress<double>(p => entry.Progress = $"{p:P0}"));
		} catch (Exception e) {
			Status = $"Could not download v{release.Version}: {e.Message}";
			throw;
		} finally {
			entry.IsBusy = false;
			entry.Progress = "";
		}
	}

	/**
	 * @brief `UseCommand`: selects a row, downloading it first if needed; also runs on double-click
	 * @param entry  Row to use; ignored when null or busy
	 * @return Task that finishes after the rebuild
	 */
	[RelayCommand]
	private async Task Use(SdkEntry? entry) {
		if (entry is null || entry.IsBusy) return;
		try {
			if (entry.Folder != null) {
				if (!SdkManager.IsSdk(entry.Folder)) {
					Status = $"{entry.Folder} has no {SdkManager.EngineFile} anymore.";
					return;
				}
				SdkManager.SelectCustom(entry.Folder);
			} else if (entry.Version != null) {
				if (!entry.IsInstalled) await Download(entry);
				SdkManager.Select(entry.Version);
			}
			Status = "";
		} catch {
			// the status already says what failed
		}
		Rebuild();
	}

	/**
	 * @brief `RemoveCommand`: after a confirm, forgets a custom folder or deletes a downloaded version
	 * @param entry  Row to remove
	 * @return Task that finishes after the rebuild
	 */
	[RelayCommand]
	private async Task Remove(SdkEntry? entry) {
		if (entry is null) return;
		var what = entry.IsCustom ? $"Remove \"{entry.Title}\" from the list? The folder is not deleted." : $"Delete the downloaded SDK {entry.Title}?";
		if (!await App.Modals.ShowConfirm("Remove SDK", what)) return;

		try {
			if (entry.Folder != null) SdkManager.RemoveCustom(entry.Folder);
			else if (entry.Version != null) SdkManager.Uninstall(entry.Version);
			Status = "";
		} catch (Exception e) {
			Status = $"Could not remove {entry.Title}: {e.Message}";
		}
		Rebuild();
	}

	/**
	 * @brief `AddCustomCommand`: picks a folder with the engine binary in it and switches to it
	 *
	 * Pick the folder that directly holds `toast_engine.dll`, for example your
	 * engine checkout's `build/windows/x64/debug`. A parent folder is refused.
	 *
	 * @return Task that finishes after the rebuild
	 */
	[RelayCommand]
	private async Task AddCustom() {
		if (m_window is null) return;
		var folders = await m_window.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions {
			Title = $"Select the SDK folder (the one with {SdkManager.EngineFile})",
			AllowMultiple = false
		});
		if (folders.Count == 0) return;

		var path = folders[0].Path.LocalPath;
		if (!SdkManager.IsSdk(path)) {
			Status = $"{path} has no {SdkManager.EngineFile}, it is not an SDK.";
			return;
		}
		SdkManager.SelectCustom(path);
		Status = "";
		Rebuild();
	}

	/**
	 * @brief `UpgradeCommand`: the Upgrade button, same as Use on the newest release's row
	 * @return Task that finishes after the rebuild
	 */
	[RelayCommand]
	private async Task Upgrade() {
		var entry = Update is { } release ? Entries.FirstOrDefault(e => e.Version == release.Version) : null;
		if (entry != null) await Use(entry);
	}
}
