/**
 * @file ProjectSettingsView.axaml.cs
 * @author Xein
 * @date 22 Sep 2026
 * @brief Code-behind for the Project Settings view: nav tree on the left, page on the right
 * @ingroup editor_workspace
 */

// ProjectSettingsView.axaml.cs
// 22 Sep 2026
//

using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using editor.Settings;

namespace editor.Workspace;

/**
 * @brief Project Settings layout with a resizable nav column
 *
 * The nav column width comes from SettingsPanelState and is saved when the splitter drag ends. While the
 * view is attached, the view model polls for outside changes to the settings files.
 * @see ProjectSettingsViewModel
 * @ingroup editor_workspace
 */
public partial class ProjectSettingsView : UserControl {
	public ProjectSettingsView() {
		InitializeComponent();

		var columns = this.FindControl<Grid>("Columns")!;
		var splitter = this.FindControl<GridSplitter>("NavSplitter")!;

		AttachedToVisualTree += (_, _) => {
			columns.ColumnDefinitions[0].Width = new GridLength(SettingsPanelState.Current.NavWidth);
			(DataContext as ProjectSettingsViewModel)?.StartPolling();
			(DataContext as ProjectSettingsViewModel)?.RebuildExtensionPanels();
		};
		splitter.DragCompleted += (_, _) => {
			SettingsPanelState.Current.NavWidth = columns.ColumnDefinitions[0].ActualWidth;
			SettingsPanelState.Current.Save();
		};
		DetachedFromVisualTree += (_, _) => {
			(DataContext as ProjectSettingsViewModel)?.StopPolling();
			(DataContext as ProjectSettingsViewModel)?.ReleaseExtensionPanels();
		};
	}

	/**
	 * @brief Clicking a nav row opens its page
	 * @param sender Row whose DataContext is a SettingsNavItem
	 * @param e      Unused
	 */
	private void OnNavPressed(object? sender, PointerPressedEventArgs e) {
		if (sender is Control { DataContext: SettingsNavItem item } && DataContext is ProjectSettingsViewModel vm) vm.SelectNav(item);
	}

	/**
	 * @brief Clicking the chevron of a row with children expands or collapses it without opening the page
	 * @param sender Chevron whose DataContext is a SettingsNavItem
	 * @param e      Marked handled so the row click doesn't also fire
	 */
	private void OnNavChevronPressed(object? sender, PointerPressedEventArgs e) {
		if (sender is Control { DataContext: SettingsNavItem item } && DataContext is ProjectSettingsViewModel vm && item.HasChildren) {
			vm.ToggleNav(item);
			e.Handled = true;
		}
	}

	private void InitializeComponent() {
		AvaloniaXamlLoader.Load(this);
	}
}
