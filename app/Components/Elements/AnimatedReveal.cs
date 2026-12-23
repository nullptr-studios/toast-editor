/**
 * @file AnimatedReveal.cs
 * @author Xein
 * @date 10 Nov 2026
 * @brief Decorator that slides its child open and closed by animating its height
 * @ingroup editor_components
 */

using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

namespace editor.Components.Elements;

/**
 * @brief Collapsible container that animates between zero height and its child's natural height
 *
 * Wrap the body of a foldable section in it and bind IsExpanded. A change runs a 180 ms cubic ease-out,
 * stepped by an 8 ms DispatcherTimer, and the child is hidden once fully closed so it stops taking
 * input. If the control isn't in a visual tree yet, it snaps to the end state with no animation. The
 * inspector's component sections and the asset browser settings panel use it.
 *
 * @code{.xml}
 * <elements:AnimatedReveal IsExpanded="{Binding Expanded}">
 *     <StackPanel Spacing="4"> ... </StackPanel>
 * </elements:AnimatedReveal>
 * @endcode
 * @ingroup editor_components
 */
public sealed class AnimatedReveal : Decorator {
	public static readonly StyledProperty<bool> IsExpandedProperty =
		AvaloniaProperty.Register<AnimatedReveal, bool>(nameof(IsExpanded), true);
	private DispatcherTimer? m_timer;
	private double? m_height;
	public bool IsExpanded { get => GetValue(IsExpandedProperty); set => SetValue(IsExpandedProperty, value); }
	public AnimatedReveal() { ClipToBounds = true; }

	/**
	 * @brief Starts the open or close animation when IsExpanded changes
	 * @param change  The property change
	 */
	protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
		base.OnPropertyChanged(change);
		if (change.Property != IsExpandedProperty) return;
		m_timer?.Stop();
		var child = Child;
		if (child is null || TopLevel.GetTopLevel(this) is null) { m_height = null; InvalidateMeasure(); return; }
		var from = Bounds.Height;
		child.IsVisible = true;
		child.Measure(new Size(Bounds.Width, double.PositiveInfinity));
		var to = IsExpanded ? child.DesiredSize.Height : 0;
		m_height = from;
		var clock = Stopwatch.StartNew();
		var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(8) };
		m_timer = timer;
		timer.Tick += (_, _) => {
			var t = Math.Min(clock.Elapsed.TotalMilliseconds / 180, 1);
			m_height = from + (to - from) * (1 - Math.Pow(1 - t, 3));
			if (t >= 1) {
				timer.Stop(); m_timer = null; m_height = null;
				if (Child is not null) Child.IsVisible = IsExpanded;
			}
			InvalidateMeasure();
		};
		timer.Start();
		InvalidateMeasure();
	}

	/**
	 * @brief Measures the child with unlimited height and reports the animated height
	 * @param availableSize  Space offered by the parent
	 * @return Child width and the current animated height
	 */
	protected override Size MeasureOverride(Size availableSize) {
		if (Child is null) return default;
		if (m_timer is null) Child.IsVisible = IsExpanded;
		Child.Measure(new Size(availableSize.Width, double.PositiveInfinity));
		return new Size(Child.DesiredSize.Width, m_height ?? (IsExpanded ? Child.DesiredSize.Height : 0));
	}

	/**
	 * @brief Arranges the child at full height so it slides out from under the clip instead of squashing
	 * @param finalSize  Size given by the parent
	 * @return @p finalSize
	 */
	protected override Size ArrangeOverride(Size finalSize) {
		Child?.Arrange(new Rect(0, 0, finalSize.Width, Math.Max(finalSize.Height, Child.DesiredSize.Height)));
		return finalSize;
	}

	/**
	 * @brief Stops any running animation so the timer doesn't outlive the control
	 * @param e  Detach args
	 */
	protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) {
		m_timer?.Stop(); m_timer = null; m_height = null;
		base.OnDetachedFromVisualTree(e);
	}
}
