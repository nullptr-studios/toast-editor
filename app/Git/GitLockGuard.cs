/**
 * @file GitLockGuard.cs
 * @author Xein
 * @date 10 Oct 2026
 * @brief Locks lockable files when you open them in an editor, and checks the lock again when you save
 * @ingroup editor_git
 */

using System;
using System.IO;
using System.Threading.Tasks;
using editor.Assets;
using editor.Assets.Types;
using editor.Engine;
using editor.Workspace;

namespace editor.Git;

/**
 * @brief Who holds the lock on a file an editor just opened
 * @ingroup editor_git
 */
public enum OpenLockKind {
	None,
	Mine,
	Other
}

/**
 * @brief Lock state of an opened file
 * @param Kind   Who holds it
 * @param Owner  Holder's name, or null
 * @return Positional record (doxygen reads it as a constructor)
 * @ingroup editor_git
 */
public readonly record struct OpenLockState(OpenLockKind Kind, string? Owner);

/**
 * @brief The "lock on open, check on save" policy for asset editors
 *
 * Opening a lockable file tries to lock it. Saving checks again: if someone
 * else holds the lock you get the LockedFileModal (Save As, Discard,
 * Cancel). The lock server gets at most 8 s; when it's slower, offline or
 * failing we log a warning and let you work, because losing an edit is
 * worse than a merge conflict on a binary file.
 *
 * All of this is skipped unless git is available and git-lfs is installed.
 *
 * @code
 * // in an asset editor's save command
 * var saved = await GitLockGuard.SaveAsync(uid, "assets://levels/intro.scene",
 *     path => File.WriteAllTextAsync(path, json), Reopen);
 * @endcode
 *
 * @mainthread Called from editor commands; may show modals.
 * @ingroup editor_git
 * @see GitService, LockedFileModal
 */
public static class GitLockGuard {
	private static GitService? Usable => GitService.Current is { IsAvailable: true, HasLfs: true } git ? git : null;

	private static readonly TimeSpan s_serverWait = TimeSpan.FromSeconds(8);

	/**
	 * @brief Waits for a lock call, up to 8 s
	 * @param work  The git call; it keeps running in the background after a timeout
	 * @return False when the server didn't answer in time
	 */
	private static async Task<bool> WithinAsync(Task work) {
		return await Task.WhenAny(work, Task.Delay(s_serverWait)) == work;
	}

	/**
	 * @brief AcquireOnOpenAsync without the result, for callers that only want the lock taken
	 * @param realPath  File on disk
	 * @return Task
	 */
	public static async Task LockOnOpenAsync(string realPath) {
		await AcquireOnOpenAsync(realPath);
	}

	/**
	 * @brief Locks a lockable file if nobody holds it, and reports who holds it afterwards
	 * @param realPath  File on disk
	 * @return Lock state; default (None) when not lockable, no LFS, or the lock couldn't be taken in time
	 */
	public static async Task<OpenLockState> AcquireOnOpenAsync(string realPath) {
		if (Usable is not { } git || !git.IsLockable(realPath)) return default;

		var held = git.GetLock(realPath);
		if (held is null) {
			var lockTask = git.LockAsync(realPath);
			if (!await WithinAsync(lockTask)) Log.Warn($"Git: lock server too slow, opened {Path.GetFileName(realPath)} without a lock");
			else if (!(await lockTask).Ok) Log.Warn($"Git: could not lock {Path.GetFileName(realPath)} on open ({(await lockTask).Message})");
			held = git.GetLock(realPath);
		}

		if (held is null) return default;
		return new OpenLockState(held.OwnedByMe ? OpenLockKind.Mine : OpenLockKind.Other, held.Owner);
	}

