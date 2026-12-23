/**
 * @file GitService.cs
 * @author Xein
 * @date 10 Oct 2026
 * @brief The editor's git integration: status, fetch/pull/push, staging, commits and LFS locks for the open project
 * @ingroup editor_git
 */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using editor.Engine;

namespace editor.Git;

/**
 * @brief Keeps a live picture of the project's git repository and runs git commands for the UI
 *
 * One instance exists per open project (GitService.Current). Start runs the
 * setup in the background: it finds the repo root, checks for git-lfs, reads
 * `user.name`/`user.email`, notes whether `origin` is on GitHub, loads
 * `.gitattributes`, then does a first status, lock list and fetch. If the
 * project isn't in a repo, IsAvailable stays false and every git feature in
 * the editor hides itself.
 *
 * After that it keeps up to date on its own:
 * - a FileSystemWatcher on the project (ignoring `.git/` and `.toast/`) and on
 *   `.git/index`, `HEAD`, `MERGE_HEAD`, `ORIG_HEAD` triggers a status refresh
 *   300 ms after the last event;
 * - `git fetch --prune` every `editor.git.fetch_seconds` (default 300 s,
 *   clamped 10 to 7200);
 * - `git lfs locks --verify --json` every `editor.git.locks_seconds`
 *   (default 60 s, clamped 10 to 600), only when LFS is installed.
 *
 * Status and locks are kept as immutable snapshots swapped atomically, so
 * the getters are safe from any thread and never block on git.
 * StatusChanged and LocksChanged are raised on the UI thread, and only when
 * something actually changed.
 *
 * @code
 * var git = GitService.Start(projectDir);
 * git.StatusChanged += () => RefreshBadges();
 * var status = git.GetAssetStatus(@"C:\game\assets\hero.png"); // Modified, Added, ...
 * @endcode
 *
 * @threadsafe Getters read snapshots. Commands are async and may be called from any thread; index-touching ones are serialized through GitRunner.
 * @ingroup editor_git
 * @see GitRunner, GitParsers, @ref editor_git
 */
public sealed class GitService : IDisposable {
	private static TimeSpan FetchInterval => TimeSpan.FromSeconds(Math.Clamp(ToastSettings.Number("editor.git.fetch_seconds", 300), 10, 7200));
	private static TimeSpan LocksInterval => TimeSpan.FromSeconds(Math.Clamp(ToastSettings.Number("editor.git.locks_seconds", 60), 10, 600));

	/**
	 * @brief Result of one `git status`: branch, changes by absolute path, and rolled-up folder states
	 * @param Branch   Branch and ahead/behind counts
	 * @param Changes  Changes keyed by absolute path, case-insensitive
	 * @param Folders  Strongest visible status of anything under each folder, up to the repo root
	 * @return Positional record (doxygen reads it as a constructor)
	 */
	private sealed record StatusSnapshot(
		GitBranchInfo Branch,
		IReadOnlyDictionary<string, GitChange> Changes,
		IReadOnlyDictionary<string, GitFileStatus> Folders) {
		public static readonly StatusSnapshot Empty = new(
			GitBranchInfo.None,
			new Dictionary<string, GitChange>(),
			new Dictionary<string, GitFileStatus>());
	}

	/**
	 * @brief Result of one lock poll
	 * @param ByPath  Locks keyed by absolute path, case-insensitive
	 * @param All     Locks sorted with mine first, then by path
	 * @return Positional record (doxygen reads it as a constructor)
	 */
	private sealed record LockSnapshot(IReadOnlyDictionary<string, GitLock> ByPath, IReadOnlyList<GitLock> All) {
		public static readonly LockSnapshot Empty = new(new Dictionary<string, GitLock>(), []);
	}

	private readonly string m_projectPath;
	private readonly CancellationTokenSource m_cts = new();
	private readonly object m_watchLock = new();
	private readonly List<FileSystemWatcher> m_watchers = [];

	private DispatcherTimer? m_fetchTimer;
	private DispatcherTimer? m_locksTimer;
	private Timer? m_debounce;

	private volatile StatusSnapshot m_status = StatusSnapshot.Empty;
	private volatile LockSnapshot m_locks = LockSnapshot.Empty;
	private volatile GitAttributes? m_attributes;
	private volatile Dictionary<string, string> m_authors = new(StringComparer.OrdinalIgnoreCase);

	private int m_statusRunning;
	private int m_statusPending;
	private int m_locksRunning;
	private int m_locksPending;
	private int m_fetchRunning;
	private bool m_disposed;
	private DateTime m_authorsLoadedAt = DateTime.MinValue;
	private bool m_locksFailing;
	private bool m_fetchFailing;
	private string m_userName = "";
	private string m_userEmail = "";

