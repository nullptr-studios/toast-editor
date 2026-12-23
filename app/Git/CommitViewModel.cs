/**
 * @file CommitViewModel.cs
 * @author Xein
 * @date 10 Oct 2026
 * @brief View model of the commit window: staged and unstaged lists, message, commit and push
 * @ingroup editor_git
 */

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace editor.Git;

/**
 * @brief The commit window: Changes and Staged lists, a summary and description, Commit and Commit and push
 *
 * Rows group an asset with its `.meta`, so staging a texture stages its
 * sidecar too. A file with both staged and unstaged edits shows in both
 * lists. The lists rebuild whenever GitService reports a status change,
 * including changes made in a terminal. Only one git action runs at a
 * time (IsBusy); errors show under the buttons.
 *
 * @mainthread
 * @ingroup editor_git
 * @see CommitView, GitService
 */
public partial class CommitViewModel : ObservableObject, IDisposable {
	private readonly GitService m_git;

	[ObservableProperty] [NotifyCanExecuteChangedFor(nameof(CommitCommand))] [NotifyCanExecuteChangedFor(nameof(CommitAndPushCommand))]
	private string m_message = "";

	[ObservableProperty] private string m_description = "";
	[ObservableProperty] private string m_error = "";
	[ObservableProperty] private string m_status = "";
	[ObservableProperty] private string m_branchText = "";

	[ObservableProperty] [NotifyCanExecuteChangedFor(nameof(CommitCommand))] [NotifyCanExecuteChangedFor(nameof(CommitAndPushCommand))]
	private bool m_isBusy;

	/**
	 * @brief Hooks status changes and fills the lists
	 * @param git  Git service
	 */
	public CommitViewModel(GitService git) {
		m_git = git;
		m_git.StatusChanged += Rebuild;
		Rebuild();
	}

	public ObservableCollection<GitFileRow> Unstaged { get; } = [];
	public ObservableCollection<GitFileRow> Staged { get; } = [];

	public void Dispose() {
		m_git.StatusChanged -= Rebuild;
		GC.SuppressFinalize(this);
	}

	private void Rebuild() {
		// Group changes by row key (asset path, .meta folded in), then split
		// each group into an unstaged row and/or a staged row. Each row's
		// status is the strongest of its members on that side, and Members
		// keeps only that side's changes so stage/unstage act on the right
		// paths. Selection is lost on rebuild since the rows are new objects.
		var byKey = new Dictionary<string, List<GitChange>>(StringComparer.OrdinalIgnoreCase);
		foreach (var change in m_git.Changes) {
			var key = GitFileRow.KeyOf(change.Path);
			if (!byKey.TryGetValue(key, out var list)) byKey[key] = list = [];
			list.Add(change);
		}

		var unstaged = new List<GitFileRow>();
		var staged = new List<GitFileRow>();
		foreach (var (key, changes) in byKey) {
			var unstagedChanges = changes.Where(c => c.HasUnstaged).ToList();
			if (unstagedChanges.Count > 0) {
				var status = unstagedChanges.Aggregate(GitFileStatus.None, (acc, c) => acc | c.Unstaged);
				var row = new GitFileRow(key, m_git.RepoRoot, GitChange.Strongest(status));
				row.Members.AddRange(unstagedChanges);
				unstaged.Add(row);
			}

			var stagedChanges = changes.Where(c => c.HasStaged).ToList();
			if (stagedChanges.Count > 0) {
				var status = stagedChanges.Aggregate(GitFileStatus.None, (acc, c) => acc | c.Staged);
				var row = new GitFileRow(key, m_git.RepoRoot, GitChange.Strongest(status));
				row.Members.AddRange(stagedChanges);
				staged.Add(row);
			}
		}

		Fill(Unstaged, unstaged);
		Fill(Staged, staged);

		var branch = m_git.Branch;
		BranchText = branch.HasUpstream ? $"{branch.Name}   ↑{branch.Ahead}  ↓{branch.Behind}" : branch.Name;
		CommitCommand.NotifyCanExecuteChanged();
		CommitAndPushCommand.NotifyCanExecuteChanged();
	}

	/**
	 * @brief Replaces a list's contents with rows sorted by path
	 * @param target  List to refill
	 * @param rows    New rows
	 */
	private static void Fill(ObservableCollection<GitFileRow> target, List<GitFileRow> rows) {
		target.Clear();
		foreach (var row in rows.OrderBy(r => r.RelPath, StringComparer.OrdinalIgnoreCase)) target.Add(row);
	}

