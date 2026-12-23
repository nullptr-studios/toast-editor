/**
 * @file SettingRows.cs
 * @author Xein
 * @date 24 Nov 2026
 * @brief One view model per setting row in the settings window, one subclass per value type
 * @ingroup editor_settings
 */

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using editor.Engine;

namespace editor.Settings;

/**
 * @brief Base of every settings row: label, tooltip, reset button and the write-through plumbing
 *
 * Rows write straight into the engine as you edit, through ToastSettings.
 * That changes the live value immediately (the running game sees it), but
 * nothing reaches disk until the window's Save button calls
 * ToastSettings.Save(). Reload() pulls the engine's value back into the row;
 * the window polls it so values changed from the console or a script show up.
 *
 * The reset arrow appears when IsOverridden is true, meaning the project or
 * user layer holds a value different from the C++ default.
 *
 * Make rows with Create(), which picks the subclass from the descriptor.
 *
 * @mainthread
 * @see @ref editor_settings, @ref manual_settings
 * @ingroup editor_settings
 */
public abstract partial class SettingRow : ObservableObject {
	/**
	 * @brief Captures the descriptor and the current override state, subclasses read the value
	 * @param descriptor  Setting to show
	 */
	protected SettingRow(SettingDescriptor descriptor) {
		Descriptor = descriptor;
		Label = SettingsTree.LabelOf(descriptor);
		m_isOverridden = ToastSettings.IsOverridden(descriptor.Key);
	}

	protected bool SuppressWrite;

	[ObservableProperty] private string m_error = string.Empty;
	[ObservableProperty] private bool m_isOverridden;

	public SettingDescriptor Descriptor { get; }
	public string Key => Descriptor.Key;
	public string Label { get; }
	public bool RequiresRestart => Descriptor.RequiresRestart;
	public string Unit => Descriptor.Unit;
	public bool HasUnit => Descriptor.Unit.Length > 0;
	public bool HasError => Error.Length > 0;

	public string Tooltip {
		get {
			var text = new StringBuilder();
			if (Descriptor.Description.Length > 0) text.AppendLine(Descriptor.Description);
			if (Descriptor.RequiresRestart) text.AppendLine("Applies on restart");
			text.Append(Key);
			return text.ToString();
		}
	}

	/**
	 * @brief Keeps HasError in step with Error
	 * @param value  New error text
	 */
	partial void OnErrorChanged(string value) {
		OnPropertyChanged(nameof(HasError));
	}

	[RelayCommand]
	private void Reset() {
		ToastSettings.Reset(Key);
		Reload();
	}

	/**
	 * @brief Reads the engine's current value into the row without writing it back
	 *
	 * The settings window calls this every second with `force = false`. That
	 * skips rows showing an error, so text you're still fixing isn't
	 * overwritten under you.
	 *
	 * @param force  Reload even when the row has an error, and clear the error
	 */
	public void Reload(bool force = true) {
		if (!force && HasError) return;

		SuppressWrite = true;
		try {
			ReadValue();
			Error = string.Empty;
		} finally {
			SuppressWrite = false;
		}

		IsOverridden = ToastSettings.IsOverridden(Key);
	}

	protected abstract void ReadValue();

	protected void Written() {
		IsOverridden = ToastSettings.IsOverridden(Key);
	}

	/**
	 * @brief Tests the row against the window's "Filter properties" box
	 * @param query  Search text, matched case-insensitively as a substring
	 * @return True if the label, key or description contains it
	 */
	public bool Matches(string query) {
		return Contains(Label, query) || Contains(Key, query) || Contains(Descriptor.Description, query);
	}

	/**
	 * @brief Case-insensitive substring test
	 * @param text   Haystack
	 * @param query  Needle
	 * @return True on a match
	 */
	private static bool Contains(string text, string query) {
		return text.Contains(query, StringComparison.OrdinalIgnoreCase);
	}

