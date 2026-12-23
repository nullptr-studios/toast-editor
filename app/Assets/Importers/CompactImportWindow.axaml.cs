/**
 * @file CompactImportWindow.axaml.cs
 * @author Xein
 * @date 29 Jun 2026
 * @brief Code-behind of the small import dialog shown when files are dropped on the asset browser
 * @ingroup editor_assets
 */

using Avalonia.Controls;

namespace editor.Assets.Importers;

/**
 * @brief Small import dialog for dropped files, logic lives in CompactImportWindowViewModel
 * @ingroup editor_assets
 */
public partial class CompactImportWindow : Window {
	public CompactImportWindow() {
		InitializeComponent();
	}

	/**
	 * @brief Opens the dialog
	 * @param vm  Prepared view model
	 */
	public CompactImportWindow(CompactImportWindowViewModel vm) : this() {
		DataContext = vm;
		Loaded += (_, _) => vm.SetWindow(this);
	}
}
