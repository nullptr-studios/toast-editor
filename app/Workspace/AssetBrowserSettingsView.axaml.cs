/**
 * @file AssetBrowserSettingsView.axaml.cs
 * @author Xein
 * @date 24 Nov 2026
 * @brief Code-behind for the asset browser page of Project Settings
 * @ingroup editor_workspace
 */

using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace editor.Workspace;

/**
 * @brief View for AssetBrowserSettingsViewModel; all logic lives in the view model
 * @ingroup editor_workspace
 */
public partial class AssetBrowserSettingsView : UserControl {
	public AssetBrowserSettingsView() {
		InitializeComponent();
	}

	private void InitializeComponent() {
		AvaloniaXamlLoader.Load(this);
	}
}
