/**
 * @file ArtworkReimport.cs
 * @author Xein
 * @date 11 Nov 2026
 * @brief Matches a reimport's fresh outputs with the old ones so asset UIDs, and every reference to them, survive
 * @ingroup editor_assets
 */

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace editor.Assets.Importers;

/**
 * @brief What to do with an old output the reimport no longer produced
 * @ingroup editor_assets
 */
internal enum MissingAssetAction { Keep/**< Leave the old file as it is. */, Replace/**< Swap in a new output, keeping the old UID. */, Delete/**< Delete the old file and its meta. */ }

/**
 * @brief The user's answer for one missing asset in the reimport review window
 * @param Action       What to do
 * @param Replacement  New output to use, for Replace
 * @return The record
 * @ingroup editor_assets
 */
internal sealed record MissingAssetResolution(MissingAssetAction Action, ReimportAsset? Replacement = null);

/**
 * @brief An old or newly generated asset during a reimport
 * @param Uid    Asset UID
 * @param Path   Real path (staging path for new ones)
 * @param Name   File name
 * @param Type   Asset type from its meta
 * @param Label  Path shown to the user, relative to the staging folder for new ones
 * @return The record
 * @ingroup editor_assets
 */
internal sealed record ReimportAsset(string Uid, string Path, string Name, string Type, string Label);

/**
 * @brief Reconciles a staged reimport with the assets the previous import produced
 *
 * Importers make up fresh UIDs every run. If those reached the project,
 * every scene and material pointing at the old assets would break. So the
 * constructor pairs each new output with an old one, and Apply() installs
 * the new content under the old UID.
 *
 * Outputs are processed in dependency order (textures, then `.tmat` and
 * `.tvox`, then `.tnode`), so by the time a material or prefab is compared,
 * the UIDs inside it already point at the old ones. Pairing is tried with
 * stricter rules first; see the constructor.
 *
 * Apply() checks nothing changed under it and installs every file or none:
 * on failure the backups go back, and if even that fails the backups stay
 * in the staging folder (AggregateException).
 *
 * @ingroup editor_assets
 */
internal sealed class ArtworkReimport {
	internal static readonly StringComparer PathComparer =
		OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

	private static readonly Regex s_nodeUid = new(
		@"^(m_uid|m_parent) @\S+ = ([A-Za-z0-9_-]{11})(?=\r?$)", RegexOptions.Multiline);
	private readonly List<Match> m_matches = [];
	private readonly Dictionary<ReimportAsset, (DateTime Asset, DateTime Meta)> m_originalTimes;
	private readonly string m_destDir;

	/**
	 * @brief A pairing of an old asset with a new output
	 * @param Old          Old asset (its UID is kept)
	 * @param New          New staged output
	 * @param SameContent  The bytes are equal, so the old file can just stay or move
	 * @param Destination  Final path: the old path, or the old folder with the new name when only the name changed
	 * @return The record
	 */
	private sealed record Match(ReimportAsset Old, ReimportAsset New, bool SameContent, string Destination);

