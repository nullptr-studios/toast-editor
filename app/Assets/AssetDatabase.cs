/**
 * @file AssetDatabase.cs
 * @author Xein
 * @date 06 Jun 2026
 * @brief Project-level asset upkeep: hashes, artwork records, validation on open, relocation and reimport
 * @ingroup editor_assets
 */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using editor.Assets.Importers;
using editor.Assets.Types;
using editor.Components.Modals;
using editor.Engine;
using Lucide.Avalonia;

namespace editor.Assets;

/**
 * @brief Front door for the asset database, on top of AssetStore and the `.meta` files
 *
 * The `.meta` sidecars are the truth; AssetStore is a cache rebuilt from
 * them. This class adds the workflows: hashing artwork sources, recording
 * which assets an artwork produced, and ValidateProject(), which runs when
 * a project opens and asks the user about missing or changed files.
 *
 * The dialogs need the UI thread, so the async workflows must run there.
 *
 * @ingroup editor_assets
 * @see editor_assets
 */
public static class AssetDatabase {
	private static IReadOnlyDictionary<string, string> s_assetTypes => AssetTypeRegistry.ExtensionTypes;

	public static event Action? ReloadedDatabase;

	/**
	 * @brief SHA-256 of a file
	 * @param realPath  File
	 * @return `sha256:<lowercase hex>`
	 */
	public static string ComputeHash(string realPath) {
		using var stream = File.OpenRead(realPath);
		var hash = SHA256.HashData(stream);
		return "sha256:" + Convert.ToHexString(hash).ToLowerInvariant();
	}

	/**
	 * @brief Whether an artwork source was last imported with this hash
	 * @param sourceVirtualPath  Source
	 * @param hash               Current hash
	 * @return True when unchanged
	 */
	public static bool IsUpToDate(string sourceVirtualPath, string hash) {
		AssetStore.Sync();
		return AssetStore.ArtworkByUri(sourceVirtualPath)?.Hash == hash;
	}

	/**
	 * @brief Records a finished import: the source, its hash and the assets it produced
	 * @param sourceVirtualPath  Artwork source
	 * @param hash               Source hash at import time
	 * @param artworkOutputs     Produced assets
	 */
	public static void UpdateArtworkDatabase(
		string sourceVirtualPath, string hash, IEnumerable<ArtworkOutput> artworkOutputs) {
		AssetStore.Sync();
		var id = AssetStore.UpsertArtwork(sourceVirtualPath);
		foreach (var output in artworkOutputs)
			AssetStore.SetOutputInfo(output.Uid, output.Name, output.Hash, id);
		AssetStore.SetArtworkHash(sourceVirtualPath, hash);
	}

	/**
	 * @brief Fills in the hash of artwork records that have none (older projects)
	 * @param log  Optional log sink
	 */
	public static void SyncArtworkHashes(Action<string>? log = null) {
		AssetStore.Sync();
		var count = 0;
		foreach (var artwork in AssetStore.AllArtwork().Where(a => a.Hash is null)) {
			var real = ProjectContext.Resolve(artwork.Uri);
			if (!File.Exists(real)) continue; // external imports name a source that is not on the project
			AssetStore.SetArtworkHash(artwork.Uri, ComputeHash(real));
			count++;
		}

		if (count > 0) log?.Invoke($"Hashed {count} artwork file(s)");
	}

	/**
	 * @brief Assets an artwork source produced last time
	 * @param sourceVirtualPath  Source
	 * @return Outputs, empty when never imported
	 */
	public static IReadOnlyList<ArtworkOutput> GetArtworkOutputs(string sourceVirtualPath) {
		AssetStore.Sync();
		return AssetStore.OutputsOf(sourceVirtualPath)
			.Select(a => new ArtworkOutput(a.Uid, a.OutputName ?? Path.GetFileName(a.Path), a.OutputHash, a.Virtual))
			.ToList();
	}

	/**
	 * @brief Resyncs the cache from the `.meta` files, regenerates the Lua stubs, and reloads the engine's asset manifest
	 *
	 * Called after anything that adds, moves or deletes assets. The original
	 * author's note: if there's a database bug, it's most likely here.
	 *
	 * @param notifyListeners  Raise #ReloadedDatabase afterwards
	 */
	public static void RebuildAssetDatabase(bool notifyListeners = true) {
		AssetStore.Sync();

		UIBindStubGenerator.Generate();

		if (ToastEngine.IsEngineReady)
			ToastEngine.ReloadManifest();

		DataSchemaStubGenerator.Generate();

		if (notifyListeners) ReloadedDatabase?.Invoke();
	}

