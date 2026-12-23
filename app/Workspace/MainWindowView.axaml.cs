/**
 * @file MainWindowView.axaml.cs
 * @author Xein
 * @date 2 Jun 2026
 * @brief Code-behind for the editor's main window: title bar, menus, toast zone drawer and global keys
 * @ingroup editor_workspace
 */

using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Transformation;
using Avalonia.Threading;
using editor.Assets;
using editor.Components.Modals;
using editor.Engine;
using editor.Extensions;
using StartWindowNS = editor.StartWindow;

namespace editor.Workspace;

/**
 * @brief The main editor window
 *
 * Window-level keys, handled on the tunnel pass so they work wherever focus is (not while a text box has
 * focus, and not while the game owns input):
 * | Key | Action |
 * |---|---|
 * | hold Space | show the toast zone drawer while held |
 * | Ctrl+Space | pin the drawer open (press again to unpin) |
 * | Ctrl+Q | close the project and go back to the start window |
 * | Ctrl+Shift+Q | quit the editor |
 * | Q/E/R/T/Y/F/G | gizmo hotkeys for the active tab (ToolShortcuts) |
 * | Ctrl+Z, Ctrl+Y, Delete, Ctrl+D, ... | edit shortcuts (EditShortcuts) when focus is in the workspace |
 *
 * The other menu shortcuts (Ctrl+S, F5, ...) are KeyBindings in the XAML and run MainWindowViewModel commands.
 * The Tools menu gets extension tools added each time it opens; the Window menu lists saved layouts.
 * Closing with unsaved work asks first (MainWindowViewModel::ConfirmCloseAllAsync).
 * @mainthread
 * @ingroup editor_workspace
 */
public partial class MainWindowView : Window {
	private const int StaticWindowMenuItems = 4;
	private readonly ToastEngine? m_toast;
	private readonly Border? m_toastBorder;

	private bool m_isResizing;
	private double m_resizeStartH;
	private double m_resizeStartY;
	private bool m_returningToStart;
	private bool m_closeConfirmed; // the unsaved changes were already dealt with, so closing goes straight through
	private CancellationTokenSource? m_toastCts;
	private IDisposable? m_activeWatch;
	private IDisposable? m_stateWatch;

	public MainWindowView() {
		InitializeComponent();
		m_toastBorder = this.FindControl<Border>("ToastZoneBorder");
		WireResizeHandle();
		WireWindowMenu();
		DataContextChanged += OnDataContextChanged;
	}

	/**
	 * @brief Runtime constructor: hooks keys, reclaims the engine on activation, and reports focus/minimize to the engine
	 * @param toast Engine; owned by the window from here on
	 */
	public MainWindowView(ToastEngine toast) {
		InitializeComponent();
		m_toast = toast;
		Focusable = true; // gives focus somewhere to go when it has to leave the dock content
		m_toastBorder = this.FindControl<Border>("ToastZoneBorder");
		WireResizeHandle();
		WireWindowMenu();
		DataContextChanged += OnDataContextChanged;

		AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
		AddHandler(KeyUpEvent, OnKeyUp, RoutingStrategies.Tunnel);

		Activated += (_, _) => {
			(DataContext as MainWindowViewModel)?.ReclaimEngine();
			// coming back from Explorer or git: files may have been added or deleted behind our back
			_ = AssetDatabase.CatchUpExternalChanges();
		};

		m_activeWatch = IsActiveProperty.Changed.AddClassHandler<Window>((_, _) => QueueWindowStatePush());
		m_stateWatch = WindowStateProperty.Changed.AddClassHandler<Window>((_, _) => QueueWindowStatePush());
	}

	private void WireResizeHandle() {
		var handle = this.FindControl<Border>("ToastResizeHandle");
		if (handle is null) return;
		handle.PointerPressed += OnResizePointerPressed;
		handle.PointerMoved += OnResizePointerMoved;
		handle.PointerReleased += OnResizePointerReleased;
		handle.PointerCaptureLost += (_, _) => m_isResizing = false;
	}

	/**
	 * @brief Starts a drawer resize on left press
	 * @param sender The handle
	 * @param e      Press event
	 */
	private void OnResizePointerPressed(object? sender, PointerPressedEventArgs e) {
		if (m_toastBorder is null) return;
		if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
		m_isResizing = true;
		m_resizeStartY = e.GetPosition(this).Y;
		m_resizeStartH = m_toastBorder.Height;
		e.Pointer.Capture(sender as Border);
		e.Handled = true;
	}

