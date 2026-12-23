/**
 * @file LoadingPopup.axaml.cs
 * @author Xein
 * @date 09 Oct 2026
 * @brief Small borderless window showing a one-line status while something slow runs
 * @ingroup editor_components
 */

using Avalonia.Controls;

namespace editor.Components.Modals;

/**
 * @brief "Loading..." popup with a changeable message, the caller shows and closes it
 *
 * @code
 * var popup = new LoadingPopup("Importing");
 * popup.Show(owner);
 * try { await DoWork(); } finally { popup.Close(); }
 * @endcode
 * @mainthread
 * @ingroup editor_components
 */
public partial class LoadingPopup : Window {
	public LoadingPopup() : this("Loading") { }

	public LoadingPopup(string text) {
		InitializeComponent();
		Message.Text = text;
	}

	/**
	 * @brief Replaces the message
	 * @param text  New message
	 */
	public void SetText(string text) {
		Message.Text = text;
	}
}
