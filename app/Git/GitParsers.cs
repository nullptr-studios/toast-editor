/**
 * @file GitParsers.cs
 * @author Xein
 * @date 10 Oct 2026
 * @brief Parsers for git's machine output: porcelain v2 status, LFS lock JSON, author lists and uid greps
 * @ingroup editor_git
 */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace editor.Git;

/**
 * @brief Parsed `git status`: branch info and the list of changes
 * @param Branch   Branch, ahead/behind and upstream
 * @param Changes  Changes with absolute paths
 * @return Positional record (doxygen reads it as a constructor)
 * @ingroup editor_git
 */
public sealed record GitStatusSnapshot(GitBranchInfo Branch, IReadOnlyList<GitChange> Changes);

/**
 * @brief Pure functions that turn git output into models, no I/O except the uid reader you pass to PairMoves
 * @threadsafe Stateless.
 * @ingroup editor_git
 */
public static class GitParsers {
	/**
	 * @brief Parses `git status --porcelain=v2 -z --branch`
	 *
	 * @code
	 * var snap = GitParsers.ParseStatus(result.Output, repoRoot);
	 * // snap.Branch.Name == "main", snap.Changes[0].Unstaged == GitFileStatus.Modified
	 * @endcode
	 *
	 * @param output    Raw NUL-separated output
	 * @param repoRoot  Repo root, to make paths absolute
	 * @return Branch info and changes
	 */
	public static GitStatusSnapshot ParseStatus(string output, string repoRoot) {
		// With -z every record ends in NUL and paths are never quoted. The first
		// character says the record kind: '#' header, '1' ordinary change,
		// '2' rename/copy (its original path is the *next* NUL token, so we
		// consume it), 'u' unmerged, '?' untracked. Ignored ('!') and anything
		// else is skipped. Paths are split off with a field limit so spaces
		// in names survive.
		var changes = new List<GitChange>();
		var head = "";
		var ahead = 0;
		var behind = 0;
		var hasUpstream = false;

		var tokens = output.Split('\0');
		for (var i = 0; i < tokens.Length; i++) {
			var token = tokens[i];
			if (token.Length < 2) continue;

			switch (token[0]) {
				case '#':
					ParseHeader(token, ref head, ref ahead, ref behind, ref hasUpstream);
					break;
				case '1': {
					// 1 XY sub mH mI mW hH hI path
					var parts = token.Split(' ', 9);
					if (parts.Length < 9) break;
					changes.Add(new GitChange(Abs(repoRoot, parts[8]), MapCode(parts[1][0]), MapCode(parts[1][1])));
					break;
				}
				case '2': {
					// 2 XY sub mH mI mW hH hI Xscore path \0 origPath
					var parts = token.Split(' ', 10);
					var orig = i + 1 < tokens.Length ? tokens[++i] : null;
					if (parts.Length < 10) break;
					changes.Add(new GitChange(Abs(repoRoot, parts[9]), MapCode(parts[1][0]), MapCode(parts[1][1]),
						orig is null ? null : Abs(repoRoot, orig)));
					break;
				}
				case 'u': {
					// u XY sub m1 m2 m3 mW h1 h2 h3 path
					var parts = token.Split(' ', 11);
					if (parts.Length < 11) break;
					changes.Add(new GitChange(Abs(repoRoot, parts[10]), GitFileStatus.None, GitFileStatus.Modified));
					break;
				}
				case '?':
					changes.Add(new GitChange(Abs(repoRoot, token[2..]), GitFileStatus.None, GitFileStatus.Untracked));
					break;
			}
		}

		return new GitStatusSnapshot(new GitBranchInfo(head, ahead, behind, hasUpstream), changes);
	}

	/**
	 * @brief Reads one branch header line: head, upstream, or ahead/behind
	 * @param token        Header line
	 * @param head         Branch name; a detached HEAD becomes "HEAD (detached)"
	 * @param ahead        Commits ahead of upstream
	 * @param behind       Commits behind upstream
	 * @param hasUpstream  Set when a `branch.upstream` line is present
	 */
	private static void ParseHeader(string token, ref string head, ref int ahead, ref int behind,
		ref bool hasUpstream) {
		if (token.StartsWith("# branch.head ", StringComparison.Ordinal)) {
			head = token["# branch.head ".Length..];
			if (head == "(detached)") head = "HEAD (detached)";
		} else if (token.StartsWith("# branch.upstream ", StringComparison.Ordinal)) {
			hasUpstream = true;
		} else if (token.StartsWith("# branch.ab ", StringComparison.Ordinal)) {
			// # branch.ab +1 -2
			var parts = token.Split(' ');
			if (parts.Length >= 4) {
				int.TryParse(parts[2].TrimStart('+'), out ahead);
				int.TryParse(parts[3].TrimStart('-'), out behind);
			}
		}
	}

