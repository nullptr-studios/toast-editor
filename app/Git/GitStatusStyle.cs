/**
 * @file GitStatusStyle.cs
 * @author Xein
 * @date 10 Oct 2026
 * @brief Icons, colors and labels for git statuses, shared by the asset browser and the git windows
 * @ingroup editor_git
 */

using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;
using Lucide.Avalonia;

namespace editor.Git;

/**
 * @brief How each git status looks: Added/Untracked green +, Modified orange pencil, Moved blue arrows, Deleted red minus
 * @ingroup editor_git
 */
public static class GitStatusStyle {
	private static readonly IBrush s_fallback = new SolidColorBrush(Color.Parse("#a0a0a0"));

	/**
	 * @brief Lucide icon for a status
	 * @param status  Status (flags allowed; the strongest wins)
	 * @return Plus, Pencil, ArrowRightLeft or Minus
	 */
	public static LucideIconKind Icon(GitFileStatus status) {
		return GitChange.Strongest(status) switch {
			GitFileStatus.Added or GitFileStatus.Untracked => LucideIconKind.Plus,
			GitFileStatus.Modified => LucideIconKind.Pencil,
			GitFileStatus.Moved => LucideIconKind.ArrowRightLeft,
			GitFileStatus.Deleted => LucideIconKind.Minus,
			_ => LucideIconKind.Plus
		};
	}

	/**
	 * @brief Theme resource key of a status color
	 * @param status  Status
	 * @return `Green`, `Orange`, `Blue`, `Red` or `TextMuted`
	 */
	public static string BrushKey(GitFileStatus status) {
		return GitChange.Strongest(status) switch {
			GitFileStatus.Added or GitFileStatus.Untracked => "Green",
			GitFileStatus.Modified => "Orange",
			GitFileStatus.Moved => "Blue",
			GitFileStatus.Deleted => "Red",
			_ => "TextMuted"
		};
	}

	/**
	 * @brief Tooltip word for a status
	 * @param status  Status
	 * @return "Added", "Modified", "Moved", "Deleted", "Untracked", or "" for None
	 */
	public static string Label(GitFileStatus status) {
		return GitChange.Strongest(status) switch {
			GitFileStatus.Added => "Added",
			GitFileStatus.Modified => "Modified",
			GitFileStatus.Moved => "Moved",
			GitFileStatus.Deleted => "Deleted",
			GitFileStatus.Untracked => "Untracked",
			_ => ""
		};
	}

	/**
	 * @brief Looks up a theme brush by key
	 * @param key  Resource key, e.g. `Orange`
	 * @return The brush, or the gray fallback (a0a0a0) when missing
	 */
	public static IBrush Brush(string key) {
		if (Application.Current?.TryGetResource(key, ThemeVariant.Default, out var res) == true && res is IBrush brush)
			return brush;
		return s_fallback;
	}

	/**
	 * @brief Theme brush of a status
	 * @param status  Status
	 * @return The brush
	 */
	public static IBrush Brush(GitFileStatus status) {
		return Brush(BrushKey(status));
	}

	public static IBrush Green => Brush("Green");
	public static IBrush Orange => Brush("Orange");
}
