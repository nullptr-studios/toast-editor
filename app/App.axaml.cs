/**
 * @file App.axaml.cs
 * @author Xein
 * @date 08 Dec 2026
 * @brief The Avalonia application: global services and the first window
 * @ingroup editor_app
 */

using System;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using editor.Components.Modals;
using editor.StartWindow;
using editor.Workspace;

namespace editor;

/**
 * @brief The editor's Application, styles and themes come from App.axaml
 * @ingroup editor_app
 * @mainthread
 * @see @ref editor_start
 */
public class App : Application {
	public static IModalService Modals { get; } = new ModalService();

	public static Window? MainWindow =>
		(Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;

	public override void Initialize() {
		AvaloniaXamlLoader.Load(this);
	}

	/**
	 * @brief Shows the start window, or opens a project straight away when a `.toast` path is on the command line
	 *
	 * The process exits when the main window closes. Because ToastEngine
	 * replaces the main window with the editor window, closing the start
	 * window after a project opened doesn't end the app.
	 */
	public override void OnFrameworkInitializationCompleted() {
		PlayModeShortcuts.Install();

		if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop) {
			desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;

			var discord = new DiscordPresence();
			desktop.Exit += (_, _) => discord.Dispose();

			var vm = new StartWindowViewModel();

			var projectArg = desktop.Args?.FirstOrDefault(a =>
				a.EndsWith(".toast", StringComparison.OrdinalIgnoreCase) && File.Exists(a));

			if (projectArg != null) {
				vm.LaunchProject(Path.GetFullPath(projectArg), null);
			} else {
				desktop.MainWindow = new StartWindow.StartWindow {
					DataContext = vm
				};
				desktop.MainWindow.Show();
			}
		}

		base.OnFrameworkInitializationCompleted();
	}
}
