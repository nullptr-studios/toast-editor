/**
 * @file GitAttributes.cs
 * @author Xein
 * @date 10 Oct 2026
 * @brief Small `.gitattributes` reader that answers one question: is this file lockable?
 * @ingroup editor_git
 */

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace editor.Git;

/**
 * @brief Reads `lockable` and `filter=lfs` rules from `.gitattributes` so the editor knows which files to lock
 *
 * A file is lockable when the last matching rule says `lockable`, or, with
 * no lockable rule at all, when it's tracked by LFS (`filter=lfs`). So a
 * typical
 * @code{.unparsed}
 * *.png filter=lfs diff=lfs merge=lfs -text lockable
 * *.blend filter=lfs diff=lfs merge=lfs -text
 * @endcode
 * makes both PNG and Blender files lock on open.
 *
 * It's a subset of git's rules, and a few things differ:
 * - only `.git/info/attributes`, the repo root `.gitattributes` and the
 *   project folder's `.gitattributes` are read; files in other subfolders
 *   are ignored;
 * - they're applied in that order with later rules winning, so
 *   `.git/info/attributes` has the *lowest* priority here (in git it has
 *   the highest);
 * - `[attr]` macros and directory patterns (`foo/`) are skipped;
 * - matching ignores case on Windows.
 *
 * @ingroup editor_git
 */
public sealed class GitAttributes {
	/**
	 * @brief One parsed line
	 * @param BaseDir   Folder of the attributes file
	 * @param Pattern   Glob compiled to a regex
	 * @param Anchored  Pattern has a `/`, so it matches the path below BaseDir; otherwise just the file name
	 * @param Lockable  `lockable` (true), `-lockable` (false) or not mentioned
	 * @param Lfs       `filter=lfs` (true), `-filter` or another filter (false), or not mentioned
	 * @return Positional record (doxygen reads it as a constructor)
	 */
	private sealed record Rule(string BaseDir, Regex Pattern, bool Anchored, bool? Lockable, bool? Lfs);

	private readonly List<Rule> m_rules = [];
	private readonly bool m_ignoreCase = OperatingSystem.IsWindows();

	/**
	 * @brief Reads the attributes that apply to a project
	 * @param repoRoot     Repo root
	 * @param projectPath  Project folder; its `.gitattributes` is read too when it's not the root
	 * @return The rules; empty when no file exists or they can't be read
	 */
	public static GitAttributes Load(string repoRoot, string projectPath) {
		var attributes = new GitAttributes();
		var dirs = new List<string> { repoRoot };
		var project = Path.GetFullPath(projectPath);
		if (!string.Equals(project.TrimEnd(Path.DirectorySeparatorChar), repoRoot.TrimEnd(Path.DirectorySeparatorChar),
			    StringComparison.OrdinalIgnoreCase))
			dirs.Add(project);

		attributes.LoadFile(Path.Combine(repoRoot, ".git", "info", "attributes"), repoRoot);
		foreach (var dir in dirs) attributes.LoadFile(Path.Combine(dir, ".gitattributes"), dir);
		return attributes;
	}

	/**
	 * @brief Parses one file if it exists; read errors are swallowed
	 * @param path     File path
	 * @param baseDir  Folder the patterns are relative to
	 */
	private void LoadFile(string path, string baseDir) {
		try {
			if (File.Exists(path)) Parse(File.ReadAllText(path, Encoding.UTF8), baseDir);
		} catch {
			// unreadable attributes just mean nothing is lockable
		}
	}