	/**
	 * @brief Builds the plan: pairs, added outputs and missing old assets; touches only staged files (it rewrites UIDs inside them)
	 * @param previous   Outputs of the last import
	 * @param generated  Staged outputs (uid, path)
	 * @param stageDest  Staging folder that mirrors the destination
	 * @param destDir    Real destination folder
	 */
	public ArtworkReimport(IReadOnlyList<ArtworkOutput> previous, IReadOnlyList<(string Uid, string Path)> generated,
		string stageDest, string destDir) {
		// Load both sides and hash the old files once.
		m_destDir = destDir;
		var old = previous.Select(output => ReadAsset(output.Uid, ProjectContext.Resolve(output.Uri), output.Name,
			output.Uri)).ToList();
		var fresh = generated.Select(output => ReadAsset(output.Uid, output.Path, Path.GetFileName(output.Path),
			Path.GetRelativePath(stageDest, output.Path))).OrderBy(asset => asset.Label, PathComparer).ToList();
		var storedHashes = previous.ToDictionary(asset => asset.Uid, asset => asset.Hash);
		m_originalTimes = old.ToDictionary(asset => asset, asset => LastWriteTimes(asset.Path));
		var oldHashes = old.ToDictionary(asset => asset, asset => File.Exists(asset.Path) ? CompareHash(asset.Path) : null);
		var uidMap = new Dictionary<string, string>();

		// One dependency level at a time. Before comparing a level, rewrite the
		// new UIDs inside its files to the old UIDs matched so far, so a
		// material that only changed because its texture got a new UID hashes
		// the same as before.
		foreach (var group in fresh.GroupBy(asset => DependencyOrder(asset.Path)).OrderBy(group => group.Key)) {
			foreach (var asset in group) RemapReferences(asset.Path, uidMap);
			var hashes = group.ToDictionary(asset => asset, asset => CompareHash(asset.Path));

			bool SameName(ReimportAsset previousAsset, ReimportAsset generatedAsset) =>
				string.Equals(previousAsset.Name, generatedAsset.Name, StringComparison.OrdinalIgnoreCase);

			bool SamePath(ReimportAsset previousAsset, ReimportAsset generatedAsset) =>
				PathComparer.Equals(previousAsset.Path, GeneratedDestination(generatedAsset));

			bool SameHash(ReimportAsset previousAsset, ReimportAsset generatedAsset) =>
				oldHashes[previousAsset] == hashes[generatedAsset] ||
				storedHashes[previousAsset.Uid] == hashes[generatedAsset];

			void MatchAssets(Func<ReimportAsset, ReimportAsset, bool> predicate) {
				foreach (var asset in group) {
					if (uidMap.ContainsKey(asset.Uid)) continue;
					var candidates = old.Where(candidate => candidate.Type == asset.Type && predicate(candidate, asset));
					var match = candidates.FirstOrDefault(candidate => SamePath(candidate, asset)) ??
						candidates.FirstOrDefault();
					if (match is null) continue;
					old.Remove(match);
					uidMap.Add(asset.Uid, match.Uid);

					var sameContent = SameHash(match, asset) && File.Exists(match.Path);
					var rename = SameHash(match, asset) &&
						!string.Equals(match.Name, asset.Name, StringComparison.Ordinal);
					var destination = rename ? Path.Combine(Path.GetDirectoryName(match.Path)!, asset.Name) : match.Path;
					m_matches.Add(new Match(match, asset, sameContent, destination));
				}
			}

			// Passes from strict to loose; an asset matched in one pass is out of
			// the later ones. Types must always agree.
			// 1 same content and path, 2 same content and name, 3 same content,
			// 4 same path (content changed), 5 same name.
			MatchAssets((previousAsset, generatedAsset) => SameHash(previousAsset, generatedAsset) &&
				SamePath(previousAsset, generatedAsset));
			MatchAssets((previousAsset, generatedAsset) => SameHash(previousAsset, generatedAsset) &&
				SameName(previousAsset, generatedAsset));
			MatchAssets(SameHash);
			MatchAssets(SamePath);
			MatchAssets(SameName);
		}

		Added = fresh.Where(asset => !uidMap.ContainsKey(asset.Uid)).ToList();
		Missing = old;
	}

	public IReadOnlyList<ReimportAsset> Added { get; }
	public IReadOnlyList<ReimportAsset> Missing { get; }
	public int ModifiedCount => m_matches.Count(match => !match.SameContent ||
		!string.Equals(match.Old.Path, match.Destination, StringComparison.Ordinal));

