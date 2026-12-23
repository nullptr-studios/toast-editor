/**
 * @file PlayWindow.axaml.cs
 * @author Xein
 * @date 06 Jul 2026
 * @brief Separate window the game runs in for "Play in window" mode
 * @ingroup editor_workspace
 */

using Avalonia.Controls;

namespace editor.Workspace;

/**
 * @brief 1280x720 window holding a single ViewportControl in play mode
 *
 * WorkspaceViewModel creates it for PlayState::PlayingExternal with itself as DataContext. Closing the
 * window stops play mode.
 * @ingroup editor_workspace
 */
public partial class PlayWindow : Window {
	public PlayWindow() {
		InitializeComponent();
	}
}
