/**
 * @file PhysicsLayersViewModel.cs
 * @author Xein
 * @date 12 Oct 2026
 * @brief The Physics Layers page of Project Settings: names and short tags for the 32 layers
 * @ingroup editor_workspace
 */

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using editor.Engine;

namespace editor.Workspace;

/**
 * @brief One physics layer row: an editable name and a tag of up to 3 characters
 *
 * Edits go straight to the engine settings `physics.layers.<i>.name` and `physics.layers.<i>.abbr`.
 * Layer 0 is always "Default" / "0" and can't be edited. The tag is what the inspector's layer grids show.
 * @ingroup editor_workspace
 */
public sealed partial class PhysicsLayerRow : ObservableObject {
	private bool m_suppressWrite;
	[ObservableProperty] private string m_abbreviation;
	[ObservableProperty] private string m_name;

	/**
	 * @brief Reads the current name and tag of a layer
	 * @param index Layer index, 0..31
	 */
	public PhysicsLayerRow(int index) {
		Index = index;
		m_name = PhysicsLayers.Name(index);
		m_abbreviation = PhysicsLayers.Abbreviation(index);
	}

	public int Index { get; }
	public bool Editable => Index != 0;

	partial void OnNameChanged(string value) {
		if (m_suppressWrite || !Editable) return;
		ToastSettings.SetString(PhysicsLayers.NameKey(Index), value);
	}

	partial void OnAbbreviationChanged(string value) {
		if (m_suppressWrite || !Editable) return;
		if (value.Length > PhysicsLayers.MaxAbbreviationLength) {
			Abbreviation = value[..PhysicsLayers.MaxAbbreviationLength];
			return;
		}

		ToastSettings.SetString(PhysicsLayers.AbbreviationKey(Index), value);
	}

	public void Reload() {
		m_suppressWrite = true;
		Name = PhysicsLayers.Name(Index);
		Abbreviation = PhysicsLayers.Abbreviation(Index);
		m_suppressWrite = false;
	}
}

/**
 * @brief Project Settings page listing all PhysicsLayers::Count (32) layers
 * @ingroup editor_workspace
 */
public sealed class PhysicsLayersViewModel {
	public PhysicsLayersViewModel() {
		for (var i = 0; i < PhysicsLayers.Count; i++) Layers.Add(new PhysicsLayerRow(i));
	}

	public ObservableCollection<PhysicsLayerRow> Layers { get; } = [];

	public void Reload() {
		foreach (var layer in Layers) layer.Reload();
	}
}
