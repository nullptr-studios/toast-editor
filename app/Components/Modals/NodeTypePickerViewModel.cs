/**
 * @file NodeTypePickerViewModel.cs
 * @author Xein
 * @date 19 Jun 2026
 * @brief View model for the "add node" picker: the reflected node type tree
 * @ingroup editor_components
 */

using System;
using System.Collections.Generic;
using System.Collections;
using System.Linq;
using System.Text.Json;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using editor.Components.Elements;
using editor.Engine;
using Lucide.Avalonia;

namespace editor.Components.Modals;

/**
 * @brief One node type in the picker tree, with its icon, color and the extension that adds it
 *
 * Types tagged Game show in italics; Hidden ones show at 40% opacity and can't be picked. The
 * extension chip only shows when it differs from the parent's, so an extension's subtree is labeled
 * once at its top.
 * @ingroup editor_components
 */
public class NodeDisplayItem : SearchableTreeItem<NodeDisplayItem> {
	/**
	 * @brief Builds the item and its whole subtree
	 * @param item         Reflected tree node
	 * @param parentOwner  Extension id of the parent
	 */
	public NodeDisplayItem(NodeTreeItem item, string parentOwner = "") {
		Name = item.Name;
		IsGame = HasAttr(item.Info.Attributes, "Game");
		IsHidden = HasAttr(item.Info.Attributes, "Hidden");
		Color = ReflectionDatabase.ResolveColor(item.Info.Name);
		var owner = string.Empty;
		if (ReflectionDatabase.NodeOwners.TryGetValue(item.Name, out var ns) && Provider(ns) is { } provider) {
			owner = provider.Id;
			ExtensionName = provider.Name;
			ExtensionColor = provider.Color.Length > 0 ? provider.Color : "Blue";
			// a node of the same extension as its parent does not repeat it
			ShowExtension = owner != parentOwner;
		}

		var iconName = ReflectionDatabase.ResolveIcon(item.Info.Name);
		Icon = NodeIconCache.Get(iconName);

		var children = item.Children.Select(c => new NodeDisplayItem(c, owner));
		AllChildren = PickerOrdering.ByName(children, child => child.Name).ToList();
		foreach (var c in AllChildren) FilteredChildren.Add(c);
		InitSegments();
	}

	public string ExtensionName { get; } = string.Empty;
	public string ExtensionColor { get; } = "TextMuted";

	public bool ShowExtension { get; }

	private static Dictionary<string, editor.Extensions.ExtensionInfo>? s_providers;

	/**
	 * @param ns  Namespace that owns a node type
	 * @return The extension with that id, or null
	 */
	private static editor.Extensions.ExtensionInfo? Provider(string ns) {
		s_providers ??= editor.Extensions.ExtensionList.Read().ToDictionary(e => e.Id, e => e);
		return s_providers.GetValueOrDefault(ns);
	}

	public static void ResetProviders() => s_providers = null;

	public bool IsGame { get; }
	public bool IsHidden { get; }
	public string Color { get; }
	public Bitmap? Icon { get; }
	public FontStyle FontStyle => IsGame ? FontStyle.Italic : FontStyle.Normal;
	public double Opacity => IsHidden ? 0.4 : 1.0;
	public IBrush TextColor { get; } = Brushes.White;

	/**
	 * @param attrs     Attributes as an array of names or an object
	 * @param attrName  Name
	 * @return Whether it's there
	 */
	private static bool HasAttr(JsonElement attrs, string attrName) {
		return attrs.ValueKind switch {
			JsonValueKind.Array => attrs.EnumerateArray()
				.Any(e => e.ValueKind == JsonValueKind.String && e.GetString() == attrName),
			JsonValueKind.Object => attrs.TryGetProperty(attrName, out _),
			_ => false
		};
	}
}

/**
 * @brief Picker over every reflected node type; returns "Namespace::Name"
 *
 * Empty when the engine hasn't loaded reflection data yet.
 * @code
 * var type = await new NodeTypeTree().ShowDialog<string?>(owner);
 * @endcode
 * @mainthread
 * @ingroup editor_components
 */
public class NodeTypePickerViewModel : PickerViewModel {
	private readonly NodeDisplayItem[] m_items;
	private readonly NodeDisplayItem? m_root;

	public NodeTypePickerViewModel() {
		NodeDisplayItem.ResetProviders();
		if (ReflectionDatabase.NodeTree is { } tree) {
			m_root = new NodeDisplayItem(tree);
			m_items = [m_root];
		} else {
			m_items = [];
		}
	}

	public override string WindowTitle => "Select Node type...";
	public override IEnumerable Items => m_items;
	public override string AcceptLabel => "Create";
	public override LucideIconKind AcceptIconKind => LucideIconKind.Plus;

	public override void UpdateFilter(string query) {
		m_root?.UpdateFilter(query);
	}

	/**
	 * @param item  Row item
	 * @return False for Hidden types
	 */
	public override bool IsSelectable(object? item) {
		return item is NodeDisplayItem { IsHidden: false };
	}

	/**
	 * @param selected  Chosen item
	 * @return "Namespace::Name"
	 */
	public override string? GetResult(object? selected) {
		if (selected is not NodeDisplayItem item) return null;
		return ReflectionDatabase.Nodes![item.Name].Namespace + "::" + item.Name;
	}
}
