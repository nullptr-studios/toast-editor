/**
 * @file CommitWindow.cs
 * @author Xein
 * @date 10 Oct 2026
 * @brief Window that hosts the commit view
 * @ingroup editor_git
 */

using Avalonia.Controls;

namespace editor.Git;

/**
 * @brief "Commit" window: 1000x640 (min 720x440), centered on the editor; disposes its view model on close
 * @ingroup editor_git
 */
public sealed class CommitWindow : Window {
	/**
	 * @brief Builds the window around a view model
	 * @param viewModel  Commit view model
	 */
	public CommitWindow(CommitViewModel viewModel) {
		Title = "Commit";
		Width = 1000;
		Height = 640;
		MinWidth = 720;
		MinHeight = 440;
		WindowStartupLocation = WindowStartupLocation.CenterOwner;
		DataContext = viewModel;
		Content = new CommitView { DataContext = viewModel };
		Closed += (_, _) => viewModel.Dispose();
	}
}
