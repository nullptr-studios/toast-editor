/**
 * @file ArtworkImport.cs
 * @author Xein
 * @date 25 Oct 2026
 * @brief Runs an importer for one artwork file, first import or reimport
 * @ingroup editor_assets
 */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using editor.Components.Modals;

namespace editor.Assets.Importers;

/**
 * @brief One asset an artwork file produced, as remembered for the next reimport
 * @param Uid   Asset UID
 * @param Name  File name
 * @param Hash  Content hash, or null when it couldn't be read
 * @param Uri   Virtual path
 * @return The record
 * @ingroup editor_assets
 */
public sealed record ArtworkOutput(string Uid, string Name, string? Hash, string Uri);

/**
 * @brief Import entry point that handles both first imports and reimports
 * @ingroup editor_assets
 * @see ArtworkReimport
 */
public static class ArtworkImport {
	/**
	 * @brief Imports @p realSource into @p destDir
	 *
	 * A first import writes straight into the destination. A reimport
	 * writes into a staging folder under `cache://import_staging/`, matches
	 * the new outputs with the old ones (ArtworkReimport), and, when some old
	 * outputs have no match, asks the user what to do with each in the
	 * reimport review window before anything in the project changes.
	 *
	 * @param importer       Importer to run
	 * @param realSource     Source file
	 * @param sourceVirtual  Its virtual path
	 * @param destDir        Real destination folder
	 * @param previous       Outputs of the last import; empty for a first import
	 * @param log            Log line sink
	 * @param progress       0 to 1 progress sink, or null
	 * @return The outputs now in the project, or null when the user canceled the review
	 */
	public static async Task<IReadOnlyList<ArtworkOutput>?> RunAsync(
		IAssetImporter importer, string realSource, string sourceVirtual, string destDir,
		IReadOnlyList<ArtworkOutput> previous, Action<string> log, Action<double>? progress = null) {
		// First import: nothing to reconcile, write in place.
		if (previous.Count == 0) {
			var produced = await Generate(importer, realSource, new ImportContext {
				DestDir = destDir, SourceVirtualPath = sourceVirtual
			}, log, progress);
			return produced.Select(p => Describe(p.Uid, p.Path)).ToList();
		}

		// Reimport: stage into a throwaway folder named like the destination so
		// importers that check ImportContext.AlreadyNamed() behave the same.
		var stageRoot = Path.Combine(ProjectContext.CachePath, "import_staging", Guid.NewGuid().ToString("N"));
		var stageDest = Path.Combine(stageRoot, new DirectoryInfo(destDir).Name);
		Directory.CreateDirectory(stageDest);
		IReadOnlyList<(string Uid, string Path)> producedInStage = [];
		IReadOnlyList<ArtworkOutput>? applied = null;
		var preserveStage = false;
		try {
			producedInStage = await Generate(importer, realSource, new ImportContext {
				DestDir = stageDest, SourceVirtualPath = sourceVirtual, IsStaging = true
			}, log, progress);
			var plan = new ArtworkReimport(previous, producedInStage, stageDest, destDir);
			IReadOnlyDictionary<string, MissingAssetResolution> decisions = new Dictionary<string, MissingAssetResolution>();
			if (plan.Missing.Count > 0) {
				var owner = ModalService.FindActiveWindow();
				var reviewed = owner is null ? null
					: await new ReimportReviewWindow(sourceVirtual, plan.ModifiedCount, plan.Added, plan.Missing)
						.ShowDialog<IReadOnlyDictionary<string, MissingAssetResolution>?>(owner);
				if (reviewed is null) {
					log($"Skipped {sourceVirtual}");
					return null;
				}
				decisions = reviewed;
			}

			applied = plan.Apply(decisions, stageRoot, log);
			return applied;
		} catch (AggregateException) {
			preserveStage = true;
			throw;
		} finally {
			// Drop thumbnails of staged outputs that didn't make it into the
			// project. A partly failed apply (AggregateException) keeps the
			// staging folder so nothing the user had is lost.
			var previousUids = previous.Select(p => p.Uid).ToHashSet();
			if (applied is not null) previousUids.UnionWith(applied.Select(p => p.Uid));
			foreach (var (uid, _) in producedInStage)
				if (!previousUids.Contains(uid))
					AssetDatabase.TryDelete(ThumbnailPath(uid));

			if (!preserveStage) {
				try {
					AssetDatabase.DeleteDirectory(stageRoot);
				} catch (IOException ex) {
					log($"Could not clean up reimport staging files: {ex.Message}");
				} catch (UnauthorizedAccessException ex) {
					log($"Could not clean up reimport staging files: {ex.Message}");
				}
			}
		}
	}

	/**
	 * @brief Runs the importer and collects what it wrote through MetaFile.Capture()
	 * @param importer    Importer
	 * @param realSource  Source file
	 * @param context     Destination
	 * @param log         Log sink
	 * @param progress    Progress sink
	 * @return (uid, path) per output; the last write wins when a path was written twice
	 * @throws IOException  When a meta was written for a file that doesn't exist
	 */
	private static async Task<IReadOnlyList<(string Uid, string Path)>> Generate(
		IAssetImporter importer, string realSource, ImportContext context, Action<string> log,
		Action<double>? progress) {
		var writes = new List<(string Uid, string Path)>();
		using (MetaFile.Capture(writes))
			await importer.Import(realSource, context, log, progress);

		var produced = writes.GroupBy(w => w.Path, ArtworkReimport.PathComparer).Select(group => group.Last()).ToList();
		foreach (var output in produced)
			if (!File.Exists(output.Path))
				throw new IOException($"Import did not generate {Path.GetFileName(output.Path)}.");
		return produced;
	}

	/**
	 * @brief Output record for a file in the project
	 * @param uid   UID
	 * @param path  Real path
	 * @return The record
	 */
	private static ArtworkOutput Describe(string uid, string path) {
		return new ArtworkOutput(uid, Path.GetFileName(path), AssetDatabase.ComputeHash(path),
			ProjectContext.ToVirtual(path) ?? path);
	}

	/**
	 * @brief Cached thumbnail of an asset
	 * @param uid  UID
	 * @return Real path of `cache://thumbnails/<uid>.png`
	 */
	internal static string ThumbnailPath(string uid) => ProjectContext.Resolve($"cache://thumbnails/{uid}.png");
}
