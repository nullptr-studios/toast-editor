/**
 * @file ReimportReviewWindow.axaml.cs
 * @author Xein
 * @date 11 Nov 2026
 * @brief Dialog shown after a reimport that asks what to do with assets the source no longer has
 * @ingroup editor_components
 */

using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using editor.Assets.Importers;
using editor.Assets.Types;
using Lucide.Avalonia;

namespace editor.Components.Modals;

/**
 * @brief Summary counts and the missing-asset rows for the review dialog
 * @param Source Source file name shown in the heading
 * @param AddedCount New assets found
 * @param ModifiedCount Assets that changed
 * @param Missing One row per asset the source dropped
 * @return The view model (doxygen reads positional records as functions)
 * @ingroup editor_components
 */
internal sealed record ReimportReviewViewModel(string Source, int AddedCount, int ModifiedCount,
	IReadOnlyList<ReimportMissingRow> Missing) {
	// MissingCount: number of rows, for the heading.
	public int MissingCount => Missing.Count;
}

/**
 * @brief One missing asset and the choice made for it: keep, replace with a new asset, or delete
 *
 * Each row has three toggle buttons. Before a choice all three show; after one, only the chosen
 * button stays and clicking it again undoes the choice.
 * @ingroup editor_components
 */
internal sealed partial class ReimportMissingRow(ReimportAsset asset) : ObservableObject {
	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(ShowKeep), nameof(ShowReplace), nameof(ShowDelete))]
	[NotifyPropertyChangedFor(nameof(KeepTip), nameof(ReplaceTip), nameof(DeleteTip))]
	[NotifyPropertyChangedFor(nameof(HasResolution), nameof(HasReplacement), nameof(ReplacementLabel))]
	private MissingAssetResolution? m_resolution;

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(ReplaceTip))]
	private bool m_canReplace;

	public ReimportAsset Asset { get; } = asset;
	public string Label => Asset.Label;
	public bool HasResolution => Resolution is not null;
	public bool ShowKeep => Resolution is null or { Action: MissingAssetAction.Keep };
	public bool ShowReplace => Resolution is null or { Action: MissingAssetAction.Replace };
	public bool ShowDelete => Resolution is null or { Action: MissingAssetAction.Delete };
	public string KeepTip => Resolution is null ? "Keep asset" : "Undo keep";
	public string ReplaceTip => Resolution is not null ? "Undo replacement"
		: CanReplace ? "Choose replacement" : "No new assets of the same type are available";
	public string DeleteTip => Resolution is null ? "Delete asset" : "Undo delete";
	public bool HasReplacement => Resolution?.Replacement is not null;
	public string? ReplacementLabel => Resolution?.Replacement is { } replacement ? $"Replace with {replacement.Label}" : null;
}

/**
 * @brief Reimport review dialog; ShowDialog returns uid to MissingAssetResolution for every missing asset, or null if canceled
 *
 * Apply stays disabled until every row has a choice. Each new asset can replace at most one
 * missing asset, and only one of the same type.
 * @mainthread
 * @ingroup editor_components
 */
public partial class ReimportReviewWindow : Window {
	private readonly IReadOnlyList<ReimportAsset> m_added = [];
	private readonly IReadOnlyList<ReimportMissingRow> m_rows = [];

	public ReimportReviewWindow() {
		InitializeComponent();
	}

	/**
	 * @param source         Source file name
	 * @param modifiedCount  Changed assets
	 * @param added          New assets
	 * @param missing        Assets the source dropped
	 */
	internal ReimportReviewWindow(string source, int modifiedCount,
		IReadOnlyList<ReimportAsset> added, IReadOnlyList<ReimportAsset> missing) : this() {
		m_added = added;
		m_rows = missing.Select(asset => new ReimportMissingRow(asset)).ToList();
		DataContext = new ReimportReviewViewModel(source, added.Count, modifiedCount, m_rows);
		UpdateActions();
	}

	/**
	 * @brief Toggles Keep on the row
	 * @param sender  Row button
	 * @param e       Unused
	 */
	private void OnKeep(object? sender, RoutedEventArgs e) => ToggleAction(sender, MissingAssetAction.Keep);

	/**
	 * @brief Toggles Delete on the row
	 * @param sender  Row button
	 * @param e       Unused
	 */
	private void OnDelete(object? sender, RoutedEventArgs e) => ToggleAction(sender, MissingAssetAction.Delete);