	/**
	 * @brief Stores the path; Start does the rest
	 * @param projectPath  Project folder
	 */
	private GitService(string projectPath) {
		m_projectPath = projectPath;
	}

	public static GitService? Current { get; private set; }
	public bool IsAvailable { get; private set; }
	public bool HasLfs { get; private set; }
	public string RepoRoot { get; private set; } = "";
	public DateTime? LastFetch { get; private set; }
	public GitBranchInfo Branch => m_status.Branch;
	public IReadOnlyCollection<GitChange> Changes => m_status.Changes.Values.ToList();
	public IReadOnlyList<GitLock> Locks => m_locks.All;
	public string UserName => m_userName;
	public event Action? StatusChanged;
	public event Action? LocksChanged;

	/**
	 * @brief Disposes the previous service and starts one for a project, returns at once; setup runs in the background
	 * @param projectPath  Project folder
	 * @return The new service, also in Current
	 */
	public static GitService Start(string projectPath) {
		Current?.Dispose();
		var service = new GitService(projectPath);
		Current = service;
		_ = service.InitializeAsync();
		return service;
	}

	public void Dispose() {
		if (m_disposed) return;
		m_disposed = true;
		if (ReferenceEquals(Current, this)) Current = null;
		m_cts.Cancel();
		m_fetchTimer?.Stop();
		m_locksTimer?.Stop();
		m_debounce?.Dispose();
		lock (m_watchLock) {
			foreach (var watcher in m_watchers) watcher.Dispose();
			m_watchers.Clear();
		}

		m_cts.Dispose();
	}

	/**
	 * @brief Change of one file in the last status
	 * @param absolutePath  File path; normalized with Path.GetFullPath
	 * @return The change, or null if the file is clean (or ignored)
	 */
	public GitChange? GetChange(string absolutePath) {
		return m_status.Changes.GetValueOrDefault(Normalize(absolutePath));
	}

	/**
	 * @brief Badge status of an asset, combining the file and its `.meta` sidecar; deletions don't show
	 * @param assetPath  Asset file path
	 * @return Strongest of the two, e.g. Modified when only the `.meta` changed
	 */
	public GitFileStatus GetAssetStatus(string assetPath) {
		var asset = GetChange(assetPath)?.Display ?? GitFileStatus.None;
		var meta = GetChange(assetPath + ".meta")?.Display ?? GitFileStatus.None;
		return GitChange.Strongest(Visible(asset) | Visible(meta));
	}

	/**
	 * @brief Badge status of a folder: the strongest visible change anywhere under it
	 * @param folderPath  Folder path
	 * @return The status, None when clean
	 */
	public GitFileStatus GetFolderStatus(string folderPath) {
		return m_status.Folders.GetValueOrDefault(Normalize(folderPath));
	}

	/**
	 * @brief LFS lock on a file, from the last poll
	 * @param absolutePath  File path
	 * @return The lock, or null
	 */
	public GitLock? GetLock(string absolutePath) {
		return m_locks.ByPath.GetValueOrDefault(Normalize(absolutePath));
	}

	/**
	 * @brief Whether a file can be locked: LFS is installed and `.gitattributes` marks it `lockable`, or it's already locked
	 * @param absolutePath  File path
	 * @return True if the lock commands apply
	 */
	public bool IsLockable(string absolutePath) {
		return HasLfs && (m_attributes?.IsLockable(absolutePath) == true || GetLock(absolutePath) is not null);
	}

	public bool IsGitHub { get; private set; }

	/**
	 * @brief Best guess at a lock owner's email, for their Gravatar
	 * @param held  Lock
	 * @return My configured email for my own locks; otherwise the email of a commit author with the same name, or null
	 */
	public string? GetEmail(GitLock held) {
		if (held.OwnedByMe && m_userEmail.Length > 0) return m_userEmail;
		return GitParsers.FindEmail(m_authors, held.Owner);
	}

	/**
	 * @brief Hides deletions from badges, since the file isn't there to badge
	 * @param status  Status
	 * @return None for Deleted, else the status
	 */
	private static GitFileStatus Visible(GitFileStatus status) {
		return status == GitFileStatus.Deleted ? GitFileStatus.None : status;
	}

	/**
	 * @brief Normalizes a path for snapshot lookups
	 * @param path  Path
	 * @return Full path
	 */
	private static string Normalize(string path) {
		return Path.GetFullPath(path);
	}

