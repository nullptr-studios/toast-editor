/**
 * @file ToolSettings.cs
 * @author Xein
 * @date 15 Dec 2026
 * @brief In-panel settings editor for tools: rows the native side describes in JSON, edited with live preview
 * @ingroup editor_tools
 */

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.ComponentModel;
using editor.Components.Elements;

namespace editor.Tools;

/**
 * @brief One setting as the native side describes it, read from JSON with snake_case names
 *
 * The graphics tool reads a list of these from its extension, e.g.
 * `{"path":"shadows.cascades","name":"Cascades","type":"int","value":4,"min":1,"max":4}`.
 * This is separate from the engine's ToastSettings tree (see @ref editor_settings);
 * it's for tools that show a few live knobs next to their graphs.
 *
 * @ingroup editor_tools
 */
public class SettingRow {
	public string Path { get; init; } = "";
	public string Name { get; init; } = "";
	public string Description { get; init; } = "";
	public bool Restart { get; init; }
	public bool PresetDriven { get; init; }
	public string Type { get; init; } = "";
	public JsonElement Value { get; init; }
	public string[] Options { get; init; } = [];
	public JsonElement? Min { get; init; }
	public JsonElement? Max { get; init; }

	public bool Bounded => Min is { ValueKind: JsonValueKind.Number } && Max is { ValueKind: JsonValueKind.Number };
}

/**
 * @brief Receives an edit from a settings row
 * @param setting  The edited row
 * @param value    New value; bools are 1/0 and choices are the option index
 * @param commit   True for a final value, false for a preview while a slider is held
 * @ingroup editor_tools
 */
public delegate void SettingSink(SettingViewModel setting, double value, bool commit);

/**
 * @brief View model of one settings row; the subclass picks the editor (checkbox, dropdown, slider, number box, text)
 *
 * Reads from the native side come in on every refresh. To keep them from
 * fighting the user, Update ignores the value while an edit is open and for
 * 500 ms after the last value sent, because a refresh can carry a frame from
 * before the engine took the edit.
 *
 * @ingroup editor_tools
 */
public abstract class SettingViewModel : ObservableObject {
	private const long k_echoMs = 500;

	private string m_name = "";
	private bool m_restart;
	private string? m_tip;
	private string? m_note;
	private string? m_warning;
	private bool m_enabled = true;
	private long m_sentAt = -k_echoMs;

	internal SettingSink? Sink { get; set; }
	internal string Shape { get; private set; } = "";

	public bool ApplyOnRelease { get; private set; }
	public string Path { get; private set; } = "";
	public bool PresetDriven { get; private set; }

	internal bool Editing { get; set; }
	protected bool Updating { get; private set; }

	public string Name { get => m_name; private set => SetProperty(ref m_name, value); }
	public bool Restart { get => m_restart; private set => SetProperty(ref m_restart, value); }
	public string? Tip { get => m_tip; private set => SetProperty(ref m_tip, value); }
	public string? Note { get => m_note; set => SetProperty(ref m_note, value); }
	public string? Warning { get => m_warning; set => SetProperty(ref m_warning, value); }
	public bool Enabled { get => m_enabled; set => SetProperty(ref m_enabled, value); }

	/**
	 * @brief Fingerprint of the editor a row needs: type, option count, bounds
	 * @param row  Row
	 * @return E.g. `float|0|True|0.01.0`
	 */
	internal static string ShapeOf(SettingRow row) =>
		$"{row.Type}|{row.Options.Length}|{row.Bounded}|{(row.Bounded ? row.Min!.Value.GetRawText() + row.Max!.Value.GetRawText() : "")}";

	/**
	 * @brief Makes the right editor for a row and fills it
	 *
	 * `bool` gives a checkbox, `int` with Options a dropdown, a bounded number
	 * a slider, an unbounded number a drag box, anything else read-only text.
	 *
	 * @param row             Row
	 * @param applyOnRelease  Sliders commit only on release
	 * @param tips            Optional rewrite of the description into the tooltip
	 * @return The editor
	 */
	internal static SettingViewModel Create(SettingRow row, bool applyOnRelease, Func<string, string>? tips) {
		SettingViewModel editor = row.Type switch {
			"bool" => new BoolSetting(),
			"int" when row.Options.Length > 0 => new ChoiceSetting(row.Options),
			"int" or "float" when row.Bounded => new SliderSetting(row.Min!.Value.GetDouble(), row.Max!.Value.GetDouble(), row.Type == "int"),
			"int" or "float" => new NumberSetting(row.Type == "int"),
			_ => new TextSetting(row.Type == "array" ? "array" : "")
		};
		editor.ApplyOnRelease = applyOnRelease;
		editor.Shape = ShapeOf(row);
		editor.Update(row, tips);
		return editor;
	}

