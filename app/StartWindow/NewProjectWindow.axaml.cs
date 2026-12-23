/**
 * @file NewProjectWindow.axaml.cs
 * @author Xein
 * @date 28 May 2026
 * @brief The New project dialog, which scaffolds a project folder from the bundled template.
 * @ingroup editor_start
 */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using editor.Components.Modals;
using Lucide.Avalonia;

namespace editor.StartWindow;

/**
 * @brief Modal that asks for a project name and location and writes the starter files
 *
 * The folder name is the title lowercased with spaces turned into
 * underscores, inside the chosen location (Documents by default). Pressing
 * Create writes, from `Resources/files`:
 *
 * - `<name>.toast`, the project manifest, from `project.toast.template`
 * - `.toast/`, `artwork/` and `assets/` folders
 * - `.gitignore` and `.luarc.json`
 * - `lib/xmake.lua` and `lib/src/game_extension.cpp`, the game's C++ extension
 *
 * `{NAME}`, `{ID}` and `{NS}` in the templates become the title, the id
 * `com.game.<ns>` and the namespace (title with anything that isn't an ASCII
 * letter or digit turned into `_`, prefixed with `game_` if it starts with
 * a digit). There's one template; the dialog has no template picker yet.
 *
 * ShowDialog<bool> returns true when the project was created; read
 * ProjectPath to open it. It refuses to write into a folder that already
 * exists, and closes with false after showing the error.
 *
 * Enter creates, Escape leaves the title box or cancels.
 *
 * @see @ref editor_start
 * @ingroup editor_start
 */
public partial class NewProjectWindow : Window {
	private string m_baseFolderPath;
	private string? m_projectFolder;