	/**
	 * @brief Background setup: repo probe, LFS check, identity, attributes, then the first status, locks and fetch
	 * @return Task; errors are logged, never thrown
	 */
	private async Task InitializeAsync() {
		// Probing commands don't touch the index, so they skip the index gate
		// (serialize: false) and can run while another tool holds it.
		try {
			var top = await RunAsync(["rev-parse", "--show-toplevel"], serialize: false);
			if (!top.Ok || string.IsNullOrWhiteSpace(top.Output)) {
				Log.Info("Git: project is not in a git repository, git features are disabled");
				return;
			}

			RepoRoot = Path.GetFullPath(top.Output.Trim());
			var lfs = await RunAsync(["lfs", "version"], serialize: false);
			HasLfs = lfs.Ok;
			if (!HasLfs) Log.Warn("Git: git-lfs is not installed, lock features are disabled");

			m_userName = (await RunAsync(["config", "user.name"], serialize: false)).Output.Trim();
			m_userEmail = (await RunAsync(["config", "user.email"], serialize: false)).Output.Trim();
			var origin = (await RunAsync(["remote", "get-url", "origin"], serialize: false)).Output;
			IsGitHub = origin.Contains("github.com", StringComparison.OrdinalIgnoreCase);
			m_attributes = GitAttributes.Load(RepoRoot, m_projectPath);
			IsAvailable = true;

			// Timers are DispatcherTimers, so they're created on the UI thread.
			// The first status and lock list run here; the events are raised
			// unconditionally afterwards so views built before setup finished
			// pick up the state even if nothing "changed".
			Dispatcher.UIThread.Post(StartBackgroundWork);
			await RefreshStatusAsync();
			if (HasLfs) await RefreshLocksAsync();
			Dispatcher.UIThread.Post(() => {
				StatusChanged?.Invoke();
				LocksChanged?.Invoke();
			});
			_ = FetchAsync();
		} catch (Exception e) {
			Log.Warn($"Git: failed to initialize ({e.Message})");
		}
	}

	private void StartBackgroundWork() {
		if (m_disposed) return;

		m_fetchTimer = new DispatcherTimer { Interval = FetchInterval };
		m_fetchTimer.Tick += (_, _) => _ = FetchAsync();
		m_fetchTimer.Start();

		if (HasLfs) {
			m_locksTimer = new DispatcherTimer { Interval = LocksInterval };
			m_locksTimer.Tick += (_, _) => _ = RefreshLocksAsync();
			m_locksTimer.Start();
		}

		StartWatching();
	}

	/**
	 * @brief Watches the project tree and `.git` for changes that can alter the status
	 *
	 * The project watcher is recursive over names and write times. The `.git`
	 * watcher isn't recursive and only reacts to `index`, `HEAD`, `MERGE_HEAD`
	 * and `ORIG_HEAD`, which covers commits, checkouts, pulls and staging
	 * done outside the editor. A failure to watch is logged and the editor
	 * falls back to the fetch timer and its own commands for refreshes.
	 */
	private void StartWatching() {
		m_debounce = new Timer(_ => {
			m_attributes = GitAttributes.Load(RepoRoot, m_projectPath);
			_ = RefreshStatusAsync();
		});

		try {
			var project = new FileSystemWatcher(m_projectPath) {
				IncludeSubdirectories = true,
				NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite
			};
			project.Changed += OnWatchEvent;
			project.Created += OnWatchEvent;
			project.Deleted += OnWatchEvent;
			project.Renamed += OnWatchEvent;
			project.EnableRaisingEvents = true;

			var gitDir = Path.Combine(RepoRoot, ".git");
			var index = new FileSystemWatcher(gitDir) { NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite };
			index.Changed += OnGitDirEvent;
			index.Created += OnGitDirEvent;
			index.Renamed += OnGitDirEvent;
			index.EnableRaisingEvents = true;

			lock (m_watchLock) {
				m_watchers.Add(project);
				m_watchers.Add(index);
			}
		} catch (Exception e) {
			Log.Warn($"Git: could not watch the project folder ({e.Message})");
		}
	}

	/**
	 * @brief Project watcher event; ignores anything inside `.git/` or the `.toast/` cache
	 * @param sender  Watcher
	 * @param e       Event
	 */
	private void OnWatchEvent(object sender, FileSystemEventArgs e) {
		var path = e.FullPath;
		var sep = Path.DirectorySeparatorChar;
		if (path.Contains($"{sep}.git{sep}") || path.Contains($"{sep}.toast{sep}")) return;
		Debounce();
	}

	/**
	 * @brief `.git` watcher event; reacts to index and HEAD files only
	 * @param sender  Watcher
	 * @param e       Event
	 */
	private void OnGitDirEvent(object sender, FileSystemEventArgs e) {
		var name = Path.GetFileName(e.FullPath);
		if (name is "index" or "HEAD" or "MERGE_HEAD" or "ORIG_HEAD") Debounce();
	}

	private void Debounce() {
		if (m_disposed) return;
		try {
			m_debounce?.Change(300, Timeout.Infinite);
		} catch (ObjectDisposedException) {
			// shutting down
		}
	}

