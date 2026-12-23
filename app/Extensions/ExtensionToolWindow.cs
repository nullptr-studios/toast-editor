/**
 * @file ExtensionToolWindow.cs
 * @author Xein
 * @date 08 Dec 2026
 * @brief Separate window for extension tools that set ToastTool.OpensInWindow
 * @ingroup editor_extensions
 */

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace editor.Extensions;

/**
 * @brief Window that shows one extension tool, at most one per tool
 *
 * Opens at 1500 by 920 (minimum 960 by 560), centered on the main window,
 * titled with the tool's title. It survives extension reloads: the view inside
 * is swapped like in the dock. Closing it with unsaved changes asks
 * ToastTool.ConfirmClose() first.
 *
 * @ingroup editor_extensions
 * @mainthread
 */
public sealed class ExtensionToolWindow : Window {
	private static readonly Dictionary<ExtensionToastDockable, ExtensionToolWindow> s_open = [];

	private readonly ExtensionToastDockable m_dockable;
	private bool m_confirmed;

	/**
	 * @brief Whether a window is open for @p dockable
	 * @param dockable  Placeholder
	 * @return True if open
	 */
	public static bool IsOpenFor(ExtensionToastDockable dockable) => s_open.ContainsKey(dockable);

	/**
	 * @brief Closes the window for @p dockable, asking about unsaved changes
	 * @param dockable  Placeholder
	 */
	public static void CloseFor(ExtensionToastDockable dockable) {
		if (s_open.TryGetValue(dockable, out var window)) window.Close();
	}

	/**
	 * @brief Opens the tool's window, or restores and focuses it if already open; calls ToastTool.Shown() on open
	 * @param dockable  Placeholder
	 * @param owner     Owner window, usually the main window; null for a free window
	 */
	public static void ShowFor(ExtensionToastDockable dockable, Window? owner) {
		if (s_open.TryGetValue(dockable, out var open)) {
			if (open.WindowState == WindowState.Minimized) open.WindowState = WindowState.Normal;
			open.Activate();
			return;
		}

		var window = new ExtensionToolWindow(dockable);
		s_open[dockable] = window;
		if (owner is not null) window.Show(owner);
		else window.Show();
		dockable.Tool?.Shown();
	}

	/**
	 * @brief Builds the window around an ExtensionToastHost
	 * @param dockable  Placeholder
	 */
	private ExtensionToolWindow(ExtensionToastDockable dockable) {
		m_dockable = dockable;
		Title = dockable.Title ?? dockable.Id;
		Width = 1500;
		Height = 920;
		MinWidth = 960;
		MinHeight = 560;
		WindowStartupLocation = WindowStartupLocation.CenterOwner;
		if (Application.Current?.TryFindResource("Bg2", Application.Current.ActualThemeVariant, out var bg) == true && bg is IBrush brush) Background = brush;
		Content = new ExtensionToastHost(dockable);
		Closing += OnClosing;
		Closed += (_, _) => {
			s_open.Remove(m_dockable);
			m_dockable.Tool?.Hidden();
		};
	}

	/**
	 * @brief Cancels the close of a dirty tool and asks instead
	 * @param sender  Window
	 * @param e       Close args
	 */
	private void OnClosing(object? sender, WindowClosingEventArgs e) {
		if (m_confirmed || m_dockable.Tool is not { IsDirty: true } tool) return;
		e.Cancel = true;
		_ = ConfirmThenClose(tool);
	}

	/**
	 * @brief Closes again if the tool agrees
	 * @param tool  Dirty tool
	 * @return Completes after the prompt
	 */
	private async Task ConfirmThenClose(ToastTool tool) {
		if (!await tool.ConfirmClose()) return;
		m_confirmed = true;
		Close();
	}
}
