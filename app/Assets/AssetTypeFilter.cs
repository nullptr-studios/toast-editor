/**
 * @file AssetTypeFilter.cs
 * @author Xein
 * @date 27 Jun 2026
 * @brief Rows of the asset browser's filter panel: one per asset type, grouped by category, plus one per tag
 * @ingroup editor_assets
 */

using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;
using editor.Assets.Types;

namespace editor.Assets;

/**
 * @brief Checkbox row for one asset type in the filter panel; unchecked types are hidden from the file list
 * @ingroup editor_assets
 * @mainthread
 */
public class AssetTypeFilter : INotifyPropertyChanged {
	private bool m_isEnabled = true;
	private bool m_isExpanded;

	/**
	 * @brief Creates the row
	 * @param definition  Asset type, or null for files of unknown type
	 */
	public AssetTypeFilter(BaseAsset? definition) {
		Definition = definition;
	}

	public BaseAsset? Definition { get; }
	public string Label => Definition?.DisplayName ?? "Unknown";
	public string ChipText => Definition?.ChipText ?? "?";

	public IBrush ChipColor {
		get {
			var key = Definition?.ChipColor;
			if (key is not null &&
			    Application.Current?.TryGetResource(key, ThemeVariant.Default, out var resource) == true &&
			    resource is IBrush brush)
				return brush;
			return Brushes.Gray;
		}
	}

	public bool IsExpanded {
		get => m_isExpanded;
		set {
			if (m_isExpanded == value) return;
			m_isExpanded = value;
			Notify();
		}
	}

	public bool IsEnabled {
		get => m_isEnabled;
		set {
			if (m_isEnabled == value) return;
			m_isEnabled = value;
			Notify();
		}
	}

	public event PropertyChangedEventHandler? PropertyChanged;

	/**
	 * @brief Raises PropertyChanged
	 * @param name  Property name
	 */
	private void Notify([CallerMemberName] string? name = null) {
		PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
	}
}

/**
 * @brief Category row with a three-state checkbox over its AssetTypeFilter rows
 * @ingroup editor_assets
 * @mainthread
 */
public class AssetTypeFilterGroup : INotifyPropertyChanged {
	private bool m_isExpanded;
	private bool m_isUpdating;

	/**
	 * @brief Creates the group and follows its children
	 * @param label    Category name
	 * @param filters  Type rows
	 */
	public AssetTypeFilterGroup(string label, IEnumerable<AssetTypeFilter> filters) {
		Label = label;
		Filters = new ObservableCollection<AssetTypeFilter>(filters);
		foreach (var filter in Filters)
			filter.PropertyChanged += OnFilterPropertyChanged;
	}

	public string Label { get; }
	public ObservableCollection<AssetTypeFilter> Filters { get; }

	public bool IsExpanded {
		get => m_isExpanded;
		set {
			if (m_isExpanded == value) return;
			m_isExpanded = value;
			Notify();
		}
	}

	public bool? IsEnabled {
		get {
			var all = Filters.All(f => f.IsEnabled);
			var none = Filters.All(f => !f.IsEnabled);
			return all ? true : none ? false : null;
		}
		set {
			m_isUpdating = true;
			var enabled = value ?? IsEnabled != true;
			foreach (var filter in Filters)
				filter.IsEnabled = enabled;
			m_isUpdating = false;
			Notify();
		}
	}

	public event PropertyChangedEventHandler? PropertyChanged;

	/**
	 * @brief Re-evaluates the three-state box when a child toggles
	 * @param sender  Child row
	 * @param e       Change
	 */
	private void OnFilterPropertyChanged(object? sender, PropertyChangedEventArgs e) {
		if (!m_isUpdating && e.PropertyName == nameof(AssetTypeFilter.IsEnabled))
			Notify(nameof(IsEnabled));
	}

	/**
	 * @brief Raises PropertyChanged
	 * @param name  Property name
	 */
	private void Notify([CallerMemberName] string? name = null) {
		PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
	}
}

/**
 * @brief Checkbox row for one tag (or "Untagged") in the filter panel, follows renames and recolors of the tag
 * @ingroup editor_assets
 * @mainthread
 */
public class AssetTagFilter : INotifyPropertyChanged {
	private static readonly IBrush s_untaggedBrush = new SolidColorBrush(Color.Parse("#696969"));
	private bool m_isEnabled = true;

	/**
	 * @brief Creates the row
	 * @param tag  Tag, or null for the "Untagged" row
	 */
	public AssetTagFilter(AssetTag? tag) {
		Tag = tag;
		if (tag is not null) tag.PropertyChanged += OnTagPropertyChanged;
	}

	public AssetTag? Tag { get; }
	public string Label => Tag?.Name ?? "Untagged";
	public IBrush Brush => Tag?.Brush ?? s_untaggedBrush;
	public bool IsUntagged => Tag is null;

	public bool IsEnabled {
		get => m_isEnabled;
		set {
			if (m_isEnabled == value) return;
			m_isEnabled = value;
			Notify();
		}
	}

	public event PropertyChangedEventHandler? PropertyChanged;

	public void Detach() {
		if (Tag is not null) Tag.PropertyChanged -= OnTagPropertyChanged;
	}

	/**
	 * @brief Forwards tag name and color changes
	 * @param sender  Tag
	 * @param e       Change
	 */
	private void OnTagPropertyChanged(object? sender, PropertyChangedEventArgs e) {
		if (e.PropertyName == nameof(AssetTag.Name)) Notify(nameof(Label));
		else if (e.PropertyName == nameof(AssetTag.Brush)) Notify(nameof(Brush));
	}

	/**
	 * @brief Raises PropertyChanged
	 * @param name  Property name
	 */
	private void Notify([CallerMemberName] string? name = null) {
		PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
	}
}
