/**
 * @file DiscordPresence.cs
 * @author Xein
 * @date 23 Dec 2026
 * @brief Discord rich presence: the open project, what you're doing in it and for how long
 * @ingroup editor_workspace
 */

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Avalonia.Threading;
using DiscordRPC;
using editor.Assets;
using editor.Engine;
using Tomlyn;
using Tomlyn.Model;
using RichPresenceAssets = DiscordRPC.Assets;

namespace editor.Workspace;

/**
 * @brief Keeps the Discord status in step with what the editor is showing
 *
 * On project selection it says so, while a project loads it shows `Loading`, and in the editor it shows
 * the project name, then `Editing`, `Playing` or `Simulating` followed by the active tab's name. The timer
 * counts from when the editor process started. The state is polled, so project launches, tab switches,
 * renames and play mode all show up without hooking each of them. Without Discord running it does nothing;
 * the client keeps trying to connect in the background.
 *
 * @ingroup editor_workspace
 * @mainthread
 */
public sealed class DiscordPresence : IDisposable {
	private const string s_applicationId = "1555592060130562088";
	private const string s_largeImageKey = "icon";

	private readonly DiscordRpcClient m_client = new(s_applicationId);
	private readonly DispatcherTimer m_timer = new() { Interval = TimeSpan.FromSeconds(2) };
	private readonly Timestamps m_timestamps = new(Process.GetCurrentProcess().StartTime.ToUniversalTime());
	private string m_projectPath = "";
	private string? m_projectName;
	private (string?, string)? m_last;

	public DiscordPresence() {
		m_client.Initialize();
		m_timer.Tick += (_, _) => Update();
		m_timer.Start();
		Update();
	}

	public void Dispose() {
		m_timer.Stop();
		if (m_client.IsDisposed) return;
		m_client.ClearPresence();
		m_client.Dispose();
	}

	private void Update() {
		var path = ProjectContext.IsInitialized ? ProjectContext.ProjectPath : "";
		if (path != m_projectPath) {
			m_projectPath = path;
			m_projectName = path.Length == 0 ? null : ReadProjectName();
		}

		var state = m_projectName is null ? "Selecting a project"
			: MainWindowViewModel.Current is { } editor ? Describe(editor.ActiveWorkspace)
			: "Loading";
		if (m_last == (m_projectName, state)) return;
		m_last = (m_projectName, state);

		m_client.SetPresence(new RichPresence {
			Details = m_projectName,
			State = state,
			Timestamps = m_timestamps,
			Assets = new RichPresenceAssets { LargeImageKey = s_largeImageKey, LargeImageText = "Toast Engine" }
		});
	}

	/**
	 * @brief Builds the status line for a workspace
	 * @param workspace  Active tab, or null
	 * @return `Editing <name>` and its play mode variants, or an idle line with no tab open
	 */
	private static string Describe(WorkspaceViewModel? workspace) {
		if (workspace is null) return "In the editor";

		var verb = workspace.PlayState switch {
			PlayState.Playing or PlayState.PlayingExternal => "Playing",
			PlayState.Simulating => "Simulating",
			_ => "Editing"
		};
		return Truncate($"{verb} {workspace.Title}");
	}

	/**
	 * @brief Reads `name` from the project's `.toast` file, falling back to its folder name
	 * @return The project name
	 */
	private static string ReadProjectName() {
		try {
			var toastFile = Directory.EnumerateFiles(ProjectContext.ProjectPath, "*.toast").FirstOrDefault();
			if (toastFile is not null &&
			    TomlSerializer.Deserialize<TomlTable>(File.ReadAllText(toastFile)) is { } table &&
			    table.TryGetValue("name", out var value) && value is string name && name.Length > 1)
				return Truncate(name);
		} catch (Exception e) {
			Log.Warn($"Discord presence couldn't read the project name: {e.Message}");
		}

		return Truncate(Path.GetFileName(ProjectContext.ProjectPath.TrimEnd(Path.DirectorySeparatorChar)));
	}

	/**
	 * @brief Cuts text to fit Discord's field limit
	 * @param text  Field text
	 * @return At most 64 characters, so the UTF-8 form stays within 128 bytes for any script
	 */
	private static string Truncate(string text) => text.Length <= 64 ? text : text[..63] + "…";
}