	/**
	 * @brief Makes the right row type for a setting
	 *
	 * Arrays first (any element type), then vectors and quaternions, assets,
	 * enums (an Int with options), and the plain scalar types. Anything else
	 * falls back to a text box.
	 *
	 * @param descriptor  Setting from ToastSettings.Enumerate()
	 * @return A new row, the caller owns it
	 */
	public static SettingRow Create(SettingDescriptor descriptor) {
		if (descriptor.IsArray) return new ArraySettingRow(descriptor);

		return descriptor.ValueType switch {
			SettingType.Vec2 => new VectorSettingRow(descriptor, 2),
			SettingType.Vec3 => new VectorSettingRow(descriptor, 3),
			SettingType.Vec4 => new VectorSettingRow(descriptor, 4),
			SettingType.Quat => new VectorSettingRow(descriptor, 4),
			SettingType.Asset => new AssetSettingRow(descriptor),
			_ when descriptor.IsEnum => new ChoiceSettingRow(descriptor),
			SettingType.Bool => new BoolSettingRow(descriptor),
			SettingType.Int => new IntSettingRow(descriptor),
			SettingType.Float => new FloatSettingRow(descriptor),
			_ => new TextSettingRow(descriptor)
		};
	}
}

/**
 * @brief Checkbox row for a `bool` setting
 * @ingroup editor_settings
 */
public sealed partial class BoolSettingRow : SettingRow {
	[ObservableProperty] private bool m_value;

	/**
	 * @brief Reads the current value
	 * @param descriptor  Setting
	 */
	public BoolSettingRow(SettingDescriptor descriptor) : base(descriptor) {
		m_value = ToastSettings.GetBool(descriptor.Key);
	}

	/**
	 * @brief Writes the new value to the engine unless it came from a reload
	 * @param value  New state
	 */
	partial void OnValueChanged(bool value) {
		if (SuppressWrite) return;
		ToastSettings.SetBool(Key, value);
		Written();
	}

	protected override void ReadValue() => Value = ToastSettings.GetBool(Key);
}

/**
 * @brief Numeric box for an integer setting
 *
 * The engine stores 64-bit ints; this row truncates to 32 bits, so a value
 * above `int.MaxValue` would show wrong. No current setting comes close.
 *
 * @ingroup editor_settings
 */
public sealed partial class IntSettingRow : SettingRow {
	[ObservableProperty] private int m_value;

	/**
	 * @brief Reads the current value
	 * @param descriptor  Setting
	 */
	public IntSettingRow(SettingDescriptor descriptor) : base(descriptor) {
		m_value = (int)ToastSettings.GetInt(descriptor.Key);
	}

	public double Minimum => Descriptor.HasRange ? Descriptor.Min : int.MinValue;

	public double Maximum => Descriptor.HasRange ? Descriptor.Max : int.MaxValue;

	/**
	 * @brief Writes the new value to the engine unless it came from a reload
	 * @param value  New value
	 */
	partial void OnValueChanged(int value) {
		if (SuppressWrite) return;
		ToastSettings.SetInt(Key, value);
		Written();
	}

	protected override void ReadValue() => Value = (int)ToastSettings.GetInt(Key);
}

/**
 * @brief Numeric box for a float or double setting; shown as float, so doubles lose precision past about 7 digits
 * @ingroup editor_settings
 */
public sealed partial class FloatSettingRow : SettingRow {
	[ObservableProperty] private float m_value;

	/**
	 * @brief Reads the current value
	 * @param descriptor  Setting
	 */
	public FloatSettingRow(SettingDescriptor descriptor) : base(descriptor) {
		m_value = (float)ToastSettings.GetFloat(descriptor.Key);
	}

	public double Minimum => Descriptor.HasRange ? Descriptor.Min : double.NegativeInfinity;

	public double Maximum => Descriptor.HasRange ? Descriptor.Max : double.PositiveInfinity;

	/**
	 * @brief Writes the new value to the engine unless it came from a reload
	 * @param value  New value
	 */
	partial void OnValueChanged(float value) {
		if (SuppressWrite) return;
		ToastSettings.SetFloat(Key, value);
		Written();
	}

	protected override void ReadValue() => Value = (float)ToastSettings.GetFloat(Key);
}

/**
 * @brief Dropdown for an enum setting (an Int with `.options`), the stored value is the option index
 * @ingroup editor_settings
 */
public sealed partial class ChoiceSettingRow : SettingRow {
	[ObservableProperty] private int m_selectedIndex;