	/**
	 * @brief Refreshes the label, tooltip and flags from a newer read, and the value unless an edit is open or was just sent
	 * @param row   Newer description of the same setting
	 * @param tips  Optional rewrite of the description into the tooltip
	 */
	internal void Update(SettingRow row, Func<string, string>? tips) {
		Path = row.Path;
		PresetDriven = row.PresetDriven;
		Name = row.Name;
		Restart = row.Restart;
		var tip = tips?.Invoke(row.Description) ?? row.Description;
		Tip = tip.Length == 0 ? null : tip;
		// a read can come from a frame before the engine took the last edit
		if (Editing || Environment.TickCount64 - m_sentAt < k_echoMs) return;
		Updating = true;
		try {
			Fill(row.Value);
		} finally {
			Updating = false;
		}
	}

	/**
	 * @brief Shows a value read from the native side; values of the wrong JSON kind are ignored
	 * @param value  Value
	 */
	protected abstract void Fill(JsonElement value);

	/**
	 * @brief Shows a bool value without sending it, for a setting that can't take effect right now
	 * @param value  Value to show
	 */
	public void Show(bool value) {
		Updating = true;
		try {
			Fill(JsonSerializer.SerializeToElement(value));
		} finally {
			Updating = false;
		}
	}

	/**
	 * @brief Sends a value to the sink and starts the 500 ms echo window
	 * @param value   Value
	 * @param commit  Final value, or a preview
	 */
	protected void Send(double value, bool commit) {
		m_sentAt = Environment.TickCount64;
		Sink?.Invoke(this, value, commit);
	}
}

/**
 * @brief Checkbox row; sends 1 or 0 on every toggle
 * @ingroup editor_tools
 */
public sealed class BoolSetting : SettingViewModel {
	private bool m_checked;

	public bool Checked {
		get => m_checked;
		set {
			if (SetProperty(ref m_checked, value) && !Updating) Send(value ? 1 : 0, true);
		}
	}

	protected override void Fill(JsonElement value) {
		if (value.ValueKind is JsonValueKind.True or JsonValueKind.False) Checked = value.GetBoolean();
	}
}

/**
 * @brief Dropdown row for an `int` setting with named options; sends the option index
 * @param options  Option names in index order
 * @ingroup editor_tools
 */
public sealed class ChoiceSetting(string[] options) : SettingViewModel {
	private int m_selected = -1;

	public string[] Options { get; } = options;

	public int Selected {
		get => m_selected;
		set {
			if (!SetProperty(ref m_selected, value)) return;
			OnPropertyChanged(nameof(Choice));
			if (!Updating && value >= 0) Send(value, true);
		}
	}

	public string? Choice {
		get => m_selected >= 0 && m_selected < Options.Length ? Options[m_selected] : null;
		set => Selected = value is null ? -1 : Array.IndexOf(Options, value);
	}

	protected override void Fill(JsonElement value) {
		if (value.ValueKind == JsonValueKind.Number) Selected = Math.Clamp((int)value.GetDouble(), 0, Options.Length - 1);
	}
}

/**
 * @brief Number row edited by dragging or typing; it previews while held and commits once let go
 *
 * The Settings control calls BeginEdit on press or focus and EndEdit on
 * release or blur. EndEdit commits only if the value changed.
 *
 * @param integer  Round to whole numbers
 * @ingroup editor_tools
 */
public abstract class NumberSettingBase(bool integer) : SettingViewModel {
	private double m_value;
	private double m_start;

	public bool Integer { get; } = integer;

	public double Value {
		get => m_value;
		set {
			if (Integer) value = Math.Round(value);
			if (!SetProperty(ref m_value, value)) return;
			OnPropertyChanged(nameof(Float));
			OnPropertyChanged(nameof(Int));
			if (Updating) return;
			// a drag previews live unless the setting only applies on release
			if (Editing) {
				if (!ApplyOnRelease) Send(value, false);
			} else {
				Send(value, true);
			}
		}
	}

	public float Float { get => (float)Value; set => Value = value; }
	public int Int { get => (int)Math.Round(Value); set => Value = value; }

	internal void BeginEdit() {
		if (Editing) return;
		Editing = true;
		m_start = m_value;
	}

	internal void EndEdit() {
		if (!Editing) return;
		Editing = false;
		if (m_value != m_start) Send(m_value, true);
	}

	protected override void Fill(JsonElement value) {
		if (value.ValueKind == JsonValueKind.Number) Value = value.GetDouble();
	}
}

/**
 * @brief Number row with a min and max, shown as a slider box
 * @param min      Minimum
 * @param max      Maximum
 * @param integer  Round to whole numbers
 * @ingroup editor_tools
 */
public sealed class SliderSetting(double min, double max, bool integer) : NumberSettingBase(integer) {
	public double Minimum { get; } = min;
	public double Maximum { get; } = max;
}

/**
 * @brief Unbounded number row, shown as a drag box
 * @param integer  Round to whole numbers
 * @return Primary-constructor class (doxygen reads it as a constructor)
 * @ingroup editor_tools
 */
public sealed class NumberSetting(bool integer) : NumberSettingBase(integer);

/**
 * @brief Read-only text row for strings, arrays and unknown types
 * @param text  Initial text; `array` rows start as "array"
 * @ingroup editor_tools
 */
public sealed class TextSetting(string text) : SettingViewModel {
	private string m_text = text;

