/**
 * @file BakedLightingCache.cs
 * @author dario
 * @date 05 Sep 2026
 * @brief Finds and deletes baked lighting files no scene refers to anymore
 * @ingroup editor_assets
 */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace editor.Assets;

/**
 * @brief Cleanup for reflection probe (`.tprobe`) and irradiance volume (`.tsh`) bakes in the engine cache
 *
 * A bake is named after the UID of the node that owns it. A bake counts as
 * orphaned only when no `.tnode` or `.node` file under a content root
 * mentions that UID, either as the 8 raw bytes or as its text form. The
 * search is deliberately loose: a false "still used" costs some disk, a
 * false "orphaned" costs minutes of re-baking, so anything in doubt (an
 * unreadable scene, say) keeps its bake.
 *
 * @ingroup editor_assets
 */
public static class BakedLightingCache {
	/**
	 * @brief A bake file nothing refers to
	 * @param Path   Absolute file path
	 * @param Uid    Owner node UID (the file name)
	 * @param Kind   "Reflection probe" or "Irradiance volume"
	 * @param Bytes  File size
	 * @return The record
	 */
	public record OrphanedBake(string Path, string Uid, string Kind, long Bytes);

	private static readonly string[] s_sceneExtensions = [".tnode", ".node"];

	/**
	 * @brief Lists orphaned bakes; reads every scene file in the project, so it can take a while on big projects
	 * @return Orphans; empty when no project is open
	 */
	public static List<OrphanedBake> FindOrphans() {
		var orphans = new List<OrphanedBake>();
		if (!ProjectContext.IsInitialized) return orphans;

		var candidates = new List<(string Path, string Uid, string Kind)>();
		CollectBakes(System.IO.Path.Combine(ProjectContext.EngineCachePath, "probes"), "*.tprobe", "Reflection probe", candidates);
		CollectBakes(System.IO.Path.Combine(ProjectContext.EngineCachePath, "irradiance"), "*.tsh", "Irradiance volume", candidates);
		if (candidates.Count == 0) return orphans;

		// Binary scenes carry the raw 8-byte UID; a text .node file carries the
		// string instead, so both forms are searched.
		var referenced = CollectReferencedUids(candidates);

		foreach (var (path, uid, kind) in candidates) {
			if (referenced.Contains(uid)) continue;
			var size = new FileInfo(path).Length;
			orphans.Add(new OrphanedBake(path, uid, kind, size));
		}

		return orphans;
	}

	/**
	 * @fn Delete(IEnumerable<OrphanedBake> orphans)
	 * @brief Deletes bakes for good (no recycle bin)
	 * @param orphans  Files to delete, usually from FindOrphans()
	 * @return Count and bytes deleted, and the names of files that couldn't be deleted
	 */
	public static (int Deleted, long Bytes/**< Not a real member: part of the return tuple, which doxygen splits. */, List<string> Failed) Delete(IEnumerable<OrphanedBake> orphans) {
		var deleted = 0;
		long bytes = 0;
		var failed = new List<string>();

		foreach (var orphan in orphans)
			try {
				File.Delete(orphan.Path);
				deleted++;
				bytes += orphan.Bytes;
			}
			catch (Exception) {
				failed.Add(System.IO.Path.GetFileName(orphan.Path));
			}

		return (deleted, bytes, failed);
	}

	/**
	 * @brief Human-readable size with binary units, e.g. "12.5 MB"
	 * @param bytes  Size
	 * @return Text
	 */
	public static string FormatSize(long bytes) {
		return bytes switch {
			>= 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024 * 1024):0.##} GB",
			>= 1024 * 1024 => $"{bytes / (1024.0 * 1024):0.##} MB",
			>= 1024 => $"{bytes / 1024.0:0.##} KB",
			_ => $"{bytes} bytes"
		};
	}

	/**
	 * @brief Adds every bake file in a folder (not recursive)
	 * @param directory  Folder
	 * @param pattern    File pattern
	 * @param kind       Label for the dialog
	 * @param into       Receives (path, uid, kind)
	 */
	private static void CollectBakes(string directory, string pattern, string kind, List<(string, string, string)> into) {
		if (!Directory.Exists(directory)) return;

		foreach (var path in Directory.EnumerateFiles(directory, pattern, SearchOption.TopDirectoryOnly)) {
			var uid = System.IO.Path.GetFileNameWithoutExtension(path);
			if (!string.IsNullOrEmpty(uid)) into.Add((path, uid, kind));
		}
	}

	/**
	 * @brief Scans every scene file once for every candidate UID
	 *
	 * Plain byte search, O(files times candidates times size). Fine for
	 * dozens of bakes; slow with thousands.
	 *
	 * @param candidates  Bakes to look for
	 * @return UIDs some scene mentions
	 */
	private static HashSet<string> CollectReferencedUids(List<(string Path, string Uid, string Kind)> candidates) {
		var referenced = new HashSet<string>(StringComparer.Ordinal);

		var patterns = candidates
			.Select(c => (c.Uid, Bytes: TryDecodeUid(c.Uid)))
			.Where(p => p.Bytes is not null)
			.ToList();

		foreach (var root in ProjectContext.DatabaseRoots) {
			if (!Directory.Exists(root)) continue;

			foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)) {
				if (!s_sceneExtensions.Contains(System.IO.Path.GetExtension(file), StringComparer.OrdinalIgnoreCase))
					continue;

				byte[] contents;
				try {
					contents = File.ReadAllBytes(file);
				}
				catch (Exception) {
					// unreadable scene counts as referencing everything to avoid deleting bakes
					foreach (var (uid, _) in patterns) referenced.Add(uid);
					continue;
				}

				foreach (var (uid, bytes) in patterns) {
					if (referenced.Contains(uid)) continue;
					if (ContainsSequence(contents, bytes!) || ContainsText(contents, uid)) referenced.Add(uid);
				}
			}
		}

		return referenced;
	}

	/**
	 * @brief Decodes a UID back to its 8 bytes (UidGenerator.Encode() order)
	 * @param uid  UID text
	 * @return Bytes, or null if it isn't a UID
	 */
	private static byte[]? TryDecodeUid(string uid) {
		try {
			var padded = uid.Replace('-', '+').Replace('_', '/');
			padded += new string('=', (4 - (padded.Length % 4)) % 4);
			var decoded = Convert.FromBase64String(padded);
			return decoded.Length == 8 ? decoded : null;
		}
		catch (FormatException) {
			return null;
		}
	}

	/**
	 * @brief Naive byte search
	 * @param haystack  Data
	 * @param needle    Pattern
	 * @return True when found
	 */
	private static bool ContainsSequence(byte[] haystack, byte[] needle) {
		if (needle.Length == 0 || haystack.Length < needle.Length) return false;

		for (var i = 0; i <= haystack.Length - needle.Length; i++) {
			var match = true;
			for (var j = 0; j < needle.Length; j++)
				if (haystack[i + j] != needle[j]) {
					match = false;
					break;
				}

			if (match) return true;
		}

		return false;
	}

	/**
	 * @brief UTF-8 text search
	 * @param haystack  Data
	 * @param needle    Text
	 * @return True when found
	 */
	private static bool ContainsText(byte[] haystack, string needle) {
		var bytes = System.Text.Encoding.UTF8.GetBytes(needle);
		return ContainsSequence(haystack, bytes);
	}
}
