/**
 * @file SchemaView.axaml.cs
 * @author Xein
 * @brief View for the Schema Editor (SchemaViewModel): Properties and Types tabs of field definitions
 * @ingroup editor_editors
 * @date 27 Jun 2026
 */

using Avalonia.Controls;

namespace editor.Editors;

/**
 * @brief View for the Schema Editor (SchemaViewModel): Properties and Types tabs of field definitions
 *
 * All the UI is in SchemaView.axaml; DockFactory makes the view model and the dock's view locator
 * pairs them.
 * @ingroup editor_editors
 */
public partial class SchemaView : UserControl {
	public SchemaView() {
		InitializeComponent();
	}
}
