/**
 * @file FieldAccessorySlot.cs
 * @author Xein
 * @date 25 Dec 2026
 * @ingroup editor_workspace
 */

using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using editor.Engine;
using editor.Extensions;

namespace editor.Workspace;

/**
 * @brief Shows what extensions registered with IEditorHost.AddFieldAccessory() for the FieldVM it's bound to
 *
 * Sits in the field template and in the array element template. It asks every extension again when it's bound
 * to another field, when an extension loads or unloads and on IEditorHost.RefreshInspector(), and it lets go
 * of the controls as soon as it leaves the screen, so an unloaded extension isn't kept in memory.
 * @mainthread
 * @ingroup editor_workspace
 */
public sealed class FieldAccessorySlot : StackPanel {
	private readonly List<InspectorFieldRef> m_fields = [];
	private bool m_attached;

	public FieldAccessorySlot() {
		Orientation = Orientation.Horizontal;
		VerticalAlignment = VerticalAlignment.Top;
	}

	protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) {
		base.OnAttachedToVisualTree(e);
		m_attached = true;
		EditorExtensionManager.Instance.FieldAccessoriesChanged += Rebuild;
		Rebuild();
	}

	protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) {
		m_attached = false;
		EditorExtensionManager.Instance.FieldAccessoriesChanged -= Rebuild;
		Clear();
		base.OnDetachedFromVisualTree(e);
	}

	protected override void OnDataContextChanged(EventArgs e) {
		base.OnDataContextChanged(e);
		if (m_attached) Rebuild();
	}

	private void Clear() {
		Children.Clear();
		foreach (var field in m_fields) field.Dispose();
		m_fields.Clear();
	}

	private void Rebuild() {
		Clear();
		if (DataContext is not FieldVM { NodeUid.Length: > 0 } vm) return;
		VerticalAlignment = vm.IsVectorLayout ? VerticalAlignment.Bottom : VerticalAlignment.Top;
		vm.RefreshLock();
		foreach (var entry in EditorExtensionManager.Instance.FieldAccessories) {
			var field = new InspectorFieldRef(vm);
			try {
				if (entry.Create(field) is { } control) {
					Children.Add(control);
					m_fields.Add(field);
					continue;
				}
			} catch (Exception ex) {
				Log.Warn($"[{entry.ExtensionId}] field accessory {entry.Id} failed on {vm.ParameterName}: {ex.Message}");
			}
			field.Dispose();
		}
	}
}

internal sealed class InspectorFieldRef(FieldVM vm) : IInspectorField, IDisposable {
	private readonly FieldVM m_owner = vm.ParentArray ?? vm;
	private Action? m_valueChanged;

	public string NodeUid => m_owner.NodeUid;
	public string ParameterName => m_owner.ParameterName;
	public string Label => m_owner.DisplayName;
	public bool IsLua => m_owner.IsLua;
	public bool ReadOnly => vm.ReadOnly;
	public WidgetKind Kind => vm.Kind;
	public int? ElementIndex => vm.ParentArray is { } array ? array.ArrayItems.IndexOf(vm) : null;
	public string Value => vm.EngineValue;

	public bool HasAttribute(string name) => m_owner.HasAttribute(name);

	public event Action? ValueChanged {
		add {
			if (m_valueChanged is null) {
				vm.PropertyChanged += OnPropertyChanged;
				m_owner.ArrayItems.CollectionChanged += OnItemsChanged;
			}
			m_valueChanged += value;
		}
		remove {
			m_valueChanged -= value;
			if (m_valueChanged is null) Unhook();
		}
	}

	public void Dispose() {
		m_valueChanged = null;
		Unhook();
	}

	private void Unhook() {
		vm.PropertyChanged -= OnPropertyChanged;
		m_owner.ArrayItems.CollectionChanged -= OnItemsChanged;
	}

	private void OnPropertyChanged(object? sender, PropertyChangedEventArgs e) {
		if (e.PropertyName is nameof(FieldVM.Bool) or nameof(FieldVM.Int) or nameof(FieldVM.Float) or nameof(FieldVM.EnumValue)
		    or nameof(FieldVM.String) or nameof(FieldVM.Ref) or nameof(FieldVM.Mask)
		    or nameof(FieldVM.X) or nameof(FieldVM.Y) or nameof(FieldVM.Z) or nameof(FieldVM.W))
			m_valueChanged?.Invoke();
	}

	private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e) => m_valueChanged?.Invoke();
}