	/**
	 * @brief Re-reads `git status` now, calls that land during a refresh fold into one more pass afterwards
	 * @return Task that completes when this call's work is done; a coalesced call returns at once
	 */
	public async Task RefreshStatusAsync() {
		if (!IsAvailable || m_disposed) return;

		// Single-runner with a dirty flag: if a refresh is already running,
		// mark pending and leave. The runner loops while pending was set, so
		// any number of requests during one pass cost exactly one more pass,
		// and the last request always sees a status taken after it.
		if (Interlocked.Exchange(ref m_statusRunning, 1) == 1) {
			Interlocked.Exchange(ref m_statusPending, 1);
			return;
		}

		try {
			do {
				Interlocked.Exchange(ref m_statusPending, 0);
				try {
					await RefreshStatusOnce();
				} catch (Exception e) {
					// callers fire and forget
					Log.Warn($"Git: status refresh failed ({e.Message})");
				}
			} while (Interlocked.CompareExchange(ref m_statusPending, 0, 1) == 1 && !m_disposed);
		} finally {
			Interlocked.Exchange(ref m_statusRunning, 0);
		}
	}

	/**
	 * @brief Runs `git status --porcelain=v2 -z --branch --untracked-files=all`, pairs asset moves, and swaps in the new snapshot
	 * @return Task
	 */
	private async Task RefreshStatusOnce() {
		var result = await RunAsync(["status", "--porcelain=v2", "-z", "--branch", "--untracked-files=all"]);
		if (!result.Ok) {
			Log.Warn($"Git: status failed ({result.Message})");
			return;
		}

		var snapshot = GitParsers.ParseStatus(result.Output, RepoRoot);
		var changes = await PairMoves(snapshot.Changes);

		var map = new Dictionary<string, GitChange>(StringComparer.OrdinalIgnoreCase);
		foreach (var change in changes) map[change.Path] = change;

		var next = new StatusSnapshot(snapshot.Branch, map, BuildFolderStatus(map.Values));
		var previous = m_status;
		m_status = next;
		if (!Equivalent(previous, next)) Dispatcher.UIThread.Post(() => StatusChanged?.Invoke());
	}

	/**
	 * @brief Compares two snapshots by branch and changes (folders follow from changes)
	 * @param a  Old
	 * @param b  New
	 * @return True if nothing a view shows would differ
	 */
	private static bool Equivalent(StatusSnapshot a, StatusSnapshot b) {
		if (a.Branch != b.Branch || a.Changes.Count != b.Changes.Count) return false;
		foreach (var (path, change) in a.Changes)
			if (!b.Changes.TryGetValue(path, out var other) || other != change)
				return false;
		return true;
	}

	/**
	 * @brief Marks a new asset as Moved instead of Added/Untracked when its `.meta` carries the uid of a deleted `.meta`
	 *
	 * Git only detects renames once both sides are staged. Assets moved in the
	 * asset browser should read as moves right away, so we match uids:
	 * the old uid comes from the committed `.meta` (via `git grep` on HEAD,
	 * 100 paths per call), the new one from the `.meta` on disk. The deleted
	 * entries stay in the list; only the new side changes status.
	 *
	 * @param changes  Parsed changes
	 * @return The changes with matched new files promoted to Moved, or the input untouched when there's nothing to pair
	 */
	private async Task<IReadOnlyList<GitChange>> PairMoves(IReadOnlyList<GitChange> changes) {
		// Cheap exit first: pairing needs at least one deleted .meta and one
		// new .meta. Most refreshes have neither and skip the git grep.
		var deletedMetas = changes
			.Where(c => c.Path.EndsWith(".meta", StringComparison.OrdinalIgnoreCase) &&
			            ((c.Staged | c.Unstaged) & GitFileStatus.Deleted) != 0)
			.Select(c => GitParsers.Rel(RepoRoot, c.Path))
			.ToList();
		var hasNewMetas = changes.Any(c => c.Path.EndsWith(".meta", StringComparison.OrdinalIgnoreCase) &&
		                                   (c.Unstaged == GitFileStatus.Untracked ||
		                                    (c.Staged & GitFileStatus.Added) != 0));
		if (deletedMetas.Count == 0 || !hasNewMetas) return changes;

		var oldUids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		foreach (var chunk in deletedMetas.Chunk(100)) {
			var args = new List<string> { "--literal-pathspecs", "grep", "--no-color", "-n", "-e", "^uid", "HEAD", "--" };
			args.AddRange(chunk);
			var grep = await RunAsync(args);
			if (!grep.Ok) continue;
			foreach (var kv in GitParsers.ParseGrepUids(grep.Output)) oldUids[kv.Key] = kv.Value;
		}

		if (oldUids.Count == 0) return changes;
		return GitParsers.PairMoves(changes, oldUids, ReadUid);
	}

