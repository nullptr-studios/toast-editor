/**
 * @file ViewLocator.cs
 * @author Xein
 * @date 12 May 2026
 * @brief Maps view models and dockables to their views by name
 * @ingroup editor_app
 */

using System;
using System.Diagnostics.CodeAnalysis;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Dock.Model.Core;

namespace editor;

[RequiresUnreferencedCode(
	"Default implementation of ViewLocator involves reflection which may be trimmed away.",
	Url = "https://docs.avaloniaui.net/docs/concepts/view-locator")]
/**
 * @brief Data template that finds a view for a view model by swapping "ViewModel" for "View" in its full type name
 *
 * `editor.Workspace.InspectorViewModel` becomes `editor.Workspace.InspectorView`.
 * An extension tool placeholder gets an ExtensionToastHost. Types are looked up with
 * Type.GetType(), so only views in the editor assembly are found: an extension
 * view model gets "Not Found: ..." instead, which is why extensions hand over
 * controls, not view models.
 *
 * @ingroup editor_app
 */
public class ViewLocator : IDataTemplate {
	/**
	 * @brief Creates the view
	 * @param param  View model or dockable
	 * @return The view, a "Not Found" text, or null for null
	 */
	public Control? Build(object? param) {
		if (param is null) return null;
		if (param is Extensions.ExtensionToastDockable extension) return new Extensions.ExtensionToastHost(extension);

		var name = param.GetType().FullName!.Replace("ViewModel", "View", StringComparison.Ordinal);
		var type = Type.GetType(name);

		if (type != null) return (Control)Activator.CreateInstance(type)!;

		return new TextBlock { Text = "Not Found: " + name };
	}

	/**
	 * @brief Handles view models and Dock dockables
	 * @param data  Data object
	 * @return True when Build() applies
	 */
	public bool Match(object? data) {
		return data is ViewModelBase or IDockable;
	}
}
