/**
 * @file AutosaveService.cs
 * @author Xein
 * @date 05 Jul 2026
 * @brief Periodic autosave of dirty workspaces and assets into `cache://autosaves/`, and recovery on open
 * @ingroup editor_workspace
 */

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using editor.Assets;
using editor.Assets.Types;
using editor.Components.Modals;
using editor.Engine;
using Lucide.Avalonia;

namespace editor.Workspace;

/**
 * @brief Something AutosaveService can save: a workspace tab or an asset editor document
 * @ingroup editor_workspace
 */
public interface IAutosavable {
	bool IsAutosaveDirty { get; }
	string? AutosaveFileName { get; }

	/**
	 * @brief Writes the current state to @p virtualPath
	 * @param virtualPath Target, e.g. `cache://autosaves/3f2a….node`
	 * @return Completes when written
	 */
	Task WriteAutosaveAsync(string virtualPath);
}

/**
 * @brief Timer that autosaves every dirty IAutosavable
 *
 * Settings, re-read on every tick:
 * - `editor.autosave.enabled` (default true)
 * - `editor.autosave.interval_seconds` (default 60, clamped to 10..3600)
 *
 * Autosaves go to `cache://autosaves/<uid><ext>` and never touch the real file. A normal save, or
 * "Don't Save" on close, deletes the autosave. When an asset is opened, TryRecoverAsync() compares the
 * autosave's write time with `modified_at` in the asset's .meta and asks to recover if the autosave is newer.
 * @mainthread
 * @ingroup editor_workspace
 */
public sealed class AutosaveService {
	private const string AutosaveDir = "cache://autosaves/";
	private const string EnabledKey = "editor.autosave.enabled";
	private const string IntervalKey = "editor.autosave.interval_seconds";

	private readonly Func<IEnumerable<IAutosavable>> m_sources;
	private readonly DispatcherTimer m_timer;
	private bool m_running;

	/**
	 * @brief Starts the timer
	 * @param sources Callback listing everything that can be autosaved right now
	 */
	public AutosaveService(Func<IEnumerable<IAutosavable>> sources) {
		m_sources = sources;
		m_timer = new DispatcherTimer { Interval = CurrentInterval() };
		m_timer.Tick += async (_, _) => {
			m_timer.Interval = CurrentInterval();
			if (ToastSettings.Flag(EnabledKey, true)) await RequestAutosave();
		};
		m_timer.Start();
	}

	private static TimeSpan CurrentInterval() {
		return TimeSpan.FromSeconds(Math.Clamp(ToastSettings.Number(IntervalKey, 60), 10, 3600));
	}

	public void Stop() {
		m_timer.Stop();
	}

	/**
	 * @brief Autosaves every dirty source now, does nothing if a run is already going
	 *
	 * A failing source is logged as a warning and doesn't stop the others.
	 * @return Completes when all sources are written
	 */
	public async Task RequestAutosave() {
		if (m_running) return;
		m_running = true;
		try {
			Directory.CreateDirectory(ProjectContext.Resolve(AutosaveDir));
			foreach (var source in m_sources()) {
				if (!source.IsAutosaveDirty || source.AutosaveFileName is not { } name) continue;
				try {
					await source.WriteAutosaveAsync(VirtualPath(name));
				} catch (Exception e) {
					Log.Warn($"Autosave of '{name}' failed: {e.Message}");
				}
			}
		} finally {
			m_running = false;
		}
	}

	/**
	 * @brief Builds the autosave's virtual path
	 * @param fileName File name, e.g. `<uid>.node`
	 * @return `cache://autosaves/<fileName>`
	 */
	public static string VirtualPath(string fileName) {
		return AutosaveDir + fileName;
	}

	/**
	 * @brief Resolves an asset's autosave to a disk path
	 * @param uid Asset uid
	 * @param ext Extension with dot
	 * @return Absolute path
	 */
	public static string RealPath(string uid, string ext) {
		return ProjectContext.Resolve(VirtualPath(uid + ext));
	}

	/**
	 * @brief Drops the autosave for an asset; called after saves and "Don't Save", errors are swallowed
	 * @param uid Asset uid; null or empty does nothing
	 * @param ext Extension with dot; null or empty does nothing
	 */
	public static void Delete(string? uid, string? ext) {
		if (string.IsNullOrEmpty(uid) || string.IsNullOrEmpty(ext)) return;
		try {
			var path = RealPath(uid, ext);
			if (File.Exists(path)) File.Delete(path);
		} catch {
			// ignored
		}
	}

	/**
	 * @brief Checks for an autosave newer than the asset's .meta `modified_at` and asks whether to recover it
	 *
	 * Shows a "Recover Autosave" dialog with Recover / Discard. Discard (or closing the dialog) deletes the
	 * autosave. A stale autosave (older than the asset) is deleted silently.
	 * @param uid         Asset uid
	 * @param virtualPath Asset path, used for the extension, the .meta and the dialog text
	 * @return Disk path of the autosave to load instead of the asset, or null to open the asset normally
	 */
	public static async Task<string?> TryRecoverAsync(string uid, string virtualPath) {
		var ext = AssetTypeRegistry.GetExtension(virtualPath);
		var autosavePath = RealPath(uid, ext);
		if (!File.Exists(autosavePath)) return null;

		var assetTime = DateTime.MinValue;
		if (MetaFile.ReadHeader(ProjectContext.Resolve(virtualPath))?.ModifiedAt is { } modified &&
		    DateTime.TryParse(modified, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
			assetTime = parsed.ToUniversalTime();

		// the asset was saved after the autosave
		if (File.GetLastWriteTimeUtc(autosavePath) <= assetTime) {
			Delete(uid, ext);
			return null;
		}

		if (App.MainWindow is not { } owner) return null;

		// dark-theme brush lookup for the dialog's accent color
		static IBrush? Brush(string key) {
			if (Application.Current?.Resources.TryGetResource(key, ThemeVariant.Dark, out var r) == true)
				return r as IBrush;
			return null;
		}

		var recover = await new MessageModal(new ModalConfig(
			"Recover Autosave",
			$"'{Path.GetFileName(virtualPath)}' has autosaved changes newer than the file. Recover them?",
			ModalButtons.OkCancel,
			LucideIconKind.FileClock,
			Brush("Orange"),
			"Recover",
			CancelLabel: "Discard",
			OkIcon: LucideIconKind.ClockFading
		)).ShowDialog<bool?>(owner);

		if (recover is not true) {
			Delete(uid, ext);
			return null;
		}

		return autosavePath;
	}
}