	/**
	 * @brief Copies the option names and selects the current value, clamped into range
	 * @param descriptor  Setting with options
	 */
	public ChoiceSettingRow(SettingDescriptor descriptor) : base(descriptor) {
		Options = new ObservableCollection<string>(descriptor.Options);
		m_selectedIndex = Clamp((int)ToastSettings.GetInt(descriptor.Key));
	}

	public ObservableCollection<string> Options { get; }

	public string? SelectedName {
		get => SelectedIndex >= 0 && SelectedIndex < Options.Count ? Options[SelectedIndex] : null;
		set {
			var index = value is null ? -1 : Options.IndexOf(value);
			if (index >= 0) SelectedIndex = index;
		}
	}

	/**
	 * @brief Writes the index to the engine and refreshes SelectedName
	 * @param value  New index; -1 is ignored
	 */
	partial void OnSelectedIndexChanged(int value) {
		OnPropertyChanged(nameof(SelectedName));
		if (value < 0 || SuppressWrite) return;
		ToastSettings.SetInt(Key, value);
		Written();
	}

	protected override void ReadValue() => SelectedIndex = Clamp((int)ToastSettings.GetInt(Key));

	/**
	 * @brief Keeps an index inside the option list
	 * @param index  Raw stored value
	 * @return The clamped index, or -1 with no options
	 */
	private int Clamp(int index) => Options.Count == 0 ? -1 : Math.Clamp(index, 0, Options.Count - 1);
}

/**
 * @brief Text box for a string setting, writes on every keystroke
 * @ingroup editor_settings
 */
public sealed partial class TextSettingRow : SettingRow {
	[ObservableProperty] private string m_value;

	/**
	 * @brief Reads the current value
	 * @param descriptor  Setting
	 */
	public TextSettingRow(SettingDescriptor descriptor) : base(descriptor) {
		m_value = ToastSettings.GetString(descriptor.Key);
	}

	/**
	 * @brief Writes the text to the engine unless it came from a reload
	 * @param value  New text; null is stored as empty
	 */
	partial void OnValueChanged(string value) {
		if (SuppressWrite) return;
		ToastSettings.SetString(Key, value ?? string.Empty);
		Written();
	}

	protected override void ReadValue() => Value = ToastSettings.GetString(Key);
}

/**
 * @brief Asset picker row, the value is the asset's UID as a string; empty means none
 *
 * The two sides disagree on what an asset reference is. The engine stores an
 * AssetRef setting as a URI (`assets://levels/intro.tnode`) and resolves it
 * with `assets::resolveURI` when it's used, while the AssetBox works in UIDs.
 * So the row converts at the boundary through the AssetStore: URI to UID when
 * reading, UID to URI when writing. A value the store doesn't know (an asset
 * that was deleted, or a database that isn't mounted) passes through as it
 * is, so the AssetBox shows it as missing instead of the setting being lost.
 *
 * @ingroup editor_settings
 */
public sealed partial class AssetSettingRow : SettingRow {
	[ObservableProperty] private string m_value;

	/**
	 * @brief Reads the current value
	 * @param descriptor  Asset setting
	 */
	public AssetSettingRow(SettingDescriptor descriptor) : base(descriptor) {
		m_value = ToUid(ToastSettings.GetString(descriptor.Key));
	}

	public string AssetType => Descriptor.AssetType;

	/**
	 * @brief Writes the asset's URI to the engine unless it came from a reload
	 * @param value  New UID text
	 */
	partial void OnValueChanged(string value) {
		if (SuppressWrite) return;
		ToastSettings.SetString(Key, ToUri(value));
		Written();
	}

	protected override void ReadValue() => Value = ToUid(ToastSettings.GetString(Key));

	/**
	 * @brief Engine value to AssetBox value
	 * @param uri  The stored URI, or empty
	 * @return The asset's UID, or @p uri unchanged when the store has no asset at that path
	 */
	private static string ToUid(string uri) {
		if (string.IsNullOrEmpty(uri)) return string.Empty;
		return Assets.AssetStore.ByVirtual(uri)?.Uid ?? uri;
	}

