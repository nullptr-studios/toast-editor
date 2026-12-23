/**
 * @file ViewportToolHost.cs
 * @author Xein
 * @date 08 Dec 2026
 * @brief Active viewport tool state, input routing to it, and the tool strip over the viewport
 * @ingroup editor_extensions
 */

using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Lucide.Avalonia;

namespace editor.Extensions;

/**
 * @brief Tracks which ViewportTool is active and feeds it viewport input
 *
 * ViewportControl calls Pointer() and Key() before its own camera and gizmo
 * handling; a true return stops the event there. There's one active tool for
 * the whole editor, not one per viewport.
 *
 * @ingroup editor_extensions
 * @mainthread
 */
public static class ViewportToolHost {
	private static readonly ToolContext s_context = new();

	public static ViewportTool? Active { get; private set; }

	public static event Action? ActiveChanged;

	public static string? Status { get; private set; }
	public static event Action? StatusChanged;

	/**
	 * @brief Switches tools: deactivates the old one, clears the status, activates @p tool
	 *
	 * If Activated() throws, the error is logged and no tool stays active.
	 *
	 * @param tool  Tool to activate, or null to turn tools off
	 */
	public static void Activate(ViewportTool? tool) {
		if (ReferenceEquals(tool, Active)) return;
		var previous = Active;
		Active = null;
		try {
			previous?.Deactivated();
		} catch (Exception ex) {
			editor.Engine.Log.Warn($"{previous?.Id}: Deactivated failed: {ex.Message}");
		}

		SetStatus(null);
		Active = tool;
		try {
			tool?.Activated(s_context);
		} catch (Exception ex) {
			editor.Engine.Log.Error($"{tool?.Id}: Activated failed: {ex}");
			Active = null;
		}

		ActiveChanged?.Invoke();
	}

	/**
	 * @brief Sets #Status
	 * @param message  Text, or null
	 */
	internal static void SetStatus(string? message) {
		Status = message;
		StatusChanged?.Invoke();
	}

	/**
	 * @brief Hands a pointer event to the active tool
	 * @param kind   What happened
	 * @param point  Position relative to the viewport control
	 * @param size   Viewport size, for the normalized U and V
	 * @param e      Avalonia event, for buttons and modifiers
	 * @param wheel  Vertical wheel delta for Wheel events
	 * @return True when the tool consumed it, false with no active tool or when it threw
	 */
	public static bool Pointer(ViewportPointerKind kind, Point point, Size size, PointerEventArgs e, double wheel = 0) {
		if (Active is not { } tool) return false;
		var props = e.GetCurrentPoint(null).Properties;
		var pointer = new ViewportPointer(kind, point.X, point.Y,
			size.Width > 0 ? point.X / size.Width : 0, size.Height > 0 ? point.Y / size.Height : 0, size.Width, size.Height,
			props.IsLeftButtonPressed || (kind == ViewportPointerKind.Released && props.PointerUpdateKind == PointerUpdateKind.LeftButtonReleased),
			props.IsRightButtonPressed, props.IsMiddleButtonPressed, e.KeyModifiers, wheel);
		try {
			return tool.OnPointer(pointer);
		} catch (Exception ex) {
			editor.Engine.Log.Error($"{tool.Id}: OnPointer failed: {ex}");
			return false;
		}
	}

	/**
	 * @brief Hands a key event to the active tool
	 * @param e  Key event
	 * @return True when consumed
	 */
	public static bool Key(KeyEventArgs e) {
		if (Active is not { } tool) return false;
		try {
			return tool.OnKey(e);
		} catch (Exception ex) {
			editor.Engine.Log.Error($"{tool.Id}: OnKey failed: {ex}");
			return false;
		}
	}

	/**
	 * @brief Deactivates @p tool if it's active; called when its extension unloads
	 * @param tool  Removed tool
	 */
	internal static void Removed(ViewportTool tool) {
		if (ReferenceEquals(Active, tool)) Activate(null);
	}

	private sealed class ToolContext : IViewportToolContext {
		public void Deactivate() => Activate(null);

		/**
		 * @brief Sets the status
		 * @param message  Text, or null
		 */
		public void SetStatus(string? message) => ViewportToolHost.SetStatus(message);
	}
}

/**
 * @brief Row of toggle buttons for the extension viewport tools, at the left edge of the viewport
 *
 * Hidden when no tool is available. Each button is 30 by 30 with the tool's
 * Lucide icon at 16 px (the first letter of its name when the icon name is
 * unknown) and the tool's name as tooltip. The active tool's
 * CreateOptions() control sits to the right of the buttons, followed by its
 * status text (IViewportToolContext.SetStatus()) when it has one. Placed in
 * WorkspaceView.axaml.
 *
 * @ingroup editor_extensions
 * @mainthread
 */
