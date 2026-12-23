/**
 * @file LockArtworkWindow.cs
 * @author Xein
 * @date 10 Oct 2026
 * @brief Window that hosts the lock artwork view
 * @ingroup editor_git
 */

using Avalonia.Controls;

namespace editor.Git;

/**
 * @brief "Lock Artwork" window: 760x600 (min 520x360), centered on the editor; closes when the view model raises Done
 * @ingroup editor_git
 */
public sealed class LockArtworkWindow : Window {
	/**
	 * @brief Builds the window around a view model
	 * @param viewModel  Lock artwork view model
	 */
	public LockArtworkWindow(LockArtworkViewModel viewModel) {
		Title = "Lock Artwork";
		Width = 760;
		Height = 600;
		MinWidth = 520;
		MinHeight = 360;
		WindowStartupLocation = WindowStartupLocation.CenterOwner;
		DataContext = viewModel;
		Content = new LockArtworkView { DataContext = viewModel };
		viewModel.Done += Close;
	}
}