	/**
	 * @brief Sets @p action if the row is undecided, otherwise clears it
	 * @param sender  Row button
	 * @param action  Choice
	 */
	private void ToggleAction(object? sender, MissingAssetAction action) {
		if (sender is not Button { DataContext: ReimportMissingRow row }) return;
		row.Resolution = row.Resolution is null ? new MissingAssetResolution(action) : null;
		UpdateActions();
	}

	/**
	 * @brief Clears a choice, or opens a picker over the unclaimed new assets of the same type
	 * @param sender  Row button
	 * @param e       Unused
	 */
	private async void OnReplace(object? sender, RoutedEventArgs e) {
		if (sender is not Button { DataContext: ReimportMissingRow row }) return;
		if (row.Resolution is not null) {
			row.Resolution = null;
		} else {
			var available = AvailableReplacements(row).ToList();
			var picker = new ReplacementPicker(new ReplacementPickerViewModel(row.Asset, available));
			var uid = await picker.ShowDialog<string?>(this);
			if (available.FirstOrDefault(asset => asset.Uid == uid) is not { } replacement) return;
			row.Resolution = new MissingAssetResolution(MissingAssetAction.Replace, replacement);
		}
		UpdateActions();
	}

	/**
	 * @param row  Row
	 * @return New assets of its type not already picked by another row
	 */
	private IEnumerable<ReimportAsset> AvailableReplacements(ReimportMissingRow row) =>
		m_added.Where(asset => asset.Type == row.Asset.Type &&
			m_rows.All(other => other.Resolution?.Replacement != asset));

	private void UpdateActions() {
		foreach (var row in m_rows)
			row.CanReplace = row.HasReplacement || AvailableReplacements(row).Any();
		ApplyButton.IsEnabled = m_rows.All(row => row.Resolution is not null);
	}

	/**
	 * @brief Closes with null
	 * @param sender  Button
	 * @param e       Unused
	 */
	private void OnCancel(object? sender, RoutedEventArgs e) => Close();

	/**
	 * @brief Closes with the choices when all rows are decided
	 * @param sender  Button
	 * @param e       Unused
	 */
	private void OnApply(object? sender, RoutedEventArgs e) {
		if (ApplyButton.IsEnabled)
			Close(m_rows.ToDictionary(row => row.Asset.Uid, row => row.Resolution!));
	}

	// Picker window for the replacement; kept out of the docs because doxygen can't parse the
	// one-line primary-constructor form.
	private sealed class ReplacementPicker(ReplacementPickerViewModel vm) : PickerWindow(vm);

	/**
	 * @brief Flat list of candidate assets, tinted with the asset type's chip color
	 * @ingroup editor_components
	 */
	private sealed class ReplacementPickerViewModel : PickerViewModel {
		private readonly List<AssetPickerItem> m_all;
		private IReadOnlyList<AssetPickerItem> m_filtered;

		/**
		 * @param old           Asset being replaced
		 * @param replacements  Candidates
		 */
		public ReplacementPickerViewModel(ReimportAsset old, IReadOnlyList<ReimportAsset> replacements) {
			WindowTitle = $"Replace {old.Name}";
			var definition = AssetTypeRegistry.ByType(old.Type);
			var color = Application.Current!.TryGetResource(definition?.ChipColor ?? "Blue", null, out var value)
				? value as IBrush ?? Brushes.DodgerBlue : Brushes.DodgerBlue;
			m_all = replacements.Select(asset => new AssetPickerItem(asset.Uid, asset.Label, asset.Label, color,
				definition?.ChipText ?? old.Type, definition?.HasThumbnail == true, showPath: false)).ToList();
			m_filtered = m_all;
		}

		public override string WindowTitle { get; }
		public override string AcceptLabel => "Replace";
		public override LucideIconKind AcceptIconKind => LucideIconKind.Replace;
		public override IEnumerable Items => m_filtered;

		public override void UpdateFilter(string query) =>
			m_filtered = m_all.Where(item => item.UpdateSegments(query)).ToList();

		/**
		 * @param selected  Chosen item
		 * @return Its uid
		 */
		public override string? GetResult(object? selected) => (selected as AssetPickerItem)?.Uid;
	}
}