	/**
	 * @brief Maps one XY status letter to our status; type changes and unmerged count as Modified, copies as Moved
	 * @param c  Letter
	 * @return Status; `.` (unchanged) gives None
	 */
	private static GitFileStatus MapCode(char c) {
		return c switch {
			'A' => GitFileStatus.Added,
			'M' or 'T' or 'U' => GitFileStatus.Modified,
			'D' => GitFileStatus.Deleted,
			'R' or 'C' => GitFileStatus.Moved,
			_ => GitFileStatus.None
		};
	}

	/**
	 * @brief Repo-relative git path to an absolute OS path
	 * @param repoRoot  Repo root
	 * @param relative  Path with `/` separators
	 * @return Absolute path
	 */
	public static string Abs(string repoRoot, string relative) {
		return Path.GetFullPath(Path.Combine(repoRoot, relative.Replace('/', Path.DirectorySeparatorChar)));
	}

	/**
	 * @brief Absolute OS path to a repo-relative git path
	 * @param repoRoot  Repo root
	 * @param absolute  Absolute path
	 * @return Path with `/` separators, e.g. `assets/hero.png`
	 */
	public static string Rel(string repoRoot, string absolute) {
		return Path.GetRelativePath(repoRoot, absolute).Replace(Path.DirectorySeparatorChar, '/');
	}

	/**
	 * @brief Parses `git lfs locks --json`, with or without `--verify`
	 *
	 * Without `--verify` git-lfs prints an array, and we guess ownership by
	 * comparing the owner name with `user.name`. With `--verify` it prints
	 * `{"ours": [...], "theirs": [...]}`, which is exact.
	 *
	 * @param json         Output
	 * @param repoRoot     Repo root
	 * @param currentUser  `user.name`, for the array form
	 * @return Locks; entries without a path are skipped, throws JsonException on bad JSON
	 */
	public static List<GitLock> ParseLocks(string json, string repoRoot, string? currentUser) {
		var result = new List<GitLock>();
		if (string.IsNullOrWhiteSpace(json)) return result;

		using var doc = JsonDocument.Parse(json);
		var root = doc.RootElement;
		if (root.ValueKind == JsonValueKind.Array) {
			foreach (var item in root.EnumerateArray()) {
				var owner = OwnerName(item);
				AddLock(result, item, repoRoot, owner, currentUser is not null && owner == currentUser);
			}
		} else if (root.ValueKind == JsonValueKind.Object) {
			if (root.TryGetProperty("ours", out var ours) && ours.ValueKind == JsonValueKind.Array)
				foreach (var item in ours.EnumerateArray())
					AddLock(result, item, repoRoot, OwnerName(item), true);
			if (root.TryGetProperty("theirs", out var theirs) && theirs.ValueKind == JsonValueKind.Array)
				foreach (var item in theirs.EnumerateArray())
					AddLock(result, item, repoRoot, OwnerName(item), false);
		}

		return result;
	}

	/**
	 * @brief Reads `owner.name` of a lock
	 * @param item  Lock JSON
	 * @return Name, or "" when missing
	 */
	private static string OwnerName(JsonElement item) {
		return item.TryGetProperty("owner", out var owner) && owner.TryGetProperty("name", out var name)
			? name.GetString() ?? ""
			: "";
	}

	/**
	 * @brief Adds one lock from JSON (`path`, `id`, `locked_at`)
	 * @param list      Target
	 * @param item      Lock JSON
	 * @param repoRoot  Repo root
	 * @param owner     Owner name
	 * @param mine      Owned by the current user
	 */
	private static void AddLock(List<GitLock> list, JsonElement item, string repoRoot, string owner, bool mine) {
		if (!item.TryGetProperty("path", out var path) || path.GetString() is not { Length: > 0 } rel) return;
		var id = item.TryGetProperty("id", out var idElement) ? idElement.ToString() : "";
		var lockedAt = DateTime.MinValue;
		if (item.TryGetProperty("locked_at", out var at) && at.GetString() is { } text)
			DateTime.TryParse(text, null, System.Globalization.DateTimeStyles.AdjustToUniversal, out lockedAt);
		list.Add(new GitLock(id, Abs(repoRoot, rel), owner, mine, lockedAt));
	}