	public NewProjectWindow() {
		InitializeComponent();

		m_baseFolderPath = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
		UpdateProjectData();

		AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);
	}

	public string ProjectTitle { get; private set; } = "";
	public string ProjectPath { get; private set; } = "";
	public List<uint> ProjectVersion { get; private set; } = [1, 0, 0];
	public List<string> ProjectDatabases { get; } = ["assets"];
	public string ProjectThumbnail { get; private set; } = "";

	private void UpdateProjectData() {
		ProjectTitle = string.IsNullOrWhiteSpace(TitleTextbox.Text) ? "Untitled Project" : TitleTextbox.Text;
		var formattedTitle = ProjectTitle.ToLowerInvariant().Replace(" ", "_");

		var projectDirectory = Path.Combine(m_baseFolderPath, formattedTitle);
		m_projectFolder = projectDirectory;

		if (PathTextbox is not null) {
			PathTextbox.Text = projectDirectory;
		}

		ProjectPath = Path.Combine(projectDirectory, formattedTitle + ".toast");
		ProjectThumbnail = Path.Combine(projectDirectory, "thumbnail.png");
	}

	/**
	 * @brief Keeps the path preview in step with the title box
	 * @param sender  Title box
	 * @param e       Unused
	 */
	private void Name_OnTextChanged(object? sender, TextChangedEventArgs e) {
		UpdateProjectData();
	}

	/**
	 * @brief Opens a folder picker for the parent location
	 * @param sender  Folder button
	 * @param e       Unused
	 */
	private async void Folder_OnClick(object? sender, RoutedEventArgs e) {
		var topLevel = GetTopLevel(this);
		if (topLevel == null) return;

		var folders = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions {
			Title = "Select Project Location",
			AllowMultiple = false
		});

		if (folders.Count <= 0) return;

		m_baseFolderPath = folders[0].Path.LocalPath;
		UpdateProjectData();
	}

	/**
	 * @brief Resolves a path inside the editor's `Resources` folder
	 * @param relative  Path relative to `Resources`
	 * @return Absolute path
	 */
	private static string Res(string relative) => Path.Combine(AppContext.BaseDirectory, "Resources", relative);

	/**
	 * @brief Writes the project and closes with true, or shows the error and closes with false
	 *
	 * A failure halfway leaves the partly written folder behind; you'll have
	 * to delete it before trying the same name again.
	 *
	 * @param sender  Create button, or the window on Enter
	 * @param e       Unused
	 */
	private async void Create_OnClick(object? sender, RoutedEventArgs e) {
		UpdateProjectData();
		ProjectVersion = [1, 0, 0];

		try {
			// Never write into an existing folder: we'd overwrite someone's files.
			if (Directory.Exists(m_projectFolder))
				throw new IOException($"A folder already exists at \"{m_projectFolder}\".");

			Directory.CreateDirectory(m_projectFolder!);

			// Derive the identifiers the templates need. The namespace has to be a
			// valid C++ identifier (it's used in game_extension.cpp), so anything
			// outside [a-z0-9] becomes '_' and a leading digit gets a game_ prefix.
			// The title is escaped for a TOML basic string.
			var ns = new string(ProjectTitle.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_').ToArray()).Trim('_');
			if (ns.Length == 0 || char.IsAsciiDigit(ns[0])) ns = "game_" + ns;
			var id = "com.game." + ns;
			var name = ProjectTitle.Replace("\\", "\\\\").Replace("\"", "\\\"");
			string Fill(string text) => text.Replace("{NAME}", name).Replace("{ID}", id).Replace("{NS}", ns);

			// the one manifest of the project, the game code in lib uses it too
			File.WriteAllText(ProjectPath, Fill(File.ReadAllText(Res("files/project.toast.template"))));

			// Folder skeleton: .toast holds editor cache and state, artwork holds
			// source art, assets is the assets:// database.
			Directory.CreateDirectory(Path.Combine(m_projectFolder ?? throw new InvalidOperationException(), ".toast"));
			Directory.CreateDirectory(Path.Combine(m_projectFolder, "artwork"));
			Directory.CreateDirectory(Path.Combine(m_projectFolder, "assets"));

			File.Copy(Res("files/project.gitignore"), Path.Combine(m_projectFolder, ".gitignore"));
			File.Copy(Res("files/project.luarc.json"), Path.Combine(m_projectFolder, ".luarc.json"));

			// The game's own C++ extension, built by xmake against $TOAST_SDK when
			// the project opens.
			var lib = Path.Combine(m_projectFolder, "lib");
			Directory.CreateDirectory(Path.Combine(lib, "src"));
			File.Copy(Res("files/lib/xmake.lua"), Path.Combine(lib, "xmake.lua"));
			File.WriteAllText(Path.Combine(lib, "src", "game_extension.cpp"),
				Fill(File.ReadAllText(Res("files/lib/src/game_extension.cpp.template"))));

			Close(true);
		} catch (Exception ex) {
			var modal = new MessageModal(new ModalConfig(
				"Failed to create project",
				ex.Message,
				Icon: LucideIconKind.CircleX,
				IconColor: Application.Current!.TryGetResource("Red", null, out var r) ? r as SolidColorBrush : null
			));
			await modal.ShowDialog(this);
			Close(false);
		}
	}

	/**
	 * @brief Cancels the dialog
	 * @param sender  Cancel button
	 * @param e       Unused
	 */
	private void Exit_OnClick(object? sender, RoutedEventArgs e) {
		Close(false);
	}

	/**
	 * @brief Enter creates; Escape unfocuses the title box first, then cancels on a second press
	 * @param sender  The window
	 * @param e       Key event, tunnelled so it fires before the text box sees it
	 */
	private void OnWindowKeyDown(object? sender, KeyEventArgs e) {
		switch (e.Key) {
			case Key.Enter:
				e.Handled = true;
				Create_OnClick(sender, e);
				break;
			case Key.Escape:
				e.Handled = true;
				if (FocusManager?.GetFocusedElement() == TitleTextbox)
					FocusManager.Focus(null);
				else
					Exit_OnClick(sender, e);
				break;
		}
	}
}
