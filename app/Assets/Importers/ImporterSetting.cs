/**
 * @file ImporterSetting.cs
 * @author Xein
 * @date 29 Jun 2026
 * @brief Importer settings and the view models of their fields in the import windows
 * @ingroup editor_assets
 */

using System;
using System.Collections.Generic;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using Lucide.Avalonia;

namespace editor.Assets.Importers;

/**
 * @brief Editor control a setting gets
 * @ingroup editor_assets
 */
public enum SettingKind { Bool/**< Checkbox. */, Enum/**< Dropdown of ImporterSetting.Options; the value travels as a string. */, Int/**< Integer box. */, Float/**< Number box. */, String/**< Text box. */, Choice/**< Dropdown like Enum. */ }

/**
 * @brief One importer setting, read and written through callbacks
 * @param Label    Field label
 * @param Kind     Control
 * @param Get      Current value
 * @param Set      Called with the new value (bool, int, float or string)
 * @param Tooltip  Hover text, or null
 * @param Options  Dropdown entries for Enum and Choice
 * @return The record
 * @ingroup editor_assets
 */
public sealed record ImporterSetting(
	string Label,
	SettingKind Kind,
	Func<object?> Get,
	Action<object?> Set,
	string? Tooltip = null,
	IReadOnlyList<string>? Options = null);

/**
 * @brief Two-way binding adapter for one ImporterSetting; the view picks a control from the Is* flags
 * @ingroup editor_assets
 * @mainthread
 */
public partial class SettingFieldVM : ObservableObject {
	private readonly bool m_initializing = true;
	private readonly ImporterSetting m_setting;

	[ObservableProperty] private bool m_boolValue;
	[ObservableProperty] private float m_floatValue;
	[ObservableProperty] private int m_intValue;
	[ObservableProperty] private string m_stringValue = string.Empty;

	/**
	 * @brief Copies the current value into the matching field
	 * @param setting  The setting
	 */
	public SettingFieldVM(ImporterSetting setting) {
		m_setting = setting;
		var current = setting.Get();
		switch (current) {
			case bool b: m_boolValue = b; break;
			case int i: m_intValue = i; break;
			case float f: m_floatValue = f; break;
			case string s: m_stringValue = s; break;
			case Enum e: m_stringValue = e.ToString(); break;
		}

		m_initializing = false;
	}

	public string Label => m_setting.Label;
	public string? Tooltip => m_setting.Tooltip;
	public IReadOnlyList<string>? Options => m_setting.Options;

	public bool IsBool => m_setting.Kind == SettingKind.Bool;
	public bool IsEnum => m_setting.Kind is SettingKind.Enum or SettingKind.Choice;
	public bool IsInt => m_setting.Kind == SettingKind.Int;
	public bool IsFloat => m_setting.Kind == SettingKind.Float;
	public bool IsString => m_setting.Kind == SettingKind.String;

	/**
	 * @brief Writes a checkbox change back
	 * @param value  New value
	 */
	partial void OnBoolValueChanged(bool value) {
		if (!m_initializing) m_setting.Set(value);
	}

	/**
	 * @brief Writes a text or dropdown change back
	 * @param value  New value
	 */
	partial void OnStringValueChanged(string value) {
		if (!m_initializing && m_setting.Kind is SettingKind.Enum or SettingKind.Choice or SettingKind.String)
			m_setting.Set(value);
	}

	/**
	 * @brief Writes an integer change back
	 * @param value  New value
	 */
	partial void OnIntValueChanged(int value) {
		if (!m_initializing) m_setting.Set(value);
	}

	/**
	 * @brief Writes a number change back
	 * @param value  New value
	 */
	partial void OnFloatValueChanged(float value) {
		if (!m_initializing) m_setting.Set(value);
	}
}

/**
 * @brief Collapsible card with one importer's settings; its collapse is remembered by importer name
 * @ingroup editor_assets
 * @mainthread
 */
public partial class ImporterSettingsCardVM : ObservableObject {
	private readonly string m_persistKey;
	private readonly ImportTreeState m_state;

	[ObservableProperty] private bool m_expanded;

	/**
	 * @brief Builds the card
	 * @param importer  Importer
	 * @param state     Saved UI state
	 */
	public ImporterSettingsCardVM(IAssetImporter importer, ImportTreeState state) {
		DisplayName = importer.DisplayName;
		Icon = importer.Icon;
		m_state = state;
		m_persistKey = importer.DisplayName;
		m_expanded = !state.GetCardCollapsed(m_persistKey);
		Fields = importer.GetSettings().Select(s => new SettingFieldVM(s)).ToList();
	}

	public string DisplayName { get; }
	public LucideIconKind Icon { get; }
	public IReadOnlyList<SettingFieldVM> Fields { get; }

	/**
	 * @brief Saves the collapse
	 * @param value  Expanded
	 */
	partial void OnExpandedChanged(bool value) {
		m_state.SetCardCollapsed(m_persistKey, !value);
	}
}