	public string Text { get => m_text; private set => SetProperty(ref m_text, value); }

	protected override void Fill(JsonElement value) {
		if (value.ValueKind == JsonValueKind.String) Text = value.GetString() ?? "";
	}
}

/**
 * @brief The rows of one settings table, each refresh updates rows in place; a row's editor is only rebuilt when its kind changes
 *
 * @code
 * // from the graphics profiler in mafia-voxels
 * public SettingsList RenderScale { get; } = new(applyOnRelease: true) { Tips = SettingTip };
 * // in Refresh, with SendSetting(SettingViewModel, double, bool) forwarding to the extension:
 * RenderScale.Set([scale], SendSetting);
 * @endcode
 *
 * Bind a Settings control's ItemsSource to Items.
 *
 * @ingroup editor_tools
 */
public sealed class SettingsList {
	private readonly bool m_applyOnRelease;
	private SettingSink? m_sink;

	/**
	 * @brief Makes an empty list
	 * @param applyOnRelease  Sliders commit only on release, without previews; use it for settings that are slow to apply
	 */
	public SettingsList(bool applyOnRelease = false) {
		m_applyOnRelease = applyOnRelease;
	}

	public ObservableCollection<SettingViewModel> Items { get; } = [];

	public Func<string, string>? Tips { get; init; }

	/**
	 * @brief Brings the list in line with a fresh read
	 * @param rows     Rows from the native side
	 * @param sink     Where edits go
	 * @param enabled  False grays every row out, e.g. while the engine is paused
	 */
	public void Set(IReadOnlyList<SettingRow> rows, SettingSink sink, bool enabled = true) {
		// Same keys in the same order: patch each row in place so focus, drag
		// state and scroll survive. A row whose editor kind changed gets a new
		// view model. Any other change (added, removed, reordered) rebuilds
		// the whole list, which is rare: it only happens when the extension
		// changes what it reports.
		m_sink = sink;
		if (!rows.Select(r => r.Path).SequenceEqual(Items.Select(i => i.Path))) {
			Items.Clear();
			foreach (var row in rows) Items.Add(Make(row));
		} else {
			for (var i = 0; i < rows.Count; i++) {
				if (Items[i].Shape != SettingViewModel.ShapeOf(rows[i])) Items[i] = Make(rows[i]);
				else {
					Items[i].Sink = sink;
					Items[i].Update(rows[i], Tips);
				}
			}
		}

		foreach (var item in Items) item.Enabled = enabled;
	}

	/**
	 * @brief Creates the editor for a row and wires it to the current sink
	 * @param row  Row
	 * @return The editor
	 */
	private SettingViewModel Make(SettingRow row) {
		var editor = SettingViewModel.Create(row, m_applyOnRelease, Tips);
		editor.Sink = m_sink;
		return editor;
	}
}

/**
 * @brief Shows a SettingsList's items as rows of a name and its editor, and tracks when a number edit starts and ends
 *
 * It watches pointer and focus events from SliderBox and DragNumberBox
 * children, so view models know when to preview and when to commit.
 *
 * @ingroup editor_tools
 */
public sealed class Settings : ItemsControl {
	private NumberSettingBase? m_dragging;

	public Settings() {
		// a number being dragged only previews, the value is committed when it is let go
		AddHandler(PointerPressedEvent, OnPointerPressed, RoutingStrategies.Tunnel, true);
		AddHandler(PointerReleasedEvent, (_, _) => EndDrag(), RoutingStrategies.Tunnel, true);
		AddHandler(PointerCaptureLostEvent, (_, _) => EndDrag(), RoutingStrategies.Bubble, true);
		// a number being typed is not overwritten by the next read and is committed when its box loses focus
		AddHandler(GotFocusEvent, (_, e) => SettingAt(e.Source)?.BeginEdit(), RoutingStrategies.Bubble, true);
		AddHandler(LostFocusEvent, (_, e) => SettingAt(e.Source)?.EndEdit(), RoutingStrategies.Bubble, true);
	}

	protected override Type StyleKeyOverride => typeof(Settings);

	/**
	 * @brief Opens an edit on the number row under the press
	 * @param sender  This control
	 * @param e       Press event
	 */
	private void OnPointerPressed(object? sender, PointerPressedEventArgs e) {
		if (SettingAt(e.Source) is not { } setting) return;
		setting.BeginEdit();
		m_dragging = setting;
	}

	private void EndDrag() {
		if (m_dragging is not { } setting) return;
		m_dragging = null;
		// a box that took focus to be typed in keeps the edit open until it loses it
		if (SettingAt(TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement()) != setting) setting.EndEdit();
	}

	/**
	 * @brief Finds the number row behind a slider or drag box
	 * @param source  Event source or focused element
	 * @return The row's view model, or null if the source isn't inside a number editor
	 */
	private static NumberSettingBase? SettingAt(object? source) {
		var visual = source as Visual;
		var box = (Control?)visual?.FindAncestorOfType<SliderBox>(true) ?? visual?.FindAncestorOfType<DragNumberBoxBase>(true);
		return box?.DataContext as NumberSettingBase;
	}
}