	/**
	 * @brief Installs the plan into the project
	 * @param decisions  Answer per missing asset UID; every Missing entry needs one
	 * @param stageRoot  Staging root, used for backups
	 * @param log        Log sink
	 * @return The outputs now in the project, with their kept UIDs
	 * @throws IOException                When an asset changed during the review or a target already exists
	 * @throws AggregateException         When rolling back failed too; backups stay in @p stageRoot
	 * @throws InvalidOperationException  When a replacement has the wrong type or was already used
	 */
	public IReadOnlyList<ArtworkOutput> Apply(IReadOnlyDictionary<string, MissingAssetResolution> decisions,
		string stageRoot, Action<string> log) {
		// Turn the user's answers into more pairs (Replace) or removals (Delete).
		var matches = new List<Match>(m_matches);
		var added = new List<ReimportAsset>(Added);
		var removed = new List<ReimportAsset>();
		var replacements = new Dictionary<string, string>();
		foreach (var asset in Missing) {
			var resolution = decisions[asset.Uid];
			if (resolution.Action == MissingAssetAction.Keep) continue;
			if (resolution.Action == MissingAssetAction.Delete) {
				removed.Add(asset);
				continue;
			}

			var replacement = resolution.Replacement!;
			if (asset.Type != replacement.Type || !added.Remove(replacement))
				throw new InvalidOperationException($"Invalid replacement for {asset.Label}.");
			replacements.Add(replacement.Uid, asset.Uid);
			var destination = Path.Combine(Path.GetDirectoryName(asset.Path)!, replacement.Name);
			matches.Add(new Match(asset, replacement, false, destination));
		}

		// A replacement keeps the missing asset's UID, so references to the
		// replacement inside other new files are rewritten to it.
		foreach (var asset in matches.Select(match => match.New).Concat(added))
			RemapReferences(asset.Path, replacements);

		// Plan the file moves. Unchanged and unmoved: nothing to do. Same
		// content, new name: move the old file. Changed: install the new file
		// with the old identity in its meta, and move its thumbnail over.
		var placements = new List<(string From, string To)>();
		var outputs = new List<ArtworkOutput>();
		var thumbnails = new List<(string From, string To)>();
		foreach (var match in matches) {
			var previous = VerifyUnchanged(match.Old);

			var sameContent = match.SameContent && (replacements.Count == 0 ||
				CompareHash(match.New.Path) == CompareHash(match.Old.Path));
			if (sameContent && string.Equals(match.Old.Path, match.Destination, StringComparison.Ordinal)) {
				outputs.Add(DescribeDestination(match.Old.Uid, match.New, match.Destination));
				continue;
			}

			var source = match.New.Path;
			if (sameContent) {
				placements.Add((match.Old.Path, match.Destination));
				placements.Add((match.Old.Path + ".meta", match.Destination + ".meta"));
			} else {
				MetaFile.ReuseIdentity(source, previous);
				placements.Add((source, match.Destination));
				placements.Add((source + ".meta", match.Destination + ".meta"));
				thumbnails.Add((match.New.Uid, match.Old.Uid));
			}

			removed.Add(match.Old);
			outputs.Add(DescribeDestination(match.Old.Uid, match.New, match.Destination));
		}

		foreach (var asset in added) {
			var target = GeneratedDestination(asset);
			placements.Add((asset.Path, target));
			placements.Add((asset.Path + ".meta", target + ".meta"));
			outputs.Add(DescribeDestination(asset.Uid, asset, target));
		}

		// Last check before touching the project, then the all-or-nothing copy,
		// then thumbnails (best effort).
		foreach (var asset in removed) VerifyUnchanged(asset);

		PlaceFiles(placements, removed.SelectMany(asset => new[] { asset.Path, asset.Path + ".meta" }), stageRoot);
		foreach (var (from, to) in thumbnails) {
			if (from == to) continue;
			var thumbnail = ArtworkImport.ThumbnailPath(from);
			var target = ArtworkImport.ThumbnailPath(to);
			try {
				AssetDatabase.TryDelete(target);
				if (File.Exists(thumbnail)) File.Move(thumbnail, target);
			} catch (IOException ex) {
				log($"Could not update thumbnail for {to}: {ex.Message}");
			} catch (UnauthorizedAccessException ex) {
				log($"Could not update thumbnail for {to}: {ex.Message}");
			}
		}

		foreach (var asset in Missing.Where(asset => decisions[asset.Uid].Action == MissingAssetAction.Delete))
			AssetDatabase.TryDelete(ArtworkImport.ThumbnailPath(asset.Uid));
		return outputs;
	}