	public static void Reset() { }

	/**
	 * @brief Looks up an asset by UID
	 * @param uid          Asset UID
	 * @param virtualPath  Receives its virtual path, or ""
	 * @param type         Receives its type, or ""
	 * @return True when found
	 */
	public static bool TryResolve(string uid, out string virtualPath, out string type) {
		if (AssetStore.ByUid(uid) is { } record) {
			virtualPath = record.Virtual;
			type = record.Type;
			return true;
		}

		virtualPath = "";
		type = "";
		return false;
	}

	/**
	 * @brief The project-open check: add missing metas, find moved or missing assets and artwork, and offer to reimport changed artwork
	 * @param log  Optional log sink (the loader window)
	 * @return Completes when every question was answered
	 * @mainthread
	 */
	public static async Task ValidateProject(Action<string>? log = null) {
		log ??= _ => { };
		GenerateMissingMetas(log);
		RebuildAssetDatabase();
		await RelocateMissingAssets(log);
		await RelocateMissingArtwork(log);
		SyncArtworkHashes(log);
		await CheckArtworkChanges(log);
		RebuildAssetDatabase();
	}

	/**
	 * @brief Writes a `.meta` with a fresh UID for every typed file that lacks one, in the database roots and core
	 * @param log Optional log sink
	 * @return How many metas were written
	 */
	public static int GenerateMissingMetas(Action<string>? log = null) {
		var created = 0;
		var roots = ProjectContext.DatabaseRoots.Append(ProjectContext.CorePath);
		foreach (var root in roots) {
			if (!Directory.Exists(root)) continue;
			foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)) {
				var ext = AssetTypeRegistry.GetExtension(Path.GetFileName(file));
				if (!s_assetTypes.TryGetValue(ext, out var type)) continue;
				if (File.Exists(file + ".meta")) continue;

				MetaFile.Write(file, new MetaHeader { Uid = UidGenerator.Generate(), Type = type });
				log?.Invoke($"Generated .meta for {ProjectContext.ToVirtual(file) ?? file}");
				created++;
			}
		}
		return created;
	}

	private static bool s_catchingUp;

	/**
	 * @brief Picks up files added or removed outside the editor (Explorer, git, another tool) while it ran
	 *
	 * Metas were only written by the project-open check, so a file copied in later had no uid and the browser
	 * couldn't show it until the project was reopened. The main window calls this when it's activated; the walk
	 * runs off the UI thread and the database is only rebuilt when something changed.
	 * @return Completes when done
	 * @mainthread
	 */
	public static async Task CatchUpExternalChanges() {
		if (s_catchingUp || !ProjectContext.IsInitialized) return;
		s_catchingUp = true;
		try {
			var changed = await Task.Run(() => GenerateMissingMetas() > 0 | AssetStore.Sync());
			if (changed) RebuildAssetDatabase();
		} finally {
			s_catchingUp = false;
		}
	}

	/**
	 * @brief Renders a thumbnail for every asset whose type has one and whose `cache/thumbnails/<uid>.png` is missing
	 *
	 * Files whose thumbnail needs the engine before it's ready are skipped
	 * quietly; other failures are logged as warnings.
	 *
	 * @param log  Optional log sink
	 */
	public static void GenerateMissingThumbnails(Action<string>? log = null) {
		var roots = ProjectContext.AllRoots;
		foreach (var root in roots) {
			if (!Directory.Exists(root)) continue;
			foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)) {
				if (Path.GetExtension(file).Equals(".meta", StringComparison.OrdinalIgnoreCase)) continue;

				var ext = AssetTypeRegistry.GetExtension(Path.GetFileName(file));
				if (!s_assetTypes.TryGetValue(ext, out _)) continue;
				var definition = AssetTypeRegistry.ByExtension(ext);
				if (definition is not { HasThumbnail: true }) continue;

				var header = MetaFile.ReadHeader(file);
				if (header is null) continue;

				var thumbPath = ProjectContext.Resolve($"cache://thumbnails/{header.Uid}.png");
				if (File.Exists(thumbPath)) continue;

				try {
					definition.GenerateThumbnail(file, header.Uid);
					log?.Invoke($"Generated thumbnail for {ProjectContext.ToVirtual(file) ?? file}");
				} catch (EngineNotReadyException) {
					// made after the engine started
				} catch (Exception e) {
					log?.Invoke($"warning: could not generate a thumbnail for {ProjectContext.ToVirtual(file) ?? file}: {e.Message}");
				}
			}
		}
	}

	/**
	 * @brief Handles database rows whose file is gone
	 *
	 * If the UID's `.meta` now sits elsewhere, the file was moved and the
	 * rebuild picks it up. Otherwise the user can relocate (pick the file,
	 * the old meta moves next to it and the UID survives), discard (delete
	 * the meta; "Discard All" applies to the rest), or skip.
	 *
	 * @param log  Log sink
	 * @return Completes when done
	 * @mainthread
	 */
	public static async Task RelocateMissingAssets(Action<string> log) {
		var changed = false;
		var discardAll = false;

		// UID -> where its .meta is now.
		var current = ScanCurrentAssets();

		foreach (var row in AssetStore.ListAll()) {
			var uid = row.Uid;
			var virtualPath = row.Virtual;
			if (!AssetStore.IsTrackedScheme(row.Db)) continue;
			// core files are dropped by next sync so nothing to relocate
			if (row.IsCore) continue;

			var realPath = ProjectContext.Resolve(virtualPath);
			if (File.Exists(realPath)) continue;

			if (current.TryGetValue(uid, out var moved) && moved != virtualPath &&
			    File.Exists(ProjectContext.Resolve(moved))) {
				log($"Moved file: {virtualPath} -> {moved}");
				changed = true; // rebuild rewrites the database
				continue;
			}

			// file and meta both gone: it was deleted (or moved with its meta out of the project), not lost. The
			// rebuild drops the stale row; asking to relocate it came back on every open
			if (!File.Exists(realPath + ".meta")) {
				log($"Deleted: {virtualPath}");
				changed = true;
				continue;
			}

			// Really missing: ask, unless "Discard All" was chosen earlier.
			log($"Missing file: {virtualPath}");

			if (discardAll) {
				TryDelete(realPath + ".meta");
				changed = true;
				log($"Discarded {virtualPath}");
				continue;
			}

			var result = await ShowRelocateModal(
				"Missing file",
				$"File {virtualPath} could not be found, do you wish to relocate?",
				"assets://",
				Path.GetExtension(realPath));

			switch (result.Decision) {
				case RelocateDecision.Relocate:
					if (RelocateMeta(realPath, result.PickedPath!, uid, row.Type, log))
						changed = true;
					break;
				case RelocateDecision.Discard:
					if (result.AppliedToAll) discardAll = true;
					TryDelete(realPath + ".meta");
					changed = true;
					log($"Discarded {virtualPath}");
					break;
				case RelocateDecision.Skip:
					log($"Skipped {virtualPath}");
					break;
			}
		}

		if (changed) RebuildAssetDatabase();
	}

	/**
	 * @brief Handles artwork sources that are gone; relocating repoints every produced asset's meta at the new source,
	 * discarding drops the artwork record and keeps the assets
	 * @param log  Log sink
	 * @return Completes when done
	 * @mainthread
	 */
	public static async Task RelocateMissingArtwork(Action<string> log) {
		var changed = false;
		var discardAll = false;

		// artwork without a hash counts as unchanged
		foreach (var artwork in AssetStore.AllArtwork().Where(a => a.Hash is not null)) {
			var sourceVirtual = artwork.Uri;
			var realPath = ProjectContext.Resolve(sourceVirtual);
			if (File.Exists(realPath)) continue;

			log($"Missing artwork: {sourceVirtual}");

			if (discardAll) {
				AssetStore.DeleteArtwork(sourceVirtual);
				changed = true;
				log($"Removed link {sourceVirtual}");
				continue;
			}

			var result = await ShowRelocateModal(
				"Missing artwork",
				$"Artwork file {sourceVirtual} could not be found, do you wish to relocate?",
				"artwork://",
				Path.GetExtension(realPath));

			switch (result.Decision) {
				case RelocateDecision.Relocate:
					var newVirtual = ProjectContext.ToVirtual(result.PickedPath!);
					if (newVirtual is null) {
						log($"error: {result.PickedPath} is outside the project, cannot relocate");
						break;
					}

					// repoint every asset generated from this artwork at the new source, then move the artwork
					// onto the new uri
					RepointArtworkSource(sourceVirtual, newVirtual, log);
					AssetStore.RenameArtwork(sourceVirtual, newVirtual);
					changed = true;
					log($"Relocated artwork {sourceVirtual} -> {newVirtual}");
					break;
				case RelocateDecision.Discard:
					if (result.AppliedToAll) discardAll = true;
					AssetStore.DeleteArtwork(sourceVirtual);
					changed = true;
					log($"Removed link {sourceVirtual}");
					break;
				case RelocateDecision.Skip:
					log($"Skipped {sourceVirtual}");
					break;
			}
		}

		if (changed) RebuildAssetDatabase();
	}

	/**
	 * @brief Asks about every artwork source whose hash changed since import: reimport (Ok), accept the new hash without importing (Don't import), or ask again next time (Skip)
	 * @param log  Log sink
	 * @return Completes when done
	 * @mainthread
	 */
	public static async Task CheckArtworkChanges(Action<string> log) {
		var reimported = false;

		foreach (var artwork in AssetStore.AllArtwork().Where(a => a.Hash is not null)) {
			var sourceVirtual = artwork.Uri;
			var realPath = ProjectContext.Resolve(sourceVirtual);
			if (!File.Exists(realPath)) continue; // missing files are handled by RelocateMissingArtwork

			var hash = ComputeHash(realPath);
			if (artwork.Hash == hash) continue;

			log($"Artwork changed: {sourceVirtual}");
			var (choice, _) = await ShowChoiceEx(new ModalConfig(
				"Artwork changed",
				$"{sourceVirtual} changed since it was imported. Reimport it?",
				ModalButtons.OkNoCancel,
				LucideIconKind.FileExclamationPoint,
				Application.Current!.TryGetResource("Yellow", null, out var r) ? r as SolidColorBrush : null,
				"Ok",
				"Don't import",
				"Skip",
				LucideIconKind.RefreshCw,
				LucideIconKind.X,
				LucideIconKind.SkipForward));

			// skip leaves the old hash so it asks again next time
			if (choice is null) continue;
			if (choice == false) {
				AssetStore.SetArtworkHash(sourceVirtual, hash);
				continue;
			}

			await Reimport(sourceVirtual, log);
			reimported = true;
		}

		if (reimported) RebuildAssetDatabase();
	}

	/**
	 * @brief Reimports an artwork source with the importer and settings stored in its outputs' metas, into the folder they're in now
	 *
	 * Does nothing (with a log line) when the source was never imported, is
	 * missing, or no importer takes it. The asset database isn't rebuilt
	 * here; callers do that.
	 *
	 * @param sourceVirtualPath  Artwork source
	 * @param log                Log sink
	 * @param progress           Optional progress sink
	 * @return Completes when done
	 */
	public static async Task Reimport(
		string sourceVirtualPath, Action<string> log,
		Action<double>? progress = null) {
		// Need a previous import and the source file.
		var previous = GetArtworkOutputs(sourceVirtualPath);
		if (previous.Count == 0) {
			log($"No import record for {sourceVirtualPath}");
			return;
		}

		var realSource = ProjectContext.Resolve(sourceVirtualPath);
		if (!File.Exists(realSource)) {
			log($"Source missing: {sourceVirtualPath}");
			return;
		}

		// Same importer type as last time if it still takes the file, else any
		// importer that does; then restore its saved settings.
		var (destDir, importType, settingsJson) = LocateOutputs(previous, realSource);

		var importers = ImporterRegistry.CreateAll();
		var importer = importers.OfType<EngineImporter>().FirstOrDefault(i => i.TypeName == importType && i.CanHandle(realSource))
			?? importers.FirstOrDefault(i => i.CanHandle(realSource));
		if (importer is null) {
			log($"No importer for {sourceVirtualPath}");
			return;
		}

		(importer as EngineImporter)?.LoadSettings(settingsJson);

		log($"Reimporting {sourceVirtualPath}...");
		var sourceHash = ComputeHash(realSource);
		var outputs = await ArtworkImport.RunAsync(importer, realSource, sourceVirtualPath,
			destDir ?? ProjectContext.AssetsPath, previous, log, progress);
		if (outputs is null) return;
		UpdateArtworkDatabase(sourceVirtualPath, sourceHash, outputs);
		log("Reimport done.");
	}

	/**
	 * @brief Points a UID at a new file by moving its `.meta` next to it, or writing a fresh one with the same UID
	 * @param oldRealPath  Missing file
	 * @param newRealPath  Picked file
	 * @param uid          UID to keep
	 * @param type         Asset type
	 * @param log          Log sink
	 * @return False when the picked file is outside the project
	 */
	private static bool RelocateMeta(
		string oldRealPath, string newRealPath, string uid, string type,
		Action<string> log) {
		var newVirtual = ProjectContext.ToVirtual(newRealPath);
		if (newVirtual is null) {
			log($"error: {newRealPath} is outside the project, cannot relocate");
			return false;
		}

		var oldMeta = oldRealPath + ".meta";
		var newMeta = newRealPath + ".meta";
		Directory.CreateDirectory(Path.GetDirectoryName(newMeta)!);

		if (File.Exists(oldMeta))
			File.Move(oldMeta, newMeta, true); // keeps the UID + import settings + source
		else
			MetaFile.Write(newRealPath, new MetaHeader { Uid = uid, Type = type }); // keep the database's UID

		log($"Relocated {ProjectContext.ToVirtual(oldRealPath) ?? oldRealPath} -> {newVirtual}");
		return true;
	}

	/**
	 * @brief Rewrites the source of every `.meta` under `assets://` that came from @p oldSource
	 * @param oldSource  Old artwork path
	 * @param newSource  New artwork path
	 * @param log        Log sink
	 */
	private static void RepointArtworkSource(string oldSource, string newSource, Action<string> log) {
		if (!Directory.Exists(ProjectContext.AssetsPath)) return;
		foreach (var metaPath in MetaFile.FindAll(ProjectContext.AssetsPath)) {
			if (MetaFile.ReadHeader(metaPath)?.Source != oldSource) continue;
			if (MetaFile.UpdateSource(metaPath, newSource))
				log($"Repointed {ProjectContext.ToVirtual(metaPath[..^5]) ?? metaPath}");
		}
	}

	/**
	 * @brief Reads every `.meta` in every root
	 * @return UID to virtual asset path
	 */
	private static Dictionary<string, string> ScanCurrentAssets() {
		var current = new Dictionary<string, string>();
		var roots = ProjectContext.AllRoots;
		foreach (var root in roots) {
			if (!Directory.Exists(root)) continue;
			foreach (var metaPath in MetaFile.FindAll(root)) {
				var header = MetaFile.ReadHeader(metaPath);
				if (header is null) continue;
				var virtualPath = ProjectContext.ToVirtual(metaPath[..^5]); // strip ".meta"
				if (virtualPath is not null) current[header.Uid] = virtualPath;
			}
		}

		return current;
	}

	/**
	 * @fn LocateOutputs(IReadOnlyList<ArtworkOutput> outputs, string sourcePath)
	 * @brief Where and how an artwork was imported, read from its outputs (the one named like the source first)
	 * @param outputs     Previous outputs; must not be empty
	 * @param sourcePath  Source file
	 * @return Folder of the main output, and the import type and settings JSON from the first meta that has them
	 */
	private static (string? destDir, string? importType/**< Not a real member: part of the return tuple, which doxygen splits. */, string? settings) LocateOutputs(
		IReadOnlyList<ArtworkOutput> outputs, string sourcePath) {
		var sourceName = Path.GetFileName(sourcePath);
		var paths = outputs.OrderByDescending(output =>
			string.Equals(output.Name, sourceName, StringComparison.OrdinalIgnoreCase))
			.Select(output => ProjectContext.Resolve(output.Uri)).ToList();
		var header = paths.Select(MetaFile.ReadHeader).FirstOrDefault(h => h?.ImportType is not null);
		return (Path.GetDirectoryName(paths[0]), header?.ImportType, header?.ImportSettings);
	}

	/**
	 * @brief Deletes a file if it exists, clearing read-only first; errors are swallowed
	 * @param path  File
	 */
	public static void TryDelete(string path) {
		try {
			if (!File.Exists(path)) return;
			// git-lfs locked files are read-only, so clear that first.
			File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
			File.Delete(path);
		} catch {
			/* ignore */
		}
	}

	/**
	 * @brief Deletes a folder recursively, clearing read-only on its files first; throws on failure
	 * @param path  Folder
	 */
	public static void DeleteDirectory(string path) {
		if (!Directory.Exists(path)) return;
		foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
			File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
		Directory.Delete(path, true);
	}

	/**
	 * @brief Forgets that an asset came from an artwork source (it was deleted)
	 * @param uid  Asset UID
	 */
	public static void RemoveArtworkOutputs(string uid) {
		RemoveArtworkOutputs([uid]);
	}

	/**
	 * @brief Forgets the artwork link of several assets
	 * @param uids  Asset UIDs
	 */
	public static void RemoveArtworkOutputs(IEnumerable<string> uids) {
		AssetStore.UnlinkArtwork(uids);
	}

	/**
	 * @brief Relocate / Discard / Skip dialog; Relocate opens a file picker, and canceling the picker shows the dialog again
	 * @param title             Dialog title
	 * @param message           Dialog text
	 * @param startVirtualPath  Picker start folder
	 * @param extension         Extension to filter by
	 * @return The decision
	 */
	private static async Task<RelocateResult> ShowRelocateModal(
		string title, string message, string startVirtualPath, string extension) {
		while (true) {
			var (choice, appliedToAll) = await ShowChoiceEx(new ModalConfig(
				title,
				message,
				ModalButtons.OkNoCancel,
				LucideIconKind.FileExclamationPoint,
				Application.Current!.TryGetResource("Yellow", null, out var r) ? r as SolidColorBrush : null,
				"Relocate",
				"Discard",
				"Skip",
				LucideIconKind.Folders,
				LucideIconKind.Shredder,
				NoAllLabel: "Discard All",
				NoAllIcon: LucideIconKind.Trash2));

			switch (choice) {
				case true:
					var picked = await PickFile(title, extension, startVirtualPath);
					if (picked is null) continue; // empty pick -> reopen the popup
					return new RelocateResult(RelocateDecision.Relocate, picked, false);
				case false:
					return new RelocateResult(RelocateDecision.Discard, null, appliedToAll);
				default:
					return new RelocateResult(RelocateDecision.Skip, null, false);
			}
		}
	}

	/**
	 * @fn ShowChoiceEx(ModalConfig cfg)
	 * @brief Shows a MessageModal over the active window
	 * @param cfg  Dialog setup
	 * @return Ok true, No false, Cancel or no window null; plus whether the "all" variant was used
	 */
	private static async Task<(bool? Choice, bool AppliedToAll)> ShowChoiceEx(ModalConfig cfg) {
		var owner = ActiveWindow();
		if (owner is null) return (null, false);
		var modal = new MessageModal(cfg);
		var choice = await modal.ShowDialog<bool?>(owner);
		return (choice, modal.AppliedToAll);
	}

	/**
	 * @brief Single-file picker filtered to one extension
	 * @param title             Picker title
	 * @param extension         Extension with or without the dot; empty allows all
	 * @param startVirtualPath  Start folder
	 * @return Picked real path, or null
	 */
	private static async Task<string?> PickFile(string title, string extension, string startVirtualPath) {
		var owner = ActiveWindow();
		var top = owner is null ? null : TopLevel.GetTopLevel(owner);
		if (top is null) return null;

		IStorageFolder? start = null;
		try {
			start = await top.StorageProvider.TryGetFolderFromPathAsync(ProjectContext.Resolve(startVirtualPath));
		} catch {
			// ignore: just opens in the default location
		}

		var ext = extension.TrimStart('.');
		var fileType = string.IsNullOrEmpty(ext)
			? new FilePickerFileType("All files") { Patterns = ["*"] }
			: new FilePickerFileType(ext.ToUpperInvariant() + " file") { Patterns = ["*." + ext] };

		var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions {
			Title = title,
			AllowMultiple = false,
			SuggestedStartLocation = start,
			FileTypeFilter = [fileType]
		});

		return files.Count > 0 ? files[0].Path.LocalPath : null;
	}

	/**
	 * @brief The focused window, else any open one (the loader splash may not be active yet)
	 * @return Owner window, or null
	 */
	private static Window? ActiveWindow() {
		if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
			return desktop.Windows.FirstOrDefault(w => w.IsActive)
				?? desktop.Windows.FirstOrDefault();
		return null;
	}

	private enum RelocateDecision { Relocate/**< Point at a picked file. */, Discard/**< Forget the asset or link. */, Skip/**< Leave it for next time. */ }

	/**
	 * @brief Result of ShowRelocateModal()
	 * @param Decision      What to do
	 * @param PickedPath    Picked file for Relocate
	 * @param AppliedToAll  "Discard All" was used
	 * @return The record
	 */
	private readonly record struct RelocateResult(RelocateDecision Decision, string? PickedPath, bool AppliedToAll);
}
