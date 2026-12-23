/**
 * @file SignalsView.axaml.cs
 * @author Xein
 * @date 08 Sep 2026
 * @brief Code-behind for the Signals panel
 * @ingroup editor_workspace
 */

using Avalonia.Controls;
using Avalonia.Input;

namespace editor.Workspace;

/**
 * @brief Signals panel: lists the selected node's signals and their connections
 * @see SignalsViewModel
 * @ingroup editor_workspace
 */
public partial class SignalsView : UserControl {
	public SignalsView() {
		InitializeComponent();
	}

	/**
	 * @brief Double-clicking a signal row opens the connection dialog, same as its "+" button
	 * @param sender Row whose DataContext is a SignalItemViewModel
	 * @param e      Unused
	 */
	private void OnSignalDoubleTapped(object? sender, TappedEventArgs e) {
		if (sender is Control { DataContext: SignalItemViewModel signal }) signal.AddConnectionCommand.Execute(null);
	}
}
