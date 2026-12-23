/**
 * @file MessageModal.axaml.cs
 * @author Xein
 * @date 19 Jun 2026
 * @brief The general message box: icon, title, text and up to four buttons
 * @ingroup editor_components
 */

using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Lucide.Avalonia;

namespace editor.Components.Modals;

/**
 * @brief Which buttons a MessageModal shows
 * @ingroup editor_components
 */
public enum ModalButtons {
	OkOnly,
	OkCancel,
	OkNoCancel
}

/**
 * @brief Everything a MessageModal shows; only Title and Message are required
 *
 * @code
 * var answer = await new MessageModal(new ModalConfig(
 *     "Overwrite file", "level.tnode already exists.",
 *     ModalButtons.OkCancel, LucideIconKind.TriangleAlert,
 *     OkLabel: "Overwrite")).ShowDialog<bool?>(owner);
 * @endcode
 * @param Title Window title and heading
 * @param Message Body text
 * @param Buttons Button set
 * @param Icon Icon beside the text, or none
 * @param IconColor Icon brush; white if null
 * @param OkLabel OK button text
 * @param NoLabel No button text
 * @param CancelLabel Cancel button text
 * @param OkIcon Optional OK button icon
 * @param NoIcon Optional No button icon
 * @param CancelIcon Optional Cancel button icon
 * @param NoAllLabel Text for a "No to all" button (OkNoCancel only); null hides it
 * @param NoAllIcon Optional icon for it
 * @return The config (doxygen reads positional records as functions)
 * @ingroup editor_components
 */
public record ModalConfig(
	string Title,
	string Message,
	ModalButtons Buttons = ModalButtons.OkOnly,
	LucideIconKind? Icon = null,
	IBrush? IconColor = null,
	string OkLabel = "OK",
	string NoLabel = "Don't Save",
	string CancelLabel = "Cancel",
	LucideIconKind? OkIcon = null,
	LucideIconKind? NoIcon = null,
	LucideIconKind? CancelIcon = null,
	string? NoAllLabel = null,
	LucideIconKind? NoAllIcon = null
);

/**
 * @brief Bindable form of a ModalConfig
 * @ingroup editor_components
 */
public class MessageModalViewModel : ObservableObject {
	public MessageModalViewModel() {
		if (!Design.IsDesignMode) return;
		Title = "Unsaved Changes";
		Message = "Do you want to save changes to \"My Awesome Game\" before closing?";
		ShowIcon = true;
		IconKind = LucideIconKind.FilePen;
		IconColor = (Application.Current!.TryGetResource("Blue", null, out var r) ? r as SolidColorBrush : Brushes.Blue)!;
		ShowNo = true;
		ShowCancel = true;
		OkIcon = LucideIconKind.Save;
	}

	public string Title { get; init; } = "";
	public string Message { get; init; } = "";
	public bool ShowIcon { get; init; }
	public LucideIconKind IconKind { get; init; }
	public IBrush IconColor { get; init; } = Brushes.White;
	public bool ShowNo { get; init; }
	public bool ShowCancel { get; init; }
	public string OkLabel { get; init; } = "OK";

	public string NoLabel { get; init; } = "Don't Save";
	public string CancelLabel { get; init; } = "Cancel";
	public LucideIconKind? OkIcon { get; init; }
	public LucideIconKind? NoIcon { get; init; }
	public LucideIconKind? CancelIcon { get; init; }
	public bool HasOkIcon => OkIcon.HasValue;
	public bool HasNoIcon => NoIcon.HasValue;
	public bool HasCancelIcon => CancelIcon.HasValue;

	public bool ShowNoAll { get; init; }
	public string NoAllLabel { get; init; } = "";
	public LucideIconKind? NoAllIcon { get; init; }
	public bool HasNoAllIcon => NoAllIcon.HasValue;

	/**
	 * @param cfg  Dialog settings
	 * @return The view model
	 */
	public static MessageModalViewModel From(ModalConfig cfg) {
		return new MessageModalViewModel {
			Title = cfg.Title,
			Message = cfg.Message,
			ShowIcon = cfg.Icon.HasValue,
			IconKind = cfg.Icon ?? LucideIconKind.Info,
			IconColor = cfg.IconColor ?? Brushes.White,
			ShowNo = cfg.Buttons == ModalButtons.OkNoCancel,
			ShowCancel = cfg.Buttons is ModalButtons.OkCancel or ModalButtons.OkNoCancel,
			OkLabel = cfg.OkLabel,
			NoLabel = cfg.NoLabel,
			CancelLabel = cfg.CancelLabel,
			OkIcon = cfg.OkIcon,
			NoIcon = cfg.NoIcon,
			CancelIcon = cfg.CancelIcon,
			ShowNoAll = cfg.Buttons == ModalButtons.OkNoCancel && !string.IsNullOrEmpty(cfg.NoAllLabel),
			NoAllLabel = cfg.NoAllLabel ?? "",
			NoAllIcon = cfg.NoAllIcon
		};
	}
}

/**
 * @brief Message box window; ShowDialog<bool?> returns true for OK, false for No (or No to all), null for Cancel or close
 *
 * OK has focus on open, so Enter confirms. Escape closes with null when there's no Cancel button
 * (with one, Cancel handles it). Prefer IModalService for the common cases; build a ModalConfig
 * yourself when you need custom labels or the "No to all" button, and read AppliedToAll afterwards.
 * @mainthread
 * @ingroup editor_components
 */
public partial class MessageModal : Window {
	public MessageModal() {
		InitializeComponent();
	}

	public MessageModal(ModalConfig cfg) {
		InitializeComponent();
		DataContext = MessageModalViewModel.From(cfg);
	}

	/**
	 * @brief Focuses OK
	 * @param e  Unused
	 */
	protected override void OnOpened(EventArgs e) {
		base.OnOpened(e);
		OkButton.Focus();
	}

	/**
	 * @brief Escape closes OK-only dialogs
	 * @param e  Key arguments
	 */
	protected override void OnKeyDown(KeyEventArgs e) {
		if (e.Key == Key.Escape && DataContext is MessageModalViewModel { ShowCancel: false }) {
			Close(null);
			e.Handled = true;
			return;
		}

		base.OnKeyDown(e);
	}

	/**
	 * @brief Closes with true
	 * @param sender  Button
	 * @param e       Unused
	 */
	private void OnOk(object? sender, RoutedEventArgs e) {
		Close(true);
	}

	public bool AppliedToAll { get; private set; }

	/**
	 * @brief Closes with false
	 * @param sender  Button
	 * @param e       Unused
	 */
	private void OnNo(object? sender, RoutedEventArgs e) {
		Close(false);
	}

	/**
	 * @brief Sets AppliedToAll and closes with false
	 * @param sender  Button
	 * @param e       Unused
	 */
	private void OnNoAll(object? sender, RoutedEventArgs e) {
		AppliedToAll = true;
		Close(false);
	}

	/**
	 * @brief Closes with null
	 * @param sender  Button
	 * @param e       Unused
	 */
	private void OnCancel(object? sender, RoutedEventArgs e) {
		Close(null);
	}
}
