/**
 * @file GenericView.axaml.cs
 * @author Xein
 * @brief View for the Data Editor (GenericViewModel): a header with the file and schema, then one row per field
 * @ingroup editor_editors
 * @date 27 Jun 2026
 */

using Avalonia.Controls;

namespace editor.Editors;

/**
 * @brief View for the Data Editor (GenericViewModel): a header with the file and schema, then one row per field
 *
 * All the UI is in GenericView.axaml; DockFactory makes the view model and the dock's view locator
 * pairs them.
 * @ingroup editor_editors
 */
public partial class GenericView : UserControl {
	public GenericView() {
		InitializeComponent();
	}
}
