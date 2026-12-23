/**
 * @file GitModels.cs
 * @author Xein
 * @date 10 Oct 2026
 * @brief Data types of the git integration: file status, changes, locks, branch info and command results
 * @ingroup editor_git
 */

using System;

namespace editor.Git;

/**
 * @brief What happened to a file; flags, because a folder or a file plus its `.meta` can combine several
 * @ingroup editor_git
 */
[Flags]
public enum GitFileStatus {
	None = 0,
	Added = 1,
	Modified = 2,
	Moved = 4,
	Untracked = 8,
	Deleted = 16
}

/**
 * @brief One changed file, with its staged (index) and unstaged (working tree) states
 * @param Path      Absolute path
 * @param Staged    State in the index
 * @param Unstaged  State in the working tree
 * @param OldPath   Original path of a rename git detected, else null
 * @return Positional record (doxygen reads it as a constructor)
 * @ingroup editor_git
 */
public sealed record GitChange(string Path, GitFileStatus Staged, GitFileStatus Unstaged, string? OldPath = null) {
	public bool HasStaged => Staged != GitFileStatus.None;
	public bool HasUnstaged => Unstaged != GitFileStatus.None;

	public GitFileStatus Display => Strongest(Staged | Unstaged);

	/**
	 * @brief Picks the one flag of `status` that wins in a badge (Moved, then Added, Modified, Untracked, Deleted), or None
	 */
	public static GitFileStatus Strongest(GitFileStatus status) {
		if ((status & GitFileStatus.Moved) != 0) return GitFileStatus.Moved;
		if ((status & GitFileStatus.Added) != 0) return GitFileStatus.Added;
		if ((status & GitFileStatus.Modified) != 0) return GitFileStatus.Modified;
		if ((status & GitFileStatus.Untracked) != 0) return GitFileStatus.Untracked;
		if ((status & GitFileStatus.Deleted) != 0) return GitFileStatus.Deleted;
		return GitFileStatus.None;
	}
}

/**
 * @brief A git-lfs lock held on the server
 * @param Id         Server lock id ("" if the server didn't send one)
 * @param Path       Absolute path of the locked file
 * @param Owner      Server account name of the holder
 * @param OwnedByMe  Held by the current user
 * @param LockedAt   When it was taken, UTC; MinValue if unknown
 * @return Positional record (doxygen reads it as a constructor)
 * @ingroup editor_git
 */
public sealed record GitLock(string Id, string Path, string Owner, bool OwnedByMe, DateTime LockedAt);

/**
 * @brief Current branch and how far it is from its upstream
 * @param Name         Branch name, or "HEAD (detached)"
 * @param Ahead        Local commits not pushed
 * @param Behind       Remote commits not pulled (as of the last fetch)
 * @param HasUpstream  A tracking branch is set; push sets one when missing
 * @return Positional record (doxygen reads it as a constructor)
 * @ingroup editor_git
 */
public sealed record GitBranchInfo(string Name, int Ahead, int Behind, bool HasUpstream) {
	public static readonly GitBranchInfo None = new("", 0, 0, false);
}

/**
 * @brief Outcome of locking or releasing many files at once
 * @param Locked      Files that succeeded
 * @param Failed      Files that failed
 * @param FirstError  Message of the first failure, or null
 * @return Positional record (doxygen reads it as a constructor)
 * @ingroup editor_git
 */
public sealed record LockManyResult(int Locked, int Failed, string? FirstError) {
	public int Unlocked => Locked;
}

/**
 * @brief Exit code and output of one git command
 * @param ExitCode  Process exit code; -1 when git didn't start, timed out or was canceled
 * @param Output    Standard output
 * @param Error     Standard error, or our own message for -1
 * @return Positional record (doxygen reads it as a constructor)
 * @ingroup editor_git
 */
public readonly record struct GitResult(int ExitCode, string Output, string Error) {
	public bool Ok => ExitCode == 0;

	public string Message {
		get {
			var text = string.IsNullOrWhiteSpace(Error) ? Output : Error;
			return text.Trim();
		}
	}
}
