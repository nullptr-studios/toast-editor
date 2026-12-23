/**
 * @file ImportWindow.axaml.cs
 * @author Xein
 * @date 05 Jun 2026
 * @brief Code-behind of the full import window
 * @ingroup editor_assets
 */

using Avalonia.Controls;

namespace editor.Assets.Importers;

/**
 * @brief Full import window: source tree on the left, importer settings on the right; logic lives in ImportWindowViewModel
 * @ingroup editor_assets
 */
public partial class ImportWindow : Window {
	public ImportWindow() : this(null) { }

	/**
	 * @brief Opens the window
	 * @param destination  Content folder to import into, or null to pick one
	 */
	public ImportWindow(string? destination) {
		InitializeComponent();
		DataContext = new ImportWindowViewModel(destination);
		Loaded += (_, _) => ((ImportWindowViewModel)DataContext!).SetWindow(this);
	}
}