	/**
	 * @brief Reads the `uid = "..."` line of a `.meta` file on disk
	 * @param metaPath  Path of the `.meta`
	 * @return The uid without quotes, or null when missing or unreadable
	 */
	private static string? ReadUid(string metaPath) {
		try {
			foreach (var line in File.ReadLines(metaPath)) {
				var trimmed = line.Trim();
				if (!trimmed.StartsWith("uid", StringComparison.Ordinal)) continue;
				var eq = trimmed.IndexOf('=');
				if (eq < 0) continue;
				return trimmed[(eq + 1)..].Trim().Trim('"');
			}
		} catch {
			// unreadable
		}

		return null;
	}

	/**
	 * @brief Rolls each visible change up into every folder above it, as far as the repo root
	 * @param changes  Changes
	 * @return Strongest status per folder path
	 */
	private Dictionary<string, GitFileStatus> BuildFolderStatus(IEnumerable<GitChange> changes) {
		// Walk up from each changed file's folder, OR-ing its status in and
		// keeping the strongest, stopping at the repo root. Cost is changes
		// times depth, fine for the few hundred changes a project usually has.
		var folders = new Dictionary<string, GitFileStatus>(StringComparer.OrdinalIgnoreCase);
		var root = RepoRoot.TrimEnd(Path.DirectorySeparatorChar);
		foreach (var change in changes) {
			var status = Visible(change.Display);
			if (status == GitFileStatus.None) continue;

			var dir = Path.GetDirectoryName(change.Path);
			while (!string.IsNullOrEmpty(dir) && dir.Length >= root.Length) {
				folders[dir] = GitChange.Strongest(folders.GetValueOrDefault(dir) | status);
				if (dir.Length == root.Length) break;
				dir = Path.GetDirectoryName(dir);
			}
		}

		return folders;
	}

	/**
	 * @brief Re-reads the LFS lock list now; concurrent calls fold into the running loop
	 * @return Task that completes when this call's work is done or was handed to the running loop
	 */
	public async Task RefreshLocksAsync() {
		if (!IsAvailable || !HasLfs || m_disposed) return;

		// Same coalescing as status, written the other way round: set pending
		// first, then try to become the runner. The outer do/while closes the
		// race where pending is set just after the runner's last check but
		// before it clears m_locksRunning.
		Volatile.Write(ref m_locksPending, 1);
		do {
			if (Interlocked.Exchange(ref m_locksRunning, 1) == 1) return;
			try {
				while (Interlocked.Exchange(ref m_locksPending, 0) == 1) await RefreshLocksOnce();
			} finally {
				Interlocked.Exchange(ref m_locksRunning, 0);
			}
		} while (Volatile.Read(ref m_locksPending) == 1);
	}

	/**
	 * @brief One lock poll: `git lfs locks --verify --json`, falling back to plain `--json` (servers without the verify API)
	 *
	 * `--verify` is what fills in which locks are mine. Each call has a 30 s
	 * timeout. Failures are logged once until a poll succeeds again.
	 *
	 * @return Task; errors are logged, never thrown
	 */
	private async Task RefreshLocksOnce() {
		try {
			var result = await RunAsync(["lfs", "locks", "--verify", "--json"], serialize: false,
				timeout: TimeSpan.FromSeconds(30));
			if (!result.Ok)
				result = await RunAsync(["lfs", "locks", "--json"], serialize: false, timeout: TimeSpan.FromSeconds(30));
			if (!result.Ok) {
				if (!m_locksFailing) Log.Warn($"Git: could not fetch LFS locks ({result.Message})");
				m_locksFailing = true;
				return;
			}

			m_locksFailing = false;
			var locks = GitParsers.ParseLocks(result.Output, RepoRoot, m_userName);
			await LoadAuthors(locks);

			var map = new Dictionary<string, GitLock>(StringComparer.OrdinalIgnoreCase);
			foreach (var l in locks) map[l.Path] = l;
			var previous = m_locks;
			m_locks = new LockSnapshot(map, locks.OrderByDescending(l => l.OwnedByMe).ThenBy(l => l.Path).ToList());

			var changed = previous.All.Count != locks.Count ||
			              locks.Any(l => !previous.ByPath.TryGetValue(l.Path, out var old) || old != l);
			if (changed) Dispatcher.UIThread.Post(() => LocksChanged?.Invoke());
		} catch (Exception e) {
			Log.Warn($"Git: lock refresh failed ({e.Message})");
		}
	}