	/**
	 * @brief Moves the files to remove into backups, copies every placement, and rolls back on any failure
	 * @param placements  (from, to) copies; a from that is being removed is read from its backup
	 * @param removals    Files that go away (and may be overwritten)
	 * @param stageRoot   Folder for backups
	 * @throws IOException         When a target exists and isn't being removed, or two placements share a target
	 * @throws AggregateException  When the rollback failed
	 */
	private static void PlaceFiles(IReadOnlyList<(string From, string To)> placements,
		IEnumerable<string> removals, string stageRoot) {
		// Refuse up front to overwrite anything that isn't being replaced.
		var existing = removals.Where(File.Exists).ToHashSet(PathComparer);
		var destinations = new HashSet<string>(PathComparer);
		foreach (var (_, to) in placements) {
			if (!destinations.Add(to) || (File.Exists(to) && !existing.Contains(to)) || Directory.Exists(to))
				throw new IOException($"Reimport would overwrite an asset at {ProjectContext.ToVirtual(to) ?? to}.");
		}

		var backups = new Dictionary<string, string>(PathComparer);
		var installed = new List<string>();
		try {
			foreach (var path in existing) {
				var backup = Path.Combine(stageRoot, $"backup-{backups.Count}");
				File.Move(path, backup);
				backups.Add(path, backup);
			}

			foreach (var (from, to) in placements) {
				Directory.CreateDirectory(Path.GetDirectoryName(to)!);
				using var input = File.OpenRead(backups.GetValueOrDefault(from, from));
				using var output = File.Open(to, FileMode.CreateNew, FileAccess.Write);
				installed.Add(to);
				input.CopyTo(output);
			}
		} catch (Exception failure) {
			// Undo: delete what was installed, put the backups back.
			try {
				foreach (var path in installed) {
					File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
					File.Delete(path);
				}
				foreach (var (path, backup) in backups) File.Move(backup, path);
			} catch (Exception restoreFailure) {
				throw new AggregateException($"Could not restore reimport files. Backups are in {stageRoot}.",
					failure, restoreFailure);
			}

			throw;
		}
	}

	/**
	 * @brief Where a new output lands: the same relative path under the destination
	 * @param asset  New output
	 * @return Real path
	 */
	private string GeneratedDestination(ReimportAsset asset) => Path.Combine(m_destDir, asset.Label);

	/**
	 * @fn LastWriteTimes(string path)
	 * @brief Write times of a file and its meta
	 * @param path  Asset path
	 * @return Both UTC times
	 */
	private static (DateTime Asset, DateTime Meta) LastWriteTimes(string path) =>
		(File.GetLastWriteTimeUtc(path), File.GetLastWriteTimeUtc(path + ".meta"));

	/**
	 * @brief Throws if an old asset was edited, or its meta replaced, since the plan was made
	 * @param asset  Old asset
	 * @return Its current header
	 * @throws IOException  When it changed
	 */
	private MetaHeader VerifyUnchanged(ReimportAsset asset) {
		var header = MetaFile.ReadHeader(asset.Path);
		if (header?.Uid != asset.Uid || LastWriteTimes(asset.Path) != m_originalTimes[asset])
			throw new IOException($"Asset changed during reimport: {asset.Label}.");
		return header;
	}

	/**
	 * @brief Builds a ReimportAsset, reading the type from the meta
	 * @param uid    UID
	 * @param path   Real path
	 * @param name   File name
	 * @param label  Display path
	 * @return The asset
	 * @throws IOException  When the meta is missing
	 */
	private static ReimportAsset ReadAsset(string uid, string path, string name, string label) =>
		new(uid, path, name, MetaFile.ReadHeader(path)?.Type ??
			throw new IOException($"Missing asset metadata for {label}."), label);

