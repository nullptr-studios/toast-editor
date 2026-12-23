/**
 * @file ExtensionToastDockable.cs
 * @author Xein
 * @date 08 Dec 2026
 * @brief Dock placeholder that hosts an extension's ToastTool and survives extension reloads
 * @ingroup editor_extensions
 */

using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Dock.Model.Mvvm.Controls;

namespace editor.Extensions;

/**
 * @brief Dock tool that stands in for an extension ToastTool, whether or not the extension is loaded
 *
 * The dock factories create one per tool id the first time they see it, or
 * when a saved layout mentions it, and keep it for the session. While the
 * extension is missing it shows a gray italic message. ViewLocator maps it to
 * an ExtensionToastHost. It can't be pinned or floated.
 *
 * @ingroup editor_extensions
 * @mainthread
 */
public sealed class ExtensionToastDockable : Tool {
	/**
	 * @brief Creates the placeholder in its "not loaded" state
	 * @param id     Tool id
	 * @param title  Tab title until a tool attaches
	 */
	public ExtensionToastDockable(string id, string title) {
		Id = id;
		Title = title;
		CanPin = false;
		CanFloat = false;
		View = Placeholder("The editor tools of this extension are not loaded (it is disabled, failed to build or is still building)");
	}

	public ToastTool? Tool { get; private set; }
	public Control View { get; private set; }

	public event Action? ViewChanged;

	public bool IsDirty => Tool?.IsDirty ?? false;

	/**
	 * @brief Attaches a freshly loaded tool and builds its view
	 * @param tool  New tool instance; its CreateView() is called here
	 */
	public void Attach(ToastTool tool) {
		Tool = tool;
		Title = tool.Title;
		try {
			View = tool.CreateView();
		} catch (Exception ex) {
			editor.Engine.Log.Error($"{tool.Id}: CreateView failed: {ex}");
			View = Placeholder("The tool failed to create its view: " + ex.Message);
		}

		ViewChanged?.Invoke();
	}

	/**
	 * @brief Drops the tool and shows @p message instead, e.g. "Reloading the tool..."
	 * @param message  Placeholder text
	 */
	public void Detach(string message) {
		Tool = null;
		View = Placeholder(message);
		ViewChanged?.Invoke();
	}

	/**
	 * @brief Centered muted italic text on Bg2
	 * @param text  Message
	 * @return The control
	 */
	private static Control Placeholder(string text) {
		return new Border {
			Background = Brush("Bg2"),
			Child = new TextBlock {
				Text = text,
				Foreground = Brush("TextMuted"),
				FontStyle = FontStyle.Italic,
				HorizontalAlignment = HorizontalAlignment.Center,
				VerticalAlignment = VerticalAlignment.Center
			}
		};
	}

	/**
	 * @brief Theme brush by key
	 * @param key  Resource key
	 * @return The brush, or gray if missing
	 */
	private static IBrush Brush(string key) {
		return Application.Current is { } app && app.TryGetResource(key, app.ActualThemeVariant, out var value) && value is IBrush brush
			? brush
			: Brushes.Gray;
	}
}

/**
 * @brief Shows an ExtensionToastDockable's view and follows it when it changes
 *
 * A control can only have one parent, and the same tool view can be wanted
 * by the dock and by an ExtensionToolWindow. The host that shows it last takes
 * it; the previous host is left empty.
 *
 * @ingroup editor_extensions
 * @mainthread
 */
public sealed class ExtensionToastHost : ContentControl {
	private readonly ExtensionToastDockable m_dockable;

	/**
	 * @brief Shows the current view and subscribes while attached to the visual tree
	 * @param dockable  Placeholder
	 */
	public ExtensionToastHost(ExtensionToastDockable dockable) {
		m_dockable = dockable;
		HorizontalContentAlignment = HorizontalAlignment.Stretch;
		VerticalContentAlignment = VerticalAlignment.Stretch;
		Show();
		m_dockable.ViewChanged += Show;
		DetachedFromVisualTree += (_, _) => m_dockable.ViewChanged -= Show;
		AttachedToVisualTree += (_, _) => {
			m_dockable.ViewChanged -= Show;
			m_dockable.ViewChanged += Show;
			Show();
		};
	}

	private void Show() {
		// A control has one parent, so detach it from the old host first.
		if (m_dockable.View.Parent is ContentControl previous && !ReferenceEquals(previous, this)) previous.Content = null;
		Content = m_dockable.View;
	}
}