	/**
	 * @brief Loads name-to-email pairs from the last 5000 commits on all branches, at most every 10 minutes and only when there are locks
	 * @param locks  Current locks
	 * @return Task
	 */
	private async Task LoadAuthors(IReadOnlyCollection<GitLock> locks) {
		if (locks.Count == 0 || DateTime.UtcNow - m_authorsLoadedAt < TimeSpan.FromMinutes(10)) return;
		m_authorsLoadedAt = DateTime.UtcNow;

		var log = await RunAsync(["log", "--all", "--max-count=5000", "--format=%an%x09%ae"], serialize: false,
			timeout: TimeSpan.FromSeconds(20));
		if (log.Ok) m_authors = GitParsers.ParseAuthors(log.Output);
	}

	/**
	 * @brief Runs `git fetch --prune` (5 min timeout) and refreshes the status so ahead/behind updates
	 *
	 * Called by the timer and by the git bar's fetch button. A fetch already
	 * running makes this return success at once without fetching again.
	 *
	 * @return Git's result
	 */
	public async Task<GitResult> FetchAsync() {
		if (!IsAvailable || m_disposed) return new GitResult(-1, "", "git is not available");
		if (Interlocked.Exchange(ref m_fetchRunning, 1) == 1) return new GitResult(0, "", "");

		try {
			var result = await RunAsync(["fetch", "--prune"], serialize: false, timeout: TimeSpan.FromMinutes(5));
			if (result.Ok) {
				m_fetchFailing = false;
				LastFetch = DateTime.Now;
				await RefreshStatusAsync();
			} else {
				if (!m_fetchFailing) Log.Warn($"Git: fetch failed ({result.Message})");
				m_fetchFailing = true;
			}

			return result;
		} finally {
			Interlocked.Exchange(ref m_fetchRunning, 0);
		}
	}

	/**
	 * @brief Runs `git pull --ff-only` (30 min timeout, for big LFS downloads), never merges or rebases
	 *
	 * A diverged branch fails with git's message; resolve it in a terminal.
	 * Re-enables credential prompts the user declined earlier.
	 *
	 * @return Git's result
	 */
	public async Task<GitResult> PullAsync() {
		GitAskpass.AllowDeclinedPrompts();
		var result = await RunAsync(["pull", "--ff-only"], timeout: TimeSpan.FromMinutes(30));
		if (result.Ok) LastFetch = DateTime.Now;
		await RefreshStatusAsync();
		if (HasLfs) _ = RefreshLocksAsync();
		return result;
	}

	/**
	 * @brief Runs `git push`; if that fails on a branch with no upstream, retries with `--set-upstream origin <branch>`
	 * @return Result of the last push attempted
	 */
	public async Task<GitResult> PushAsync() {
		GitAskpass.AllowDeclinedPrompts();
		var result = await RunAsync(["push"], timeout: TimeSpan.FromMinutes(30));
		if (!result.Ok && !Branch.HasUpstream && Branch.Name.Length > 0 && !Branch.Name.StartsWith("HEAD"))
			result = await RunAsync(["push", "--set-upstream", "origin", Branch.Name], timeout: TimeSpan.FromMinutes(30));
		await RefreshStatusAsync();
		return result;
	}

	/**
	 * @brief Stages files with `git add`
	 * @param absolutePaths  Files to stage
	 * @return Git's result
	 */
	public async Task<GitResult> StageAsync(IEnumerable<string> absolutePaths) {
		var result = await RunPathspecAsync(["add"], absolutePaths);
		await RefreshStatusAsync();
		return result;
	}

	/**
	 * @brief Unstages files with `git reset -q`, leaving the working tree alone
	 * @param absolutePaths  Files to unstage
	 * @return Git's result
	 */
	public async Task<GitResult> UnstageAsync(IEnumerable<string> absolutePaths) {
		var result = await RunPathspecAsync(["reset", "-q"], absolutePaths);
		await RefreshStatusAsync();
		return result;
	}

	/**
	 * @brief Throws away unstaged changes, keeping the discarded versions in the recycle bin
	 *
	 * Untracked files, and the new side of a uid-paired move, go to the recycle
	 * bin (RecycleBin.Send()). Modified files go there too before `git restore`
	 * brings back the committed version, so every discard can be undone from
	 * the desktop. Staged changes are left alone.
	 *
	 * @param changes  Changes to discard
	 * @return Success, or the last error (a failed delete or restore)
	 */
	public async Task<GitResult> DiscardAsync(IEnumerable<GitChange> changes) {
		var restore = new List<string>();
		var created = new List<string>();
		foreach (var change in changes) {
			if (!change.HasUnstaged) continue;
			// a move paired by uid is a new file for git
			if ((change.Unstaged & (GitFileStatus.Untracked | GitFileStatus.Moved)) != 0) created.Add(change.Path);
			else restore.Add(change.Path);
		}

		var result = new GitResult(0, "", "");
		// the current contents of modified files go to the bin as well; restore recreates them from HEAD
		foreach (var path in created.Concat(restore.Where(File.Exists))) {
			try {
				if (!RecycleBin.Send(path)) Log.Warn($"{Path.GetFileName(path)} could not go to the recycle bin and was deleted");
			} catch (Exception e) {
				result = new GitResult(-1, "", $"Could not discard {Path.GetFileName(path)}: {e.Message}");
			}
		}

		if (restore.Count > 0) {
			var restored = await RunPathspecAsync(["restore"], restore);
			if (!restored.Ok) result = restored;
		}

		await RefreshStatusAsync();
		return result;
	}