	/**
	 * @brief Resizes the drawer, keeping it between 100 px and the window height minus 100 px
	 * @param sender The handle
	 * @param e      Move event
	 */
	private void OnResizePointerMoved(object? sender, PointerEventArgs e) {
		if (!m_isResizing || m_toastBorder is null) return;
		if (DataContext is not MainWindowViewModel vm) return;
		var delta = e.GetPosition(this).Y - m_resizeStartY;
		vm.ToastZoneHeight = Math.Clamp(m_resizeStartH - delta, 100, Bounds.Height - 100);
	}

	/**
	 * @brief Ends the resize
	 * @param sender The handle
	 * @param e      Release event
	 */
	private void OnResizePointerReleased(object? sender, PointerReleasedEventArgs e) {
		m_isResizing = false;
		e.Pointer.Capture(null);
	}

	/**
	 * @brief Hooks the view model and parks the drawer off-screen below the window
	 * @param sender Unused
	 * @param e      Unused
	 */
	private void OnDataContextChanged(object? sender, EventArgs e) {
		if (DataContext is not MainWindowViewModel vm) return;
		vm.PropertyChanged += OnViewModelPropertyChanged;

		if (m_toastBorder is not null)
			m_toastBorder.RenderTransform = TransformOperations.Parse($"translateY({vm.ToastZoneHeight}px)");
	}

