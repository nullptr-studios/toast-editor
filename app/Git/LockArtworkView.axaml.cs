/**
 * @file LockArtworkView.axaml.cs
 * @author Xein
 * @date 10 Oct 2026
 * @brief Code-behind of the lock artwork view
 * @ingroup editor_git
 */

using Avalonia.Controls;

namespace editor.Git;

/**
 * @brief Lists lockable artwork files with checkboxes so you can lock many at once, all logic is in LockArtworkViewModel
 * @ingroup editor_git
 */
public partial class LockArtworkView : UserControl {
	public LockArtworkView() {
		InitializeComponent();
	}
}
