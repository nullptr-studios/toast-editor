/**
 * @file PickerViewModel.cs
 * @author Xein
 * @date 26 Jun 2026
 * @brief Base view model for the searchable picker dialogs
 * @ingroup editor_components
 */

using System.Collections;
using System.Threading.Tasks;
using Avalonia.Controls;
using Lucide.Avalonia;

namespace editor.Components.Modals;

/**
 * @brief What a PickerWindow needs from its content: items, filtering, selectability and the result string
 *
 * To add a picker, subclass this, then subclass PickerWindow with a constructor that passes your
 * view model (see AssetList, HierarchyTree). Items can be plain objects or IPickerNode trees; the
 * window flattens them into indented rows (PickerRow) and re-reads Items after every UpdateFilter(),
 * so a plain list you replace is fine. Rows are drawn by the DataTemplates in PickerWindow.axaml,
 * which know the built-in item types; a new item type needs a template there too.
 *
 * @code
 * sealed class HuePickerVM : PickerViewModel {
 *     private List<string> m_shown = [.. EditorColorPalette.Hues];
 *     public override string WindowTitle => "Pick a hue";
 *     public override IEnumerable Items => m_shown;
 *     public override void UpdateFilter(string query) =>
 *         m_shown = EditorColorPalette.Hues.Where(h => FuzzyMatcher.Matches(h, query)).ToList();
 *     public override string? GetResult(object? selected) => selected as string;
 * }
 * sealed class HuePicker : PickerWindow { public HuePicker() : base(new HuePickerVM()) { } }
 * @endcode
 * @mainthread
 * @ingroup editor_components
 */
public abstract class PickerViewModel {
	public abstract string WindowTitle { get; }
	public abstract IEnumerable Items { get; }

	public virtual string AcceptLabel => "Select";
	public virtual LucideIconKind AcceptIconKind => LucideIconKind.Check;

	public virtual string? ExtraButtonLabel => null;
	public virtual LucideIconKind ExtraIconKind => LucideIconKind.Plus;
	public virtual bool HasViewToggle => false;
	public virtual bool IsTreeMode { get; set; }

	/**
	 * @brief Refilters Items for @p query
	 * @param query  Search text, possibly blank
	 */
	public abstract void UpdateFilter(string query);

	/**
	 * @param item  Highlighted item
	 * @return Whether the accept button is enabled for it, defaults to any non-null item
	 */
	public virtual bool IsSelectable(object? item) {
		return item is not null;
	}

	/**
	 * @param selected  Accepted item
	 * @return The string the dialog returns (a uid or path), or null
	 */
	public abstract string? GetResult(object? selected);

	/**
	 * @brief Runs when the extra button is clicked
	 * @param owner     The picker window, for nested dialogs
	 * @param selected  Highlighted item
	 * @return Completes when done
	 */
	public virtual Task OnExtraButton(Window owner, object? selected) {
		return Task.CompletedTask;
	}
}