	/**
	 * @brief Decides whether a save may go ahead, asking the user when someone else holds the lock
	 * @param realPath  File on disk
	 * @return Proceed, or the user's pick from LockedFileModal
	 */
	public static async Task<LockedSaveChoice> CheckSaveAsync(string realPath) {
		// Three cases:
		// - We hold the lock (per the cached list): save.
		// - Nobody holds it: try to take it now. Slow server, failure with no
		//   lock in sight (offline), or we end up holding it: save.
		// - Someone holds it per the cache: refresh the list first (8 s max)
		//   since it may be stale. Released meanwhile: start over. Still
		//   theirs: ask the user.
		if (Usable is not { } git) return LockedSaveChoice.Proceed;

		var held = git.GetLock(realPath);
		if (held is { OwnedByMe: true }) return LockedSaveChoice.Proceed;

		if (held is null) {
			if (!git.IsLockable(realPath)) return LockedSaveChoice.Proceed;

			var lockTask = git.LockAsync(realPath);
			// a hung server keeps save disabled so never wait long
			if (!await WithinAsync(lockTask)) {
				Log.Warn($"Git: lock server too slow, saving {Path.GetFileName(realPath)} without a lock");
				return LockedSaveChoice.Proceed;
			}

			var result = await lockTask;
			if (result.Ok) return LockedSaveChoice.Proceed;

			held = git.GetLock(realPath);
			if (held is null) {
				// offline or server trouble must not block saving
				Log.Warn($"Git: could not lock {Path.GetFileName(realPath)} on save ({result.Message})");
				return LockedSaveChoice.Proceed;
			}

			if (held.OwnedByMe) return LockedSaveChoice.Proceed;
		} else {
			await WithinAsync(git.RefreshLocksAsync()); // on timeout the cached lock stands
			held = git.GetLock(realPath);
			if (held is null) return await CheckSaveAsync(realPath);
			if (held.OwnedByMe) return LockedSaveChoice.Proceed;
		}

		return await LockedFileModal.ShowAsync(Path.GetFileName(realPath), held.Owner);
	}

	/**
	 * @brief Asset type of a path, by extension
	 * @param virtualPath  Virtual or real path
	 * @return Type definition, or null for unknown extensions
	 */
	public static BaseAsset? DefinitionOf(string virtualPath) {
		return AssetTypeRegistry.ByExtension(AssetTypeRegistry.GetExtension(virtualPath));
	}

	/**
	 * @brief Saves an open asset with the lock check, handling each modal choice
	 *
	 * Proceed writes the file, touches its `.meta` and drops the autosave.
	 * Discard drops the autosave and reopens the file from disk. Save As
	 * writes a copy under a new uid (see SaveCopyAsync). Cancel does nothing.
	 *
	 * @param uid          Asset uid, also the autosave key
	 * @param virtualPath  Path like `assets://levels/intro.scene`
	 * @param write        Writes the content to a real path
	 * @param reopen       Reopens an editor tab with (uid, virtual path)
	 * @return False when canceled or the copy failed, true otherwise (also for Discard)
	 */
	public static async Task<bool> SaveAsync(string uid, string virtualPath, Func<string, Task> write,
		Action<string, string> reopen) {
		var ext = AssetTypeRegistry.GetExtension(virtualPath);
		var realPath = ProjectContext.Resolve(virtualPath);

		switch (await CheckSaveAsync(realPath)) {
			case LockedSaveChoice.Cancel:
				return false;
			case LockedSaveChoice.Discard:
				AutosaveService.Delete(uid, ext);
				reopen(uid, virtualPath);
				return true;
			case LockedSaveChoice.SaveAs:
				return await SaveCopyAsync(uid, virtualPath, write, reopen);
		}

		await write(realPath);
		MetaFile.Touch(virtualPath);
		AutosaveService.Delete(uid, ext);
		return true;
	}

	/**
	 * @brief Writes the edits to a new file the user picks, as a new asset with a fresh uid, then locks and opens it
	 * @param uid          Original asset uid (its autosave is dropped)
	 * @param virtualPath  Original virtual path, for the default name and type
	 * @param write        Writes the content
	 * @param reopen       Opens the copy
	 * @return False when the dialog was canceled or the name is taken
	 */
	private static async Task<bool> SaveCopyAsync(string uid, string virtualPath, Func<string, Task> write,
		Action<string, string> reopen) {
		var ext = AssetTypeRegistry.GetExtension(virtualPath);
		var target = await App.Modals.ShowSaveFile(Path.GetFileName(virtualPath), ext);
		if (target is null) return false;

		var realPath = ProjectContext.Resolve(target);
		if (File.Exists(realPath)) {
			await App.Modals.ShowError("Save As", $"{target} already exists, pick another name.");
			return false;
		}

		Directory.CreateDirectory(Path.GetDirectoryName(realPath)!);
		await write(realPath);

		var newUid = UidGenerator.Generate();
		MetaFile.Write(realPath, new MetaHeader { Uid = newUid, Type = DefinitionOf(virtualPath)?.Type ?? "" });
		AssetDatabase.RebuildAssetDatabase();
		ProjectContext.RaiseAssetsChanged();
		AutosaveService.Delete(uid, ext);

		await LockOnOpenAsync(realPath);
		reopen(newUid, target);
		return true;
	}
}