	/**
	 * @brief AssetBox value to engine value
	 * @param uid  The picked UID; null, empty or InspectorFormat.NullUid clears the setting
	 * @return The asset's URI, or @p uid unchanged when the store doesn't know it
	 */
	private static string ToUri(string? uid) {
		if (string.IsNullOrEmpty(uid) || uid == Workspace.InspectorFormat.NullUid) return string.Empty;
		return Assets.AssetStore.ByUid(uid)?.Virtual ?? uid;
	}
}

/**
 * @brief Two to four number boxes for vec2, vec3, vec4 and quat settings
 *
 * Goes through the text form (`"1 2 3"`, space-separated, invariant culture)
 * rather than typed getters. Quaternions are edited as raw x y z w; there's no
 * Euler view, and nothing normalizes what you type.
 *
 * @ingroup editor_settings
 */
public sealed partial class VectorSettingRow : SettingRow {
	private readonly int m_components;

	[ObservableProperty] private float m_w;
	[ObservableProperty] private float m_x;
	[ObservableProperty] private float m_y;
	[ObservableProperty] private float m_z;

	/**
	 * @brief Parses the current value
	 * @param descriptor  Vector setting
	 * @param components  Number of boxes to show and write
	 */
	public VectorSettingRow(SettingDescriptor descriptor, int components) : base(descriptor) {
		m_components = components;
		Parse(ToastSettings.GetText(descriptor.Key));
	}

	public bool IsVec2 => m_components == 2;
	public bool IsVec3 => m_components == 3;
	public bool IsVec4 => m_components == 4;

	public double Minimum => Descriptor.HasRange ? Descriptor.Min : double.NegativeInfinity;
	public double Maximum => Descriptor.HasRange ? Descriptor.Max : double.PositiveInfinity;

	/**
	 * @brief Writes the vector
	 * @param value  Unused
	 */
	partial void OnXChanged(float value) => Write();

	/**
	 * @brief Writes the vector
	 * @param value  Unused
	 */
	partial void OnYChanged(float value) => Write();

	/**
	 * @brief Writes the vector
	 * @param value  Unused
	 */
	partial void OnZChanged(float value) => Write();

	/**
	 * @brief Writes the vector
	 * @param value  Unused
	 */
	partial void OnWChanged(float value) => Write();

	private void Write() {
		if (SuppressWrite) return;
		var parts = new[] { X, Y, Z, W }.Take(m_components).Select(v => v.ToString("R", CultureInfo.InvariantCulture));
		if (ToastSettings.SetText(Key, string.Join(' ', parts), out var error)) {
			Error = string.Empty;
			Written();
		} else Error = error;
	}

	protected override void ReadValue() => Parse(ToastSettings.GetText(Key));

	/**
	 * @brief Fills X..W from space-separated text, missing or bad numbers become 0
	 *
	 * Restores SuppressWrite to what it was rather than clearing it, because
	 * it runs both from the constructor and from inside Reload().
	 *
	 * @param text  Engine text form
	 */
	private void Parse(string text) {
		var numbers = text.Split(' ', StringSplitOptions.RemoveEmptyEntries)
			.Select(p => float.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0f)
			.ToArray();

		float At(int i) => i < numbers.Length ? numbers[i] : 0f;

		var previous = SuppressWrite;
		SuppressWrite = true;
		X = At(0);
		Y = At(1);
		Z = At(2);
		W = At(3);
		SuppressWrite = previous;
	}
}

/**
 * @brief One element of an array setting, edited as text
 * @ingroup editor_settings
 */
public sealed partial class ArrayItem : ObservableObject {
	[ObservableProperty] private string m_text;

	/**
	 * @brief Wraps one element
	 * @param text  Display text
	 */
	public ArrayItem(string text) {
		m_text = text;
	}
}

/**
 * @brief List editor for array settings, such as `project.databases` or `editor.asset_browser.hidden_patterns`
 *
 * The engine's text form for arrays is elements joined with `;`, string
 * elements in double quotes with `\"` and `\\` escapes. Each element is
 * edited as its own text box; adding, removing or editing any of them
 * re-encodes the whole list and writes it in one SetText() call. If the
 * engine rejects an element, the error shows on the row and nothing is written.
 *
 * @ingroup editor_settings
 */
public sealed partial class ArraySettingRow : SettingRow {
	private string? m_lastText;

