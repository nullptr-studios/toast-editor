/**
 * @file ToolView.cs
 * @author Xein
 * @date 15 Dec 2026
 * @brief Root control of an extension tool panel: tool styles, data templates, and the refresh lifecycle
 * @ingroup editor_tools
 */

using System;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;

namespace editor.Tools;

/**
 * @brief Root of a tool panel, it brings the tool look and runs a ToolViewModel's refresh timer while on screen
 *
 * Make your view's root element a `t:ToolView` with a ToolViewModel as its
 * DataContext. When the panel is attached to the window the model's Start
 * runs; when it's detached (closed, or its dock tab hidden) Stop runs, so
 * a closed tool costs nothing. While the model's HasData is false the
 * template shows Message ("Waiting for the engine") in place of the content.
 *
 * @code{.xml}
 * <t:ToolView x:Class="editor.PhysicsTools.PhysicsPerfView" x:DataType="local:PhysicsPerfViewModel">
 *     <t:ToolTabs SelectedIndex="{Binding SelectedTab}"> ... </t:ToolTabs>
 * </t:ToolView>
 * @endcode
 *
 * @ingroup editor_tools
 * @see ToolViewModel
 */
public class ToolView : ContentControl {
	public static readonly StyledProperty<bool> IsReadyProperty = AvaloniaProperty.Register<ToolView, bool>(nameof(IsReady), true);
	public static readonly StyledProperty<string> MessageProperty = AvaloniaProperty.Register<ToolView, string>(nameof(Message), "");

	private ToolViewModel? m_model;
	private bool m_attached;

	public ToolView() {
		// rows, bars and stats show themselves wherever a tool puts them
		if (Application.Current?.TryGetResource("ToolTemplates", null, out var templates) == true && templates is DataTemplates list) DataTemplates.AddRange(list);
	}

	public bool IsReady { get => GetValue(IsReadyProperty); private set => SetValue(IsReadyProperty, value); }

	public string Message { get => GetValue(MessageProperty); private set => SetValue(MessageProperty, value); }

	protected override Type StyleKeyOverride => typeof(ToolView);

	/**
	 * @brief Stops the old model (if running), hooks the new one and starts it if we're on screen
	 * @param e  Unused
	 */
	protected override void OnDataContextChanged(EventArgs e) {
		base.OnDataContextChanged(e);
		if (m_model is not null) {
			m_model.PropertyChanged -= OnModelChanged;
			if (m_attached) m_model.Stop();
		}

		m_model = DataContext as ToolViewModel;
		if (m_model is null) {
			IsReady = true;
			return;
		}

		m_model.PropertyChanged += OnModelChanged;
		Sync();
		if (m_attached) m_model.Start();
	}

	/**
	 * @brief Starts the model's refresh timer
	 * @param e  Attachment args
	 */
	protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) {
		base.OnAttachedToVisualTree(e);
		m_attached = true;
		m_model?.Start();
	}

	/**
	 * @brief Stops the model's refresh timer and tells it to stop collecting
	 * @param e  Attachment args
	 */
	protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) {
		m_attached = false;
		m_model?.Stop();
		base.OnDetachedFromVisualTree(e);
	}

	/**
	 * @brief Re-syncs IsReady and Message when the model reports them (or everything) changed
	 * @param sender  Model
	 * @param e       Changed property; empty means all
	 */
	private void OnModelChanged(object? sender, PropertyChangedEventArgs e) {
		if (e.PropertyName is null or "" or nameof(ToolViewModel.HasData) or nameof(ToolViewModel.Message)) Sync();
	}

	private void Sync() {
		if (m_model is null) return;
		IsReady = m_model.HasData;
		Message = m_model.Message;
	}
}