	/**
	 * @brief Commits what's staged, passing the message on stdin (`git commit -F -`)
	 * @param message      Summary line
	 * @param description  Body; joined after a blank line when not empty
	 * @return Git's result
	 */
	public async Task<GitResult> CommitAsync(string message, string description) {
		var text = string.IsNullOrWhiteSpace(description)
			? message.Trim()
			: message.Trim() + "\n\n" + description.Trim();
		var result = await RunAsync(["commit", "-F", "-"], stdin: text);
		await RefreshStatusAsync();
		return result;
	}

	/**
	 * @brief Takes an LFS lock on one file (60 s timeout) and refreshes the lock list
	 * @param absolutePath  File
	 * @return Git's result; fails if someone else holds it
	 */
	public async Task<GitResult> LockAsync(string absolutePath) {
		GitAskpass.AllowDeclinedPrompts();
		var result = await RunAsync(["lfs", "lock", "--", GitParsers.Rel(RepoRoot, absolutePath)], serialize: false,
			timeout: TimeSpan.FromSeconds(60));
		await RefreshLocksAsync();
		return result;
	}

	/**
	 * @brief Lists lockable files under a folder that nobody has locked yet, skipping `.meta` files; walks the disk synchronously
	 * @param folder  Folder to scan recursively
	 * @return Absolute paths; empty without LFS
	 */
	public List<string> FindLockableFiles(string folder) {
		var result = new List<string>();
		if (!HasLfs || !Directory.Exists(folder)) return result;

		var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
		foreach (var file in Directory.EnumerateFiles(folder, "*", options)) {
			if (file.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)) continue;
			if (IsLockable(file) && GetLock(file) is null) result.Add(file);
		}

