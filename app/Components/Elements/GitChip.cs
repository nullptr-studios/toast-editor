/**
 * @file GitChip.cs
 * @author Xein
 * @date 10 Oct 2026
 * @brief Small colored badge showing a file's git status or lock owner
 * @ingroup editor_components
 */

using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using editor.Git;
using Lucide.Avalonia;

namespace editor.Components.Elements;

/**
 * @brief What a GitChip shows
 * @ingroup editor_components
 */
public enum GitChipKind {
	Status,
	LockMine,
	LockOther
}

/**
 * @brief A 4 px rounded chip with a black Lucide icon on a status color, as on asset tiles and the commit list
 *
 * In Status mode the chip shows the strongest flag in Status (via GitChange.Strongest) with the icon
 * and brush from GitStatusStyle, and hides itself when the status is None. Lock modes ignore Status.
 * It sits at VerticalAlignment Bottom so it lines up with type badges next to it.
 *
 * @code{.xml}
 * <elements:GitChip Status="{Binding GitStatus}" />
 * <elements:GitChip Kind="LockMine" IsVisible="{Binding IsLockedByMe}" />
 * @endcode
 * @ingroup editor_components
 */
public sealed class GitChip : Border {
	public static readonly StyledProperty<GitFileStatus> StatusProperty =
		AvaloniaProperty.Register<GitChip, GitFileStatus>(nameof(Status));

	public static readonly StyledProperty<GitChipKind> KindProperty =
		AvaloniaProperty.Register<GitChip, GitChipKind>(nameof(Kind));

	public static readonly StyledProperty<double> IconSizeProperty =
		AvaloniaProperty.Register<GitChip, double>(nameof(IconSize), 12);

	private readonly LucideIcon m_icon;

	static GitChip() {
		StatusProperty.Changed.AddClassHandler<GitChip>((chip, _) => chip.Update());
		KindProperty.Changed.AddClassHandler<GitChip>((chip, _) => chip.Update());
		IconSizeProperty.Changed.AddClassHandler<GitChip>((chip, _) => chip.m_icon.Size = chip.IconSize);
	}

	public GitChip() {
		CornerRadius = new CornerRadius(4);
		Padding = new Thickness(4, 3);
		VerticalAlignment = VerticalAlignment.Bottom;
		m_icon = new LucideIcon { Size = IconSize, StrokeWidth = 3, Foreground = Brushes.Black };
		Child = m_icon;
		Update();
	}

	public GitFileStatus Status {
		get => GetValue(StatusProperty);
		set => SetValue(StatusProperty, value);
	}

	public GitChipKind Kind {
		get => GetValue(KindProperty);
		set => SetValue(KindProperty, value);
	}

	public double IconSize {
		get => GetValue(IconSizeProperty);
		set => SetValue(IconSizeProperty, value);
	}

	private void Update() {
		switch (Kind) {
			case GitChipKind.LockMine:
				m_icon.Kind = LucideIconKind.Lock;
				Background = GitStatusStyle.Green;
				break;
			case GitChipKind.LockOther:
				m_icon.Kind = LucideIconKind.Lock;
				Background = GitStatusStyle.Orange;
				break;
			default:
				var status = GitChange.Strongest(Status);
				IsVisible = status != GitFileStatus.None;
				if (!IsVisible) return;
				m_icon.Kind = GitStatusStyle.Icon(status);
				Background = GitStatusStyle.Brush(status);
				break;
		}
	}
}
