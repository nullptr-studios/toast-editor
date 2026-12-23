/**
 * @file GitPassphraseModal.cs
 * @author dario
 * @date 13 Oct 2026
 * @brief Modal that asks for a git credential or SSH passphrase on behalf of GitAskpass
 * @ingroup editor_git
 */

using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using editor.Components.Modals;
using Lucide.Avalonia;

namespace editor.Git;

/**
 * @brief "Git authentication" dialog: a key icon, "Git needs your credentials", git's prompt text, one input, Cancel and OK
 *
 * The input is masked when the prompt mentions "pass" or "PIN". A red
 * "That answer was rejected, try again" line shows on a retry. A note says
 * the answer is "Kept in memory until the editor closes". Enter submits.
 *
 * @mainthread
 * @ingroup editor_git
 */
public sealed class GitPassphraseModal : Window {
	private readonly TextBox m_input;

	/**
	 * @brief Builds the dialog (480 px wide, height to content, not resizable)
	 * @param prompt    git's or ssh's prompt, e.g. "Enter passphrase for key '/home/me/.ssh/id_ed25519':"
	 * @param rejected  Show the "rejected" hint
	 */
	private GitPassphraseModal(string prompt, bool rejected) {
		Title = "Git authentication";
		Width = 480;
		SizeToContent = SizeToContent.Height;
		CanResize = false;
		ShowInTaskbar = false;
		WindowStartupLocation = WindowStartupLocation.CenterOwner;
		Background = GitStatusStyle.Brush("Bg2");

		var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
		header.Children.Add(new LucideIcon {
			Kind = LucideIconKind.KeyRound, Size = 28, StrokeWidth = 2.5,
			Foreground = GitStatusStyle.Orange, VerticalAlignment = VerticalAlignment.Center
		});
		header.Children.Add(new TextBlock {
			Text = "Git needs your credentials",
			FontSize = 16,
			FontWeight = FontWeight.Bold,
			VerticalAlignment = VerticalAlignment.Center
		});

		var root = new StackPanel { Spacing = 12, Margin = new Thickness(20) };
		root.Children.Add(header);
		root.Children.Add(new TextBlock {
			Text = prompt,
			Foreground = GitStatusStyle.Brush("TextMuted"),
			TextWrapping = TextWrapping.Wrap
		});

		m_input = new TextBox();
		if (IsSecret(prompt)) m_input.PasswordChar = '•';
		m_input.KeyDown += (_, e) => {
			if (e.Key != Key.Enter) return;
			e.Handled = true;
			Close(m_input.Text ?? "");
		};
		root.Children.Add(m_input);

		if (rejected) {
			root.Children.Add(new TextBlock {
				Text = "That answer was rejected, try again",
				Foreground = GitStatusStyle.Brush("Red"),
				TextWrapping = TextWrapping.Wrap
			});
		}

		root.Children.Add(new TextBlock {
			Text = "Kept in memory until the editor closes",
			FontSize = 11,
			Foreground = GitStatusStyle.Brush("TextMuted")
		});

		var buttons = new StackPanel {
			Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right
		};
		buttons.Children.Add(MakeButton("Cancel", null, isCancel: true));
		buttons.Children.Add(MakeButton("OK", LucideIconKind.Check, isCancel: false));
		root.Children.Add(buttons);
		Content = root;
	}

	/**
	 * @brief Shows the dialog over the active window
	 * @param prompt    Prompt text
	 * @param rejected  Show the "rejected" hint
	 * @return The typed answer (possibly empty), or null when canceled or there's no window to show it over
	 */
	public static Task<string?> ShowAsync(string prompt, bool rejected) {
		var parent = ModalService.FindActiveWindow();
		if (parent is null) return Task.FromResult<string?>(null);
		return new GitPassphraseModal(prompt, rejected).ShowDialog<string?>(parent);
	}

	/**
	 * @brief Focuses the input
	 * @param e  Unused
	 */
	protected override void OnOpened(EventArgs e) {
		base.OnOpened(e);
		m_input.Focus();
	}

	/**
	 * @brief Guesses whether the answer is secret, so the input gets masked
	 * @param prompt  Prompt text
	 * @return True for "Password", "passphrase", "PIN"; a "Username" prompt stays visible
	 */
	private static bool IsSecret(string prompt) {
		return prompt.Contains("pass", StringComparison.OrdinalIgnoreCase) ||
		       prompt.Contains("PIN", StringComparison.Ordinal);
	}

	/**
	 * @brief Makes a footer button that closes the dialog
	 * @param text      Label
	 * @param icon      Optional icon
	 * @param isCancel  Closes with null (also on Escape) instead of the text
	 * @return The button
	 */
	private Button MakeButton(string text, LucideIconKind? icon, bool isCancel) {
		var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
		if (icon is { } kind) content.Children.Add(new LucideIcon { Kind = kind, Size = 14, StrokeWidth = 2.5 });
		content.Children.Add(new TextBlock { Text = text });

		var button = new Button {
			Content = content,
			IsCancel = isCancel,
			Background = GitStatusStyle.Brush("Bg4"),
			CornerRadius = new CornerRadius(6),
			Padding = new Thickness(14, 6)
		};
		button.Click += (_, _) => Close(isCancel ? null : m_input.Text ?? "");
		return button;
	}
}