	/**
	 * @brief Adds the rules of one file that mention `lockable` or a filter
	 * @param text     File contents
	 * @param baseDir  Folder the patterns are relative to
	 */
	private void Parse(string text, string baseDir) {
		// Per line: skip blanks, comments and macros; split on whitespace into
		// pattern + attributes; keep only lines that say something about
		// lockable or filter. A leading '/' only anchors, so it's stripped
		// before compiling, and any '/' in the pattern makes it path-matched.
		var normalizedBase = Path.GetFullPath(baseDir).TrimEnd(Path.DirectorySeparatorChar);
		foreach (var raw in text.Split('\n')) {
			var line = raw.Trim();
			if (line.Length == 0 || line[0] == '#' || line.StartsWith("[attr]", StringComparison.Ordinal)) continue;

			var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
			if (parts.Length < 2) continue;

			var pattern = parts[0];
			if (pattern.EndsWith('/')) continue; // directory patterns don't set attributes on the files inside

			bool? lockable = null;
			bool? lfs = null;
			for (var i = 1; i < parts.Length; i++) {
				switch (parts[i]) {
					case "lockable": lockable = true; break;
					case "-lockable": lockable = false; break;
					case "filter=lfs": lfs = true; break;
					case "-filter": lfs = false; break;
					default:
						if (parts[i].StartsWith("filter=", StringComparison.Ordinal)) lfs = false;
						break;
				}
			}

			if (lockable is null && lfs is null) continue;

			var anchored = pattern.TrimStart('/').Contains('/');
			var options = RegexOptions.Compiled | (m_ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None);
			m_rules.Add(new Rule(normalizedBase, new Regex("^" + GlobToRegex(pattern.TrimStart('/')) + "$", options),
				anchored, lockable, lfs));
		}
	}

	/**
	 * @brief Whether a file should be locked before editing
	 * @param absolutePath  File path
	 * @return The last matching `lockable` value, else the last `filter=lfs` value, else false
	 */
	public bool IsLockable(string absolutePath) {
		// Run every rule in order (later wins, like git). A rule only applies
		// below its own folder; anchored rules match the relative path with
		// '/' separators, the others match the bare file name.
		bool? lockable = null;
		bool? lfs = null;
		var full = Path.GetFullPath(absolutePath);
		var name = Path.GetFileName(full);

		foreach (var rule in m_rules) {
			string subject;
			if (rule.Anchored) {
				if (!full.StartsWith(rule.BaseDir + Path.DirectorySeparatorChar,
					    m_ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
					continue;
				subject = full[(rule.BaseDir.Length + 1)..].Replace(Path.DirectorySeparatorChar, '/');
			} else {
				if (!full.StartsWith(rule.BaseDir + Path.DirectorySeparatorChar,
					    m_ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
					continue;
				subject = name;
			}

			if (!rule.Pattern.IsMatch(subject)) continue;
			if (rule.Lockable is not null) lockable = rule.Lockable;
			if (rule.Lfs is not null) lfs = rule.Lfs;
		}

		return lockable ?? lfs ?? false;
	}

	/**
	 * @brief Translates a gitattributes glob to a regex body (no anchors)
	 *
	 * `*` stays within one folder, `?` is one non-slash character, `**` with a
	 * trailing `/` matches zero or more folders, a bare `**` matches
	 * anything, `[...]` and `[!...]` are character classes, `\x` escapes.
	 *
	 * @param glob  Pattern without a leading `/`
	 * @return Regex source
	 */
	private static string GlobToRegex(string glob) {
		var sb = new StringBuilder();
		for (var i = 0; i < glob.Length; i++) {
			var c = glob[i];
			switch (c) {
				case '*':
					if (i + 1 < glob.Length && glob[i + 1] == '*') {
						// "**/" matches zero or more directories, a bare "**" matches anything
						if (i + 2 < glob.Length && glob[i + 2] == '/') {
							sb.Append("(?:.*/)?");
							i += 2;
						} else {
							sb.Append(".*");
							i++;
						}
					} else {
						sb.Append("[^/]*");
					}

					break;
				case '?':
					sb.Append("[^/]");
					break;
				case '[': {
					var end = glob.IndexOf(']', i + 1);
					if (end < 0) {
						sb.Append("\\[");
					} else {
						var body = glob[(i + 1)..end];
						if (body.StartsWith('!')) body = "^" + body[1..];
						sb.Append('[').Append(body.Replace("\\", "\\\\")).Append(']');
						i = end;
					}

					break;
				}
				case '\\' when i + 1 < glob.Length:
					sb.Append(Regex.Escape(glob[++i].ToString()));
					break;
				default:
					sb.Append(Regex.Escape(c.ToString()));
					break;
			}
		}

		return sb.ToString();
	}
}
