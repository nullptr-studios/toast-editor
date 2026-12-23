/**
 * @file ExtensionsView.axaml.cs
 * @author Xein
 * @date 13 Dec 2026
 * @brief Code-behind for the Extensions page of Project Settings
 * @ingroup editor_workspace
 */

using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace editor.Workspace;

/**
 * @brief Extensions page; refreshes the list every time it's shown
 * @see ExtensionsViewModel
 * @ingroup editor_workspace
 */
public partial class ExtensionsView : UserControl {
	public ExtensionsView() {
		InitializeComponent();
		AttachedToVisualTree += (_, _) => (DataContext as ExtensionsViewModel)?.Refresh();
	}

	private void InitializeComponent() {
		AvaloniaXamlLoader.Load(this);
	}
}
