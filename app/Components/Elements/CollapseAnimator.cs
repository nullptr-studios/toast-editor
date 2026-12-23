/**
 * @file CollapseAnimator.cs
 * @author Xein
 * @date 11 Nov 2026
 * @brief Tiny timer-driven tween used for collapse and expand animations
 * @ingroup editor_components
 */

using System;
using System.Diagnostics;
using Avalonia.Threading;

namespace editor.Components.Elements;

/**
 * @brief Runs a 180 ms cubic ease-out from one value to another on the UI thread
 *
 * Same curve and timing as AnimatedReveal, without the layout part, for code that animates a
 * height or width itself. Nothing in the app calls it right now; AnimatedReveal has its own copy of
 * the loop.
 *
 * @code
 * m_anim?.Stop();
 * m_anim = CollapseAnimator.Run(panel.Bounds.Height, 0, h => panel.Height = h, () => panel.IsVisible = false);
 * @endcode
 * @mainthread
 * @ingroup editor_components
 */
public static class CollapseAnimator {
	public const int DurationMs = 180;

	/**
	 * @brief Starts an 8 ms DispatcherTimer that calls @p apply with eased values until it reaches @p to
	 * @param from Start value
	 * @param to End value; @p apply always gets exactly this on the last tick
	 * @param apply Called on every tick with the current value
	 * @param done Called once after the final value is applied
	 * @return The running timer, stop it to cancel; @p done then never runs
	 */
	public static DispatcherTimer Run(double from, double to, Action<double> apply, Action? done = null) {
		var clock = Stopwatch.StartNew();
		var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(8) };
		timer.Tick += (_, _) => {
			var t = Math.Min(clock.ElapsedMilliseconds / (double)DurationMs, 1.0);
			if (t >= 1) {
				timer.Stop();
				apply(to);
				done?.Invoke();
				return;
			}
			apply(from + (to - from) * (1 - Math.Pow(1 - t, 3)));
		};
		timer.Start();
		return timer;
	}
}
