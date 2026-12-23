/**
 * @file ProjectSettingsWindow.cs
 * @author Xein
 * @date 22 Sep 2026
 * @brief The Project Settings window shell
 * @ingroup editor_workspace
 */

using Avalonia.Controls;
using editor.Assets;
using editor.Engine;
using editor.Settings;

namespace editor.Workspace;

/**
 * @brief Window around ProjectSettingsView that remembers its size
 *
 * Minimum size is 640x460. The size is saved to SettingsPanelState on close, but only when the window
 * isn't maximized, so a maximized session doesn't overwrite the normal size.
 * @ingroup editor_workspace
 */
public sealed class ProjectSettingsWindow : Window {
	/**
	 * @brief Builds the window centered on its owner
	 * @param viewModel Settings view model, shared with the view
	 */
	public ProjectSettingsWindow(ProjectSettingsViewModel viewModel) {
		var state = SettingsPanelState.Current;
		Title = "Project Settings";
		Width = state.WindowWidth;
		Height = state.WindowHeight;
		MinWidth = 640;
		MinHeight = 460;
		WindowStartupLocation = WindowStartupLocation.CenterOwner;
		DataContext = viewModel;
		Content = new ProjectSettingsView { DataContext = viewModel };

		Closing += (_, _) => {
			// write whatever was changed, so closing the window never loses edits; the Save button is
			// only there to save without closing
			if (ToastSettings.Save()) ProjectContext.RefreshLanguages();
			else Log.Warn("Settings could not be saved when the window closed");
			if (WindowState != WindowState.Normal) return;
			state.WindowWidth = Width;
			state.WindowHeight = Height;
			state.Save();
		};
	}
}
