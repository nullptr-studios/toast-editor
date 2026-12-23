/**
 * @file GitViewModel.cs
 * @author Xein
 * @date 10 Oct 2026
 * @brief View model of the branch badge in the editor's status bar
 * @ingroup editor_git
 */

using System;
using CommunityToolkit.Mvvm.ComponentModel;

namespace editor.Git;

/**
 * @brief The branch badge: branch name with ↑ahead / ↓behind counts; clicking it opens the commit window
 *
 * Hidden when the project isn't in a git repo. The tooltip reads, for
 * example, "main: 2 to push, 0 to pull / Last fetched 14:05 / Click to open
 * the commit window".
 *
 * @mainthread Refreshes on GitService.StatusChanged, which is raised on the UI thread.
 * @ingroup editor_git
 */
public partial class GitViewModel : ObservableObject, IDisposable {
	[ObservableProperty] private int m_ahead;
	[ObservableProperty] private int m_behind;
	[ObservableProperty] private string m_branchName = "";
	[ObservableProperty] private bool m_isAvailable;
	[ObservableProperty] private string m_toolTip = "";

	/**
	 * @brief Hooks the service and reads the current state
	 * @param service  Git service of the project
	 */
	public GitViewModel(GitService service) {
		Service = service;
		Service.StatusChanged += Refresh;
		Refresh();
	}

	public GitService Service { get; }

	public bool HasAhead => Ahead > 0;
	public bool HasBehind => Behind > 0;

	public void Dispose() {
		Service.StatusChanged -= Refresh;
		GC.SuppressFinalize(this);
	}

	/**
	 * @brief Updates HasAhead
	 * @param value  New count
	 */
	partial void OnAheadChanged(int value) {
		OnPropertyChanged(nameof(HasAhead));
	}

	/**
	 * @brief Updates HasBehind
	 * @param value  New count
	 */
	partial void OnBehindChanged(int value) {
		OnPropertyChanged(nameof(HasBehind));
	}

	private void Refresh() {
		var branch = Service.Branch;
		IsAvailable = Service.IsAvailable;
		BranchName = branch.Name;
		Ahead = branch.Ahead;
		Behind = branch.Behind;

		var fetched = Service.LastFetch is { } at ? $"Last fetched {at:HH:mm}" : "Not fetched yet";
		ToolTip = branch.HasUpstream
			? $"{branch.Name}: {branch.Ahead} to push, {branch.Behind} to pull\n{fetched}\nClick to open the commit window"
			: $"{branch.Name}: no upstream branch\nClick to open the commit window";
	}
}
