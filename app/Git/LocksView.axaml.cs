/**
 * @file LocksView.axaml.cs
 * @author Xein
 * @date 10 Oct 2026
 * @brief Code-behind of the Locks panel
 * @ingroup editor_git
 */

using Avalonia.Controls;

namespace editor.Git;

/**
 * @brief The Locks dock panel: every LFS lock with its owner's avatar, all logic is in LocksViewModel
 * @ingroup editor_git
 */
public partial class LocksView : UserControl {
	public LocksView() {
		InitializeComponent();
	}
}