	/**
	 * @brief Output record for the result
	 * @param uid          UID it ends up with
	 * @param generated    New output (hash and name come from it)
	 * @param destination  Final real path
	 * @return The record
	 */
	private static ArtworkOutput DescribeDestination(string uid, ReimportAsset generated, string destination) =>
		new(uid, generated.Name, AssetDatabase.ComputeHash(generated.Path),
			ProjectContext.ToVirtual(destination) ?? destination);

	/**
	 * @brief Processing level: 0 leaf assets, 1 `.tmat`/`.tvox`, 2 `.tnode`; hard-coded, so other referencing types
	 * aren't remapped in order
	 * @param path  File
	 * @return Level
	 */
	private static int DependencyOrder(string path) => Path.GetExtension(path).ToLowerInvariant() switch {
		".tnode" => 2,
		".tmat" or ".tvox" => 1,
		_ => 0
	};

	/**
	 * @brief Content hash for comparing old and new outputs
	 *
	 * For `.tnode` files the node UIDs are replaced by their order of
	 * appearance before hashing, because the importer gives every node a new
	 * UID each run.
	 *
	 * @param path  File
	 * @return `sha256:<hex>` style hash
	 */
	private static string CompareHash(string path) {
		if (!path.EndsWith(".tnode", StringComparison.OrdinalIgnoreCase)) return AssetDatabase.ComputeHash(path);

		var text = File.ReadAllText(path).ReplaceLineEndings("\n");
		var ids = new Dictionary<string, int>();
		foreach (System.Text.RegularExpressions.Match match in s_nodeUid.Matches(text))
			if (match.Groups[1].Value == "m_uid") ids.TryAdd(match.Groups[2].Value, ids.Count);
		text = s_nodeUid.Replace(text, match => ids.TryGetValue(match.Groups[2].Value, out var index)
			? match.Groups[1].Value + " = " + index
			: match.Value);
		return "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
	}

	/**
	 * @brief Rewrites asset UIDs inside a staged file
	 *
	 * `.tnode` and `.tmat` are text, so it's a plain string replace.
	 * `.tvox` stores one palette UID as 8 raw bytes at offset 16: little-endian
	 * in the file, engine (big-endian) encoding as text, hence the byte
	 * shuffling. Other formats aren't touched.
	 *
	 * @param path    Staged file
	 * @param uidMap  New UID to old UID
	 */
	private static void RemapReferences(string path, IReadOnlyDictionary<string, string> uidMap) {
		if (uidMap.Count == 0) return;
		switch (Path.GetExtension(path).ToLowerInvariant()) {
			case ".tnode":
			case ".tmat": {
				var original = File.ReadAllText(path);
				var updated = original;
				foreach (var (from, to) in uidMap)
					updated = updated.Replace(from, to, StringComparison.Ordinal);
				if (updated != original) File.WriteAllText(path, updated);
				break;
			}
			case ".tvox": {
				const int paletteOffset = 16;
				using var stream = File.Open(path, FileMode.Open, FileAccess.ReadWrite);
				Span<byte> uidBytes = stackalloc byte[8];
				stream.Position = paletteOffset;
				stream.ReadExactly(uidBytes);
				var uid = UidGenerator.EncodeNative(BinaryPrimitives.ReadUInt64LittleEndian(uidBytes));
				if (!uidMap.TryGetValue(uid, out var target) || uid == target) break;
				var nativeBytes = Convert.FromBase64String(target.Replace('-', '+').Replace('_', '/') + "=");
				BinaryPrimitives.WriteUInt64LittleEndian(uidBytes, BinaryPrimitives.ReadUInt64BigEndian(nativeBytes));
				stream.Position = paletteOffset;
				stream.Write(uidBytes);
				break;
			}
		}
	}
}