		return result;
	}

	/**
	 * @brief Locks many files, four `git lfs lock` processes at a time
	 * @param absolutePaths  Files
	 * @param progress       Called with (done, total) after each file, from a pool thread
	 * @return Counts and the first error message
	 */
	public async Task<LockManyResult> LockManyAsync(IReadOnlyList<string> absolutePaths, Action<int, int>? progress = null) {
		GitAskpass.AllowDeclinedPrompts();
		var locked = 0;
		var failed = 0;
		var done = 0;
		string? firstError = null;

		using var gate = new SemaphoreSlim(4);
		await Task.WhenAll(absolutePaths.Select(async path => {
			await gate.WaitAsync();
			try {
				var result = await RunAsync(["lfs", "lock", "--", GitParsers.Rel(RepoRoot, path)], serialize: false,
					timeout: TimeSpan.FromSeconds(60));
				if (result.Ok) {
					Interlocked.Increment(ref locked);
				} else {
					Interlocked.Increment(ref failed);
					Interlocked.CompareExchange(ref firstError, result.Message, null);
				}
			} finally {
				gate.Release();
				progress?.Invoke(Interlocked.Increment(ref done), absolutePaths.Count);
			}
		}));

		await RefreshLocksAsync();
		return new LockManyResult(locked, failed, firstError);
	}

	/**
	 * @brief Releases many locks, four at a time, by id when known, doesn't force; see RunUnlock for the missing-file case
	 * @param locks  Locks to release
	 * @return Counts (LockManyResult.Unlocked) and the first error
	 */
	public async Task<LockManyResult> UnlockManyAsync(IReadOnlyList<GitLock> locks) {
		GitAskpass.AllowDeclinedPrompts();
		var unlocked = 0;
		var failed = 0;
		string? firstError = null;

		using var gate = new SemaphoreSlim(4);
		await Task.WhenAll(locks.Select(async held => {
			await gate.WaitAsync();
			try {
				var args = held.Id.Length > 0
					? new List<string> { "lfs", "unlock", "--id=" + held.Id }
					: ["lfs", "unlock", "--", GitParsers.Rel(RepoRoot, held.Path)];
				var result = await RunUnlock(args, held.Id);
				if (result.Ok) {
					Interlocked.Increment(ref unlocked);
				} else {
					Interlocked.Increment(ref failed);
					Interlocked.CompareExchange(ref firstError, result.Message, null);
				}
			} finally {
				gate.Release();
			}
		}));

		await RefreshLocksAsync();
		return new LockManyResult(unlocked, failed, firstError);
	}

	/**
	 * @brief Releases one lock, by id when we know it
	 * @param absolutePath  File
	 * @param force         Pass `--force`, needed to break someone else's lock (the server must allow it)
	 * @return Git's result
	 */
	public async Task<GitResult> UnlockAsync(string absolutePath, bool force) {
		GitAskpass.AllowDeclinedPrompts();
		var existing = GetLock(absolutePath);
		var args = new List<string> { "lfs", "unlock" };
		if (force) args.Add("--force");
		if (existing is { Id.Length: > 0 }) args.Add("--id=" + existing.Id);
		else args.AddRange(["--", GitParsers.Rel(RepoRoot, absolutePath)]);

		var result = await RunUnlock(args, existing?.Id);
		await RefreshLocksAsync();
		return result;
	}

	/**
	 * @brief Runs `git lfs unlock` and works around git-lfs failing on files that no longer exist locally
	 *
	 * git-lfs releases the lock on the server first and only then looks at the
	 * file, so "cannot find the file" can mean the release already worked. We
	 * check by id; if the lock is gone it's a success. Otherwise we retry once
	 * with `--force`, which skips the file check.
	 *
	 * @param args  Full `git lfs unlock` argument list
	 * @param id    Lock id, if known
	 * @return The final result
	 */
	private async Task<GitResult> RunUnlock(List<string> args, string? id) {
		var result = await RunAsync(args, serialize: false, timeout: TimeSpan.FromSeconds(60));
		if (result.Ok || !IsMissingFileError(result.Message)) return result;

		if (!string.IsNullOrEmpty(id)) {
			var check = await RunAsync(["lfs", "locks", "--id=" + id, "--json"], serialize: false,
				timeout: TimeSpan.FromSeconds(30));
			if (check.Ok && check.Output.Trim() is "[]" or "") return new GitResult(0, "Unlocked", "");
		}

		if (args.Contains("--force")) return result;
		var forced = new List<string>(args) { "--force" };
		return await RunAsync(forced, serialize: false, timeout: TimeSpan.FromSeconds(60));
	}

	/**
	 * @brief Recognizes git-lfs's "file is missing" errors on Windows and Linux
	 * @param message  Error text
	 * @return True if the release failed because the local file is gone
	 */
	private static bool IsMissingFileError(string message) {
		return message.Contains("cannot find the file", StringComparison.OrdinalIgnoreCase) ||
		       message.Contains("no such file", StringComparison.OrdinalIgnoreCase) ||
		       message.Contains("GetFileAttributesEx", StringComparison.OrdinalIgnoreCase);
	}

	/**
	 * @brief Runs git in the repo root (or the project before the root is known), canceled on Dispose
	 * @param args       Arguments
	 * @param stdin      Text for stdin, or null
	 * @param serialize  Go through the index gate; pass false for commands that never touch the index
	 * @param timeout    Timeout; GitRunner's 2 minutes when null
	 * @return Git's result, or exit -1 "canceled" after Dispose
	 */
	private Task<GitResult> RunAsync(IEnumerable<string> args, string? stdin = null, bool serialize = true,
		TimeSpan? timeout = null) {
		if (m_disposed) return Task.FromResult(new GitResult(-1, "", "cancelled"));
		var cwd = RepoRoot.Length > 0 ? RepoRoot : m_projectPath;
		try {
			return GitRunner.RunAsync(cwd, args, stdin, serialize, timeout, m_cts.Token);
		} catch (ObjectDisposedException) {
			return Task.FromResult(new GitResult(-1, "", "cancelled"));
		}
	}

	/**
	 * @brief Runs a command on many paths, passed NUL-separated on stdin so long lists never hit the command-line limit
	 *
	 * `--literal-pathspecs` stops names with `*` or `[` from being read as globs.
	 *
	 * @param command        Command and flags, e.g. `add`
	 * @param absolutePaths  Paths; made repo-relative and de-duplicated
	 * @return Git's result; success without running git for an empty list
	 */
	private Task<GitResult> RunPathspecAsync(IEnumerable<string> command, IEnumerable<string> absolutePaths) {
		var paths = absolutePaths.Select(p => GitParsers.Rel(RepoRoot, p)).Distinct().ToList();
		if (paths.Count == 0) return Task.FromResult(new GitResult(0, "", ""));

		var args = new List<string> { "--literal-pathspecs" };
		args.AddRange(command);
		args.AddRange(["--pathspec-from-file=-", "--pathspec-file-nul"]);
		var stdin = new StringBuilder();
		foreach (var path in paths) stdin.Append(path).Append('\0');
		return RunAsync(args, stdin.ToString());
	}
}