	/**
	 * @brief Parses `git log --format=%an%x09%ae` into a lookup from name (and from email) to email
	 * @param output  Tab-separated lines, newest first; the first email seen for a name wins
	 * @return Case-insensitive map
	 */
	public static Dictionary<string, string> ParseAuthors(string output) {
		var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries)) {
			var parts = line.TrimEnd('\r').Split('\t');
			if (parts.Length < 2 || parts[0].Length == 0 || parts[1].Length == 0) continue;
			map.TryAdd(parts[0], parts[1]);
			map.TryAdd(parts[1], parts[1]);
		}

		return map;
	}

	/**
	 * @brief Finds the email of a lock owner
	 *
	 * Lock owners are server account names (on GitHub, the login), which often
	 * differ from commit author names. So after an exact name match we try
	 * each email's local part, also the bit after `+` in GitHub noreply
	 * addresses like `12345+login@users.noreply.github.com`.
	 *
	 * @param authors  Map from ParseAuthors
	 * @param owner    Lock owner name
	 * @return Email, or null
	 */
	public static string? FindEmail(IReadOnlyDictionary<string, string> authors, string owner) {
		if (owner.Length == 0) return null;
		if (authors.TryGetValue(owner, out var byName)) return byName;

		foreach (var email in authors.Values) {
			var local = email.Split('@')[0];
			var plus = local.IndexOf('+');
			if (plus >= 0) local = local[(plus + 1)..];
			if (string.Equals(local, owner, StringComparison.OrdinalIgnoreCase)) return email;
		}

		return null;
	}

	private static readonly Regex s_grepUid = new(@"^HEAD:(?<path>.+?):\d+:uid\s*=\s*""?(?<uid>[^""\s]+)""?\s*$",
		RegexOptions.Compiled);

	/**
	 * @brief Parses uid lines from `git grep` on HEAD
	 * @param output  Grep output
	 * @return Repo-relative `.meta` path to uid
	 */
	public static Dictionary<string, string> ParseGrepUids(string output) {
		var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries)) {
			var match = s_grepUid.Match(line.TrimEnd('\r'));
			if (match.Success) map[match.Groups["path"].Value] = match.Groups["uid"].Value;
		}

		return map;
	}

	/**
	 * @brief Promotes new `.meta` files whose uid matches a deleted one, and their asset files, to Moved
	 * @param changes     Changes from ParseStatus
	 * @param oldUids     Deleted `.meta` path to uid, from ParseGrepUids
	 * @param readNewUid  Reads the uid of a `.meta` on disk
	 * @return A new list; the deleted entries are kept as they are
	 */
	public static List<GitChange> PairMoves(IReadOnlyList<GitChange> changes, IReadOnlyDictionary<string, string> oldUids,
		Func<string, string?> readNewUid) {
		// Pass 1: every new (untracked or staged-added) .meta whose uid was
		// deleted elsewhere becomes Moved. Pass 2: the asset next to each such
		// .meta (same path without ".meta") gets promoted too, but only if it
		// is itself new, so an edited asset keeps its Modified state.
		var byOldUid = new Dictionary<string, string>();
		foreach (var kv in oldUids) byOldUid[kv.Value] = kv.Key;

		var result = new List<GitChange>(changes);
		var index = result.Select((c, i) => (c.Path, i)).ToDictionary(t => t.Path, t => t.i);
		var movedMetas = new HashSet<string>();

		for (var i = 0; i < result.Count; i++) {
			var change = result[i];
			if (!change.Path.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)) continue;
			var isNew = change.Unstaged == GitFileStatus.Untracked || (change.Staged & GitFileStatus.Added) != 0;
			if (!isNew) continue;
			var uid = readNewUid(change.Path);
			if (uid is null || !byOldUid.ContainsKey(uid)) continue;

			result[i] = Promote(change);
			movedMetas.Add(change.Path);
		}

		foreach (var meta in movedMetas) {
			var asset = meta[..^".meta".Length];
			if (!index.TryGetValue(asset, out var i)) continue;
			var change = result[i];
			if (change.Unstaged == GitFileStatus.Untracked || (change.Staged & GitFileStatus.Added) != 0)
				result[i] = Promote(change);
		}

		return result;
	}

	/**
	 * @brief Turns staged Added into Moved and unstaged Untracked into Moved
	 * @param change  Change
	 * @return Promoted copy
	 */
	private static GitChange Promote(GitChange change) {
		var staged = (change.Staged & GitFileStatus.Added) != 0 ? GitFileStatus.Moved : change.Staged;
		var unstaged = change.Unstaged == GitFileStatus.Untracked ? GitFileStatus.Moved : change.Unstaged;
		return change with { Staged = staged, Unstaged = unstaged };
	}
}