	/**
	 * @brief Stages the unstaged changes of some rows
	 * @param rows  Rows from the Changes list
	 * @return Task
	 */
	public Task StageAsync(IEnumerable<GitFileRow> rows) {
		var paths = rows.SelectMany(r => r.Members).Where(m => m.HasUnstaged).Select(m => m.Path).ToList();
		return Run(() => m_git.StageAsync(paths));
	}

	/**
	 * @brief Unstages some rows; a staged rename unstages both its new and old paths
	 * @param rows  Rows from the Staged list
	 * @return Task
	 */
	public Task UnstageAsync(IEnumerable<GitFileRow> rows) {
		var paths = rows.SelectMany(r => r.Members).Where(m => m.HasStaged)
			.SelectMany(m => m.OldPath is null ? [m.Path] : new[] { m.Path, m.OldPath }).ToList();
		return Run(() => m_git.UnstageAsync(paths));
	}

	/**
	 * @brief "Stage all" button
	 * @return Task
	 */
	[RelayCommand]
	private Task StageAll() {
		return StageAsync(Unstaged.ToList());
	}

	/**
	 * @brief "Unstage all" button
	 * @return Task
	 */
	[RelayCommand]
	private Task UnstageAll() {
		return UnstageAsync(Staged.ToList());
	}

	/**
	 * @brief Discards the unstaged changes of some rows after a confirm that says how many new files go to the recycle bin
	 * @param rows  Rows from the Changes list
	 * @return Task
	 */
	public async Task DiscardAsync(IReadOnlyCollection<GitFileRow> rows) {
		if (rows.Count == 0 || IsBusy) return;

		var created = rows.Count(r => r.Members.Any(m => (m.Unstaged & (GitFileStatus.Untracked | GitFileStatus.Moved)) != 0));
		var message = $"Discard the changes to {rows.Count} file{(rows.Count == 1 ? "" : "s")}? The current versions go to the recycle bin.";
		if (created > 0)
			message += $"\n\n{created} new file{(created == 1 ? " is" : "s are")} not in git yet and will be moved to the recycle bin.";
		if (!await App.Modals.ShowConfirm("Discard changes", message)) return;

		var members = rows.SelectMany(r => r.Members).ToList();
		await Run(() => m_git.DiscardAsync(members));
	}

	/**
	 * @brief "Discard all" button; still asks first
	 * @return Task
	 */
	[RelayCommand]
	private Task DiscardAll() {
		return DiscardAsync(Unstaged.ToList());
	}

	/**
	 * @brief Enables Commit and Commit and push
	 * @return True when idle, something is staged, and the summary isn't blank
	 */
	private bool CanCommit() {
		return !IsBusy && Staged.Count > 0 && Message.Trim().Length > 0;
	}

	/**
	 * @brief Commits the staged files; clears the message on success
	 * @return Task
	 */
	[RelayCommand(CanExecute = nameof(CanCommit))]
	private async Task Commit() {
		await Run(async () => {
			var result = await m_git.CommitAsync(Message, Description);
			if (result.Ok) {
				Message = "";
				Description = "";
			}

			return result;
		});
	}

	/**
	 * @brief Commits, then pushes; a failed push keeps the commit and says "Committed, but the push failed"
	 * @return Task
	 */
	[RelayCommand(CanExecute = nameof(CanCommit))]
	private async Task CommitAndPush() {
		await Run(async () => {
			var commit = await m_git.CommitAsync(Message, Description);
			if (!commit.Ok) return commit;

			Message = "";
			Description = "";
			Status = "Pushing...";
			var push = await m_git.PushAsync();
			return push.Ok ? push : new GitResult(push.ExitCode, "", "Committed, but the push failed:\n" + push.Message);
		});
	}

	/**
	 * @brief Runs one git action with IsBusy set, putting git's message in Error on failure; ignored while busy
	 * @param action  The action
	 * @return Task
	 */
	private async Task Run(Func<Task<GitResult>> action) {
		if (IsBusy) return;
		IsBusy = true;
		Error = "";
		try {
			var result = await action();
			if (!result.Ok) Error = result.Message;
		} finally {
			Status = "";
			IsBusy = false;
		}
	}
}