	/**
	 * @brief Slides the drawer in or out when ToastZoneActive changes
	 * @param sender The view model
	 * @param e      Changed property
	 */
	private async void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e) {
		if (e.PropertyName != nameof(MainWindowViewModel.ToastZoneActive)) return;
		var active = (DataContext as MainWindowViewModel)?.ToastZoneActive ?? false;

		// the toast zone takes the keyboard
		if (active) Focus();
		await AnimateToastZone(active);
	}

	/**
	 * @brief Slides the drawer up from below the window, or down and then hides it
	 *
	 * The slide itself is a CSS-like transition on RenderTransform set in XAML; this only flips the
	 * transform. Showing waits one render pass so the start position is drawn before the transform
	 * changes; hiding waits 220 ms (the transition length) before collapsing it. A newer call cancels the
	 * older one.
	 * @param show True to show
	 * @return Completes when the animation is set up or finished
	 */
	private async Task AnimateToastZone(bool show) {
		if (m_toastBorder is null) return;

		m_toastCts?.Cancel();
		m_toastCts = new CancellationTokenSource();
		var ct = m_toastCts.Token;

		var h = m_toastBorder.Height;

		if (show) {
			m_toastBorder.IsVisible = true;
			m_toastBorder.RenderTransform = TransformOperations.Parse($"translateY({h}px)");
			await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
			if (ct.IsCancellationRequested) return;
			m_toastBorder.RenderTransform = TransformOperations.Parse("translateY(0)");
		} else {
			m_toastBorder.RenderTransform = TransformOperations.Parse($"translateY({h}px)");
			try {
				await Task.Delay(220, ct);
				m_toastBorder.IsVisible = false;
			} catch (OperationCanceledException) { }
		}
	}

	/**
	 * @brief Restores the last session (tabs and layout) once the window is open
	 * @param e Event args
	 */
	protected override void OnOpened(EventArgs e) {
		base.OnOpened(e);
		(DataContext as MainWindowViewModel)?.RestoreSession();
	}

	/**
	 * @brief Holds the close to ask about unsaved work; otherwise saves the session layout
	 * @param e Close args; canceled while the question is open
	 */
	protected override void OnClosing(WindowClosingEventArgs e) {
		base.OnClosing(e);
		if (e.Cancel) return;

		if (!m_closeConfirmed && DataContext is MainWindowViewModel vm && vm.HasUnsavedWork()) {
			e.Cancel = true;
			_ = ConfirmThenCloseAsync(vm);
			return;
		}

		(DataContext as MainWindowViewModel)?.SaveSessionLayout();
	}

	/**
	 * @brief Asks Save / Don't Save / Cancel for unsaved tabs, then closes for real
	 * @param vm Main view model
	 * @return Completes when answered
	 */
	private async Task ConfirmThenCloseAsync(MainWindowViewModel vm) {
		if (!await vm.ConfirmCloseAllAsync(this)) return;
		m_closeConfirmed = true;
		Close();
	}

	/**
	 * @brief Disposes the view model, then the engine once this window's last message is handled; resets the
	 *        project after that when going back to the start window
	 *
	 * Closed is raised while Windows is still delivering the window's WM_DESTROY, and an extension can have
	 * subclassed the window (toast-input does, for trackpad gestures), which puts that extension's code further
	 * up this call stack. Destroying the engine unloads the extension libraries, so doing it here made the
	 * editor return into unmapped memory and die on File > Close project whenever a viewport was open.
	 * @param e Event args
	 */
	protected override void OnClosed(EventArgs e) {
		base.OnClosed(e);
		m_activeWatch?.Dispose();
		m_stateWatch?.Dispose();
		(DataContext as MainWindowViewModel)?.Dispose();
		ToastEngine.DisposeAfterMessage(m_toast, m_returningToStart ? ProjectContext.Reset : null);
	}

	// posted since focus change deactivates one window before activating the other
	private void QueueWindowStatePush() {
		Dispatcher.UIThread.Post(PushWindowState, DispatcherPriority.Background);
	}

	private void PushWindowState() {
		var focused = Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop
			? desktop.Windows.Any(w => w.IsActive)
			: IsActive;
		// only the main window hides the viewport
		ToastEngine.SetWindowState(focused, WindowState == WindowState.Minimized);
	}

	/**
	 * @brief Keeps the menu clear of the OS caption buttons area
	 *
	 * The WindowState branch is a leftover; its only statement is commented out.
	 * @param change Changed property
	 */
	protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
		base.OnPropertyChanged(change);
		if (change.Property == WindowDecorationMarginProperty && MenuBorder is not null) {
			var margin = (Thickness)change.NewValue!;
			MenuBorder.Margin = new Thickness(margin.Left, 0, 0, 0);
		}
		
		if (change.Property == WindowStateProperty) {
			if (DataContext is not MainWindowViewModel vm) return;
			// vm.WindowState = WindowState;
		}
	}

	/**
	 * @brief Drags the window by the custom title bar
	 * @param sender Unused
	 * @param e      Press event
	 */
	private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e) {
		if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
			BeginMoveDrag(e);
	}

	/**
	 * @brief Title bar minimize button
	 * @param sender Unused
	 * @param e      Unused
	 */
	private void OnMinimize(object? sender, RoutedEventArgs e) {
		WindowState = WindowState.Minimized;
	}

	/**
	 * @brief Title bar maximize/restore toggle
	 * @param sender Unused
	 * @param e      Unused
	 */
	private void OnMaximize(object? sender, RoutedEventArgs e) {
		WindowState = WindowState == WindowState.Maximized
			? WindowState.Normal
			: WindowState.Maximized;
	}

	/**
	 * @brief Title bar close button (goes through the unsaved-work check)
	 * @param sender Unused
	 * @param e      Unused
	 */
	private void OnClose(object? sender, RoutedEventArgs e) {
		Close();
	}

	/**
	 * @brief Window > Maximize
	 * @param sender Unused
	 * @param e      Unused
	 */
	private void OnMenuMaximize(object? sender, RoutedEventArgs e) {
		WindowState = WindowState.Maximized;
	}

	/**
	 * @brief Window > Restore
	 * @param sender Unused
	 * @param e      Unused
	 */
	private void OnMenuRestore(object? sender, RoutedEventArgs e) {
		WindowState = WindowState.Normal;
	}

	private void WireExtensionMenu() {
		if (this.FindControl<MenuItem>("ToolsMenu") is { } menu)
			menu.SubmenuOpened += (_, _) => RebuildExtensionTools(menu);
	}

	// side panels of extensions go above the divider and bottom tools at the end
	/**
	 * @brief Replaces the extension items in the Tools menu: side-panel tools above the divider, drawer tools at the end
	 * @param menu The Tools menu
	 */
	private void RebuildExtensionTools(MenuItem menu) {
		if (DataContext is not MainWindowViewModel vm) return;
		var items = menu.Items;
		foreach (var old in items.OfType<Control>().Where(i => Equals(i.Tag, "extension-tool")).ToList()) items.Remove(old);

		var divider = items.OfType<Control>().FirstOrDefault(i => i.Name == "ToolsDivider");
		var at = divider is null ? items.Count : items.IndexOf(divider);
		foreach (var tool in vm.ExtensionSideTools) items.Insert(at++, ExtensionToolItem(vm, tool));
		foreach (var tool in vm.ExtensionToastTools) items.Add(ExtensionToolItem(vm, tool));
	}

	/**
	 * @brief A checkable menu item for an extension tool, with its Lucide icon if the name parses
	 * @param vm   Main view model
	 * @param tool Tool placeholder
	 * @return Item that toggles the tool
	 */
	private static MenuItem ExtensionToolItem(MainWindowViewModel vm, ExtensionToastDockable tool) {
		var id = tool.Id;
		var item = new MenuItem {
			Header = tool.Title,
			Tag = "extension-tool",
			ToggleType = MenuItemToggleType.CheckBox,
			IsChecked = vm.IsExtensionToolVisible(id)
		};
		if (Enum.TryParse<Lucide.Avalonia.LucideIconKind>(tool.Tool?.Icon, true, out var kind))
			item.Icon = new Lucide.Avalonia.LucideIcon { Kind = kind, Size = 14, StrokeWidth = 2 };
		item.Click += (_, _) => vm.ToggleExtensionTool(id);
		return item;
	}

	private void WireWindowMenu() {
		WireExtensionMenu();
		if (this.FindControl<MenuItem>("WindowMenu") is { } menu)
			menu.SubmenuOpened += (_, _) => RebuildWindowMenu();
	}

	/**
	 * @brief Rebuilds the Window menu's layout section
	 *
	 * After the fixed items: Default plus every saved layout as radio items (disabled while playing),
	 * then Save Layout As..., Save Layout and Delete Layout... (the last two disabled for Default), then
	 * Reset to Default.
	 */
	private void RebuildWindowMenu() {
		MaximizeItem.IsEnabled = WindowState != WindowState.Maximized;
		RestoreItem.IsEnabled = WindowState != WindowState.Normal;

		if (DataContext is not MainWindowViewModel vm) return;

		var items = WindowMenu.Items;
		while (items.Count > StaticWindowMenuItems)
			items.RemoveAt(StaticWindowMenuItems);

		var canSwitch = !WorkspaceViewModel.AnyPlayActive;

		items.Add(MakeLayoutItem(vm, LayoutStore.DefaultName, canSwitch));
		foreach (var name in vm.LayoutNames) items.Add(MakeLayoutItem(vm, name, canSwitch));

		items.Add(new Separator());
		items.Add(new MenuItem {
			Header = "_Save Layout As...",
			Command = vm.SaveLayoutAsCommand
		});
		items.Add(new MenuItem {
			Header = "Save _Layout",
			Command = vm.SaveLayoutCommand,
			IsEnabled = vm.CanModifyActiveLayout
		});
		items.Add(new MenuItem {
			Header = "_Delete Layout...",
			Command = vm.DeleteLayoutCommand,
			CommandParameter = vm.ActiveLayoutName,
			IsEnabled = vm.CanModifyActiveLayout
		});
		items.Add(new Separator());
		items.Add(new MenuItem {
			Header = "_Reset to Default",
			Command = vm.ResetLayoutCommand,
			IsEnabled = canSwitch
		});
	}

	/**
	 * @brief A radio item that applies a named layout
	 * @param vm      Main view model
	 * @param name    Layout name
	 * @param enabled False while a play session runs
	 * @return The item
	 */
	private static MenuItem MakeLayoutItem(MainWindowViewModel vm, string name, bool enabled) {
		return new MenuItem {
			Header = name,
			ToggleType = MenuItemToggleType.Radio,
			IsChecked = string.Equals(name, vm.ActiveLayoutName, StringComparison.Ordinal),
			IsEnabled = enabled,
			Command = vm.ApplyNamedLayoutCommand,
			CommandParameter = name
		};
	}

	/**
	 * @brief Opens a URL in the default browser
	 * @param url Address
	 */
	private static void OpenUrl(string url) {
		Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
	}

	/**
	 * @brief Help > Documentation
	 * @param sender Unused
	 * @param e      Unused
	 */
	private void OnOpenDocumentation(object? sender, RoutedEventArgs e) {
		OpenUrl("https://docs.nullptr.es");
	}

	/**
	 * @brief Help > GitHub repository
	 * @param sender Unused
	 * @param e      Unused
	 */
	private void OnOpenGithubRepository(object? sender, RoutedEventArgs e) {
		OpenUrl("https://github.com/nullptr-studios/toast-engine");
	}

	/**
	 * @brief Help > project board
	 * @param sender Unused
	 * @param e      Unused
	 */
	private void OnOpenGithubProject(object? sender, RoutedEventArgs e) {
		OpenUrl("https://github.com/orgs/nullptr-studios/projects/6");
	}

	/**
	 * @brief Help > Report a bug (the bug board)
	 * @param sender Unused
	 * @param e      Unused
	 */
	private void OnOpenReportBug(object? sender, RoutedEventArgs e) {
		OpenUrl("https://github.com/orgs/nullptr-studios/projects/7");
	}

	/**
	 * @brief Help > About
	 * @param sender Unused
	 * @param e      Unused
	 */
	private void OnOpenAbout(object? sender, RoutedEventArgs e) {
		new AboutWindow().Show(this);
	}

	/**
	 * @brief File > Close Project (Ctrl+Q): checks unsaved work, opens the start window, closes this one
	 * @param sender Unused
	 * @param e      Unused
	 */
	private async void OnCloseProject(object? sender, RoutedEventArgs e) {
		if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop) return;

		if (DataContext is MainWindowViewModel vm) {
			if (!await vm.ConfirmCloseAllAsync(this)) return;
			m_closeConfirmed = true;
		}

		m_returningToStart = true;
		var startWindow = new StartWindowNS.StartWindow { DataContext = new StartWindowNS.StartWindowViewModel() };
		desktop.MainWindow = startWindow;
		startWindow.Show();
		Close();
	}

	/**
	 * @brief File > Quit (Ctrl+Shift+Q)
	 * @param sender Unused
	 * @param e      Unused
	 */
	private void OnQuitEditor(object? sender, RoutedEventArgs e) {
		Close();
	}

	// typing takes priority
	private bool IsTextInputFocused() {
		return FocusManager?.GetFocusedElement() is TextBox;
	}

	/**
	 * @brief Window-wide key handling (tunnel pass), see the class table
	 * @param sender Unused
	 * @param e      Key event
	 */
	private void OnKeyDown(object? sender, KeyEventArgs e) {
		if (!IsTextInputFocused() && !PlayModeShortcuts.Blocked) {
			if (e.Key == Key.Q && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift)) {
				e.Handled = true;
				OnQuitEditor(null, e);
				return;
			}

			if (e.Key == Key.Q && e.KeyModifiers == KeyModifiers.Control) {
				e.Handled = true;
				OnCloseProject(null, e);
				return;
			}

			if (RunEditShortcut(e) || RunToolShortcut(e)) return;
		}

		// during play the game owns the keyboard
		if (e.Key != Key.Space || IsTextInputFocused() || PlayModeShortcuts.Blocked) return;
		e.Handled = true;

		if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
			(DataContext as MainWindowViewModel)?.PinToastZone();
		else
			(DataContext as MainWindowViewModel)?.ShowToastZone(true);
	}

	/**
	 * @brief Runs gizmo hotkeys on the active tab, unless the drawer is open
	 * @param e Key event
	 * @return True if handled
	 */
	private bool RunToolShortcut(KeyEventArgs e) {
		if (DataContext is not MainWindowViewModel { Hierarchy.ActiveWorkspace: { } workspace } vm) return false;
		if (vm.ToastZoneActive && !ShortcutScope.InsideWorkspaceView(FocusManager?.GetFocusedElement())) return false;
		return ToolShortcuts.Run(e, workspace);
	}

	/**
	 * @brief Runs edit shortcuts (undo, redo, delete, duplicate, ...) when focus is somewhere that targets the workspace
	 * @param e Key event
	 * @return True if handled
	 */
	private bool RunEditShortcut(KeyEventArgs e) {
		if (DataContext is not MainWindowViewModel vm) return false;
		// with the drawer open the keys go to the workspace only when focus is in one of its views: a pinned
		// drawer used to swallow Ctrl+Z and the gizmo keys even while you worked in the viewport
		var focused = FocusManager?.GetFocusedElement();
		if (vm.ToastZoneActive ? !ShortcutScope.InsideWorkspaceView(focused) : !ShortcutScope.TargetsWorkspace(focused))
			return false;

		return EditShortcuts.Run(e, vm.History?.UndoCommand, vm.History?.RedoCommand, vm.Hierarchy);
	}

	/**
	 * @brief Releasing Space hides the drawer again (unless it was Ctrl+Space, which pins)
	 * @param sender Unused
	 * @param e      Key event
	 */
	private void OnKeyUp(object? sender, KeyEventArgs e) {
		if (e.Key != Key.Space || IsTextInputFocused() || PlayModeShortcuts.Blocked) return;
		e.Handled = true;

		if (!e.KeyModifiers.HasFlag(KeyModifiers.Control))
			(DataContext as MainWindowViewModel)?.ShowToastZone(false);
	}
}
