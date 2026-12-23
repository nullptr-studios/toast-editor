/**
 * @file ToolViewModel.cs
 * @author Xein
 * @date 15 Dec 2026
 * @brief Base view model of an extension tool panel: a refresh timer that runs only while the panel is on screen
 * @ingroup editor_tools
 */

using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;

namespace editor.Tools;

/**
 * @brief A tool's state, refreshed on a UI-thread timer (every 100 ms by default) while its ToolView is on screen
 *
 * Subclass it, implement Refresh to read the engine (usually through
 * ToolNative) and set HasData once there's something to show. Override
 * OnActiveChanged to switch native collection on and off, so a closed tool
 * costs the engine nothing.
 *
 * @code
 * public sealed class MyToolViewModel : ToolViewModel {
 *     protected override void OnActiveChanged(bool active) => s_native.Flag("my_tool_active", active);
 *     protected override async Task Refresh() {
 *         if (await s_native.JsonAsync<MySnapshot>("my_tool_snapshot") is not { } snap) return;
 *         Apply(snap);
 *         HasData = true;
 *     }
 * }
 * @endcode
 *
 * @mainthread Everything here runs on the UI thread; Refresh awaits off-thread work.
 * @ingroup editor_tools
 * @see ToolView, ToolNative
 */
public abstract class ToolViewModel : ObservableObject {
	private readonly DispatcherTimer m_timer = new();
	private bool m_refreshing;
	private int m_selectedTab;
	private bool m_hasData;
	private string m_message = "Waiting for the engine";

	protected ToolViewModel() {
		m_timer.Tick += (_, _) => _ = RunRefresh();
	}

	protected virtual TimeSpan RefreshEvery => TimeSpan.FromMilliseconds(100);

	public bool HasData { get => m_hasData; protected set => SetProperty(ref m_hasData, value); }

	public string Message { get => m_message; protected set => SetProperty(ref m_message, value); }

	/**
	 * @brief Use made-up data instead of the engine's, for the XAML previewer and for designing a tool with the engine closed
	 *
	 * Stored in AppContext under `toast.tool.sample.<type>`, so the switch
	 * survives the extension being reloaded on a save. Flipping it while running
	 * turns native collection off (or back on), calls OnSampleChanged and
	 * refreshes at once.
	 */
	public bool UseSample {
		get => AppContext.GetData(SampleKey) is true;
		set {
			if (UseSample == value) return;
			AppContext.SetData(SampleKey, value);
			if (m_timer.IsEnabled) OnActiveChanged(!value);
			OnSampleChanged();
			_ = RunRefresh();
			OnPropertyChanged();
		}
	}

	public int SelectedTab {
		get => m_selectedTab;
		set {
			if (SetProperty(ref m_selectedTab, value)) OnTabChanged();
		}
	}

	private string SampleKey => $"toast.tool.sample.{GetType().FullName}";

	/**
	 * @brief Reads the engine, or makes up a sample when UseSample is on; never runs twice at once
	 * @return Task that completes when the refresh is done
	 */
	protected abstract Task Refresh();

	/**
	 * @brief Called when the engine should start or stop collecting for this tool, sample mode needs neither
	 * @param active  True when the tool opens (and isn't on sample data), false when it closes
	 */
	protected virtual void OnActiveChanged(bool active) { }

	protected virtual void OnSampleChanged() { }

	protected virtual void OnTabChanged() { }

	protected void NotifyAll() => OnPropertyChanged(string.Empty);

	/**
	 * @brief Turns collection on, starts the timer and refreshes once; ToolView calls it when attached
	 *
	 * In the XAML previewer it only refreshes once, with no timer.
	 */
	public void Start() {
		// the previewer can draw between a refresh and its layout so it gets one steady sample frame
		if (Design.IsDesignMode) {
			_ = RunRefresh();
			return;
		}

		if (!UseSample) OnActiveChanged(true);
		m_timer.Interval = RefreshEvery;
		m_timer.Start();
		_ = RunRefresh();
	}

	public void Stop() {
		m_timer.Stop();
		OnActiveChanged(false);
	}

	/**
	 * @brief Runs Refresh unless one is already in flight, so a slow engine read drops ticks instead of piling them up
	 * @return Task of the refresh
	 */
	private async Task RunRefresh() {
		if (m_refreshing) return;
		m_refreshing = true;
		try {
			await Refresh();
		} finally {
			m_refreshing = false;
		}
	}
}