public sealed class ViewportToolStrip : Border {
	private readonly StackPanel m_buttons = new() { Spacing = 2 };
	private readonly Dictionary<ViewportTool, ToggleButton> m_map = [];
	private readonly ContentControl m_options = new();
	private readonly TextBlock m_status = new() {
		FontSize = 11,
		VerticalAlignment = VerticalAlignment.Center,
		Margin = new Thickness(4, 0, 6, 0),
		IsVisible = false
	};

	public ViewportToolStrip() {
		HorizontalAlignment = HorizontalAlignment.Left;
		VerticalAlignment = VerticalAlignment.Center;
		Margin = new Thickness(8, 0, 0, 0);
		Background = Brush("Bg2");
		CornerRadius = new CornerRadius(8);
		Padding = new Thickness(3);
		IsVisible = false;
		Child = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { m_buttons, m_options, m_status } };

		var manager = EditorExtensionManager.Instance;
		manager.ViewportToolAdded += _ => Rebuild();
		manager.ViewportToolRemoved += tool => {
			ViewportToolHost.Removed(tool);
			Rebuild();
		};
		ViewportToolHost.ActiveChanged += SyncActive;
		// tools may set their status from any thread
		ViewportToolHost.StatusChanged += () => Avalonia.Threading.Dispatcher.UIThread.Post(SyncStatus);
		AttachedToVisualTree += (_, _) => Rebuild();
	}

	private void Rebuild() {
		m_buttons.Children.Clear();
		m_map.Clear();
		var tools = EditorExtensionManager.Instance.ViewportTools.Where(SafeAvailable).ToList();
		IsVisible = tools.Count > 0;
		foreach (var tool in tools) {
			var button = new ToggleButton {
				Content = Icon(tool),
				Width = 30,
				Height = 30,
				Padding = new Thickness(0),
				HorizontalContentAlignment = HorizontalAlignment.Center,
				VerticalContentAlignment = VerticalAlignment.Center,
				CornerRadius = new CornerRadius(6),
				IsChecked = ReferenceEquals(ViewportToolHost.Active, tool)
			};
			button.Classes.Add("tool");
			// The checked "tool" style turns the icon dark and leaves the background to the accent class,
			// so a tool without an accent would show a dark icon on a dark button. Red is the fallback.
			button.Classes.Add(tool.Accent.Length > 0 ? tool.Accent.ToLowerInvariant() : "red");
			ToolTip.SetTip(button, tool.Name);
			var captured = tool;
			button.IsCheckedChanged += (_, _) => {
				if (button.IsChecked == true) ViewportToolHost.Activate(captured);
				else if (ReferenceEquals(ViewportToolHost.Active, captured)) ViewportToolHost.Activate(null);
			};
			m_map[tool] = button;
			m_buttons.Children.Add(button);
		}

		SyncActive();
	}

	private void SyncStatus() {
		var status = ViewportToolHost.Status;
		m_status.Text = status ?? "";
		m_status.IsVisible = !string.IsNullOrEmpty(status);
	}

	/**
	 * @brief ViewportTool.IsAvailable, with exceptions as false
	 * @param tool  Tool
	 * @return Availability
	 */
	private static bool SafeAvailable(ViewportTool tool) {
		try {
			return tool.IsAvailable;
		} catch {
			return false;
		}
	}

	private void SyncActive() {
		foreach (var (tool, button) in m_map) button.IsChecked = ReferenceEquals(ViewportToolHost.Active, tool);
		Control? options = null;
		try {
			options = ViewportToolHost.Active?.CreateOptions();
		} catch (Exception ex) {
			editor.Engine.Log.Warn($"{ViewportToolHost.Active?.Id}: CreateOptions failed: {ex.Message}");
		}

		m_options.Content = options;
		m_options.IsVisible = options is not null;
	}

	/**
	 * @brief Button content for a tool
	 * @param tool  Tool
	 * @return Lucide icon, or a letter
	 */
	private static Control Icon(ViewportTool tool) {
		return Enum.TryParse<LucideIconKind>(tool.Icon, true, out var kind)
			? new LucideIcon { Kind = kind, Size = 16, StrokeWidth = 2.5 }
			: new TextBlock { Text = tool.Name[..1], HorizontalAlignment = HorizontalAlignment.Center };
	}

	/**
	 * @brief Theme brush by key
	 * @param key  Resource key
	 * @return The brush, or gray
	 */
	private static IBrush Brush(string key) {
		return Application.Current is { } app && app.TryGetResource(key, app.ActualThemeVariant, out var value) && value is IBrush brush ? brush : Brushes.Gray;
	}
}
