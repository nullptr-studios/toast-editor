/**
 * @file SdkManagerWindow.axaml.cs
 * @author Xein
 * @date 12 Dec 2026
 * @brief The Manage SDKs dialog window
 * @ingroup editor_start
 */

using Avalonia.Controls;
using Avalonia.Interactivity;

namespace editor.StartWindow;

/**
 * @brief Modal opened by Manage SDKs on the start window, logic lives in SdkManagerViewModel
 * @ingroup editor_start
 */
public partial class SdkManagerWindow : Window {
	public SdkManagerWindow() {
		InitializeComponent();
		if (Design.IsDesignMode) return;

		var viewModel = new SdkManagerViewModel(this);
		DataContext = viewModel;
		SdkList.DoubleTapped += (_, _) => {
			if (SdkList.SelectedItem is SdkEntry entry) viewModel.UseCommand.Execute(entry);
		};
		Opened += async (_, _) => await viewModel.LoadAsync();
	}

	/**
	 * @brief Close button
	 * @param sender  Button
	 * @param e       Unused
	 */
	private void OnClose(object? sender, RoutedEventArgs e) => Close();
}