	/**
	 * @brief Hooks item changes and fills the list from the engine
	 * @param descriptor  Array setting
	 */
	public ArraySettingRow(SettingDescriptor descriptor) : base(descriptor) {
		Items.CollectionChanged += OnItemsChanged;
		Fill(ToastSettings.GetText(descriptor.Key));
	}

	public ObservableCollection<ArrayItem> Items { get; } = [];

	private bool IsStrings => Descriptor.ValueType == SettingType.String;

	private string NewElement => Descriptor.ValueType switch {
		SettingType.Bool => "false",
		SettingType.String => string.Empty,
		SettingType.Vec2 => "0 0",
		SettingType.Vec3 => "0 0 0",
		SettingType.Vec4 => "0 0 0 0",
		SettingType.Quat => "0 0 0 1",
		SettingType.Asset => string.Empty,
		_ => "0"
	};

	[RelayCommand]
	private void Add() {
		Items.Add(new ArrayItem(NewElement));
	}

	/**
	 * @brief Moves the per-item change handler to new items and writes the list
	 * @param sender  Items
	 * @param e       What changed
	 */
	private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e) {
		if (e.OldItems is not null)
			foreach (ArrayItem item in e.OldItems) item.PropertyChanged -= OnItemChanged;
		if (e.NewItems is not null)
			foreach (ArrayItem item in e.NewItems) item.PropertyChanged += OnItemChanged;
		Commit();
	}

	/**
	 * @brief An element's text changed; write the list
	 * @param sender  The item
	 * @param e       Unused
	 */
	private void OnItemChanged(object? sender, PropertyChangedEventArgs e) {
		Commit();
	}

	private void Commit() {
		if (SuppressWrite || m_filling) return;
		var text = string.Join(';', Items.Select(i => Encode(i.Text)));
		if (ToastSettings.SetText(Key, text, out var error)) {
			m_lastText = ToastSettings.GetText(Key);
			Error = string.Empty;
			Written();
		} else Error = error;
	}

	protected override void ReadValue() => Fill(ToastSettings.GetText(Key));

	private bool m_filling;

	/**
	 * @brief Rebuilds Items from the engine's text, unless it hasn't changed since the last write or read
	 * @param text  Engine text form
	 */
	private void Fill(string text) {
		if (text == m_lastText) return;
		m_lastText = text;

		m_filling = true;
		try {
			Items.Clear();
			foreach (var element in SplitElements(text)) Items.Add(new ArrayItem(Decode(element)));
		} finally {
			m_filling = false;
		}
	}

	/**
	 * @brief Strips quotes and unescapes a string element for display, other types pass through
	 * @param element  One element of the text form
	 * @return Display text
	 */
	private string Decode(string element) {
		if (!IsStrings || element.Length < 2 || element[0] != '"' || element[^1] != '"') return element;
		return element[1..^1].Replace("\\\"", "\"").Replace("\\\\", "\\");
	}

	/**
	 * @brief Quotes and escapes a string element for the engine, other types pass through
	 * @param shown  Display text
	 * @return Element in text form
	 */
	private string Encode(string shown) {
		return IsStrings ? "\"" + shown.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"" : shown;
	}

	/**
	 * @brief Splits an array's text form on `;`, ignoring semicolons inside quotes
	 *
	 * Elements are trimmed but not unquoted. Blank text gives an empty list.
	 *
	 * @param text  Array text form, e.g. `"a";"b;c";"d"`
	 * @return The raw elements
	 */
	public static List<string> SplitElements(string text) {
		var parts = new List<string>();
		if (string.IsNullOrWhiteSpace(text)) return parts;

		// One pass with a quote flag. A backslash inside quotes skips the next
		// character, so an escaped \" doesn't end the string. The final element
		// has no trailing ';' and is added after the loop.
		var start = 0;
		var quoted = false;
		for (var i = 0; i < text.Length; i++) {
			if (text[i] == '\\' && quoted) i++;
			else if (text[i] == '"') quoted = !quoted;
			else if (text[i] == ';' && !quoted) {
				parts.Add(text[start..i].Trim());
				start = i + 1;
			}
		}

		parts.Add(text[start..].Trim());
		return parts;
	}
}
