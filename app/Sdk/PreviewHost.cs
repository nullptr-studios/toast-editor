/**
 * @file PreviewHost.cs
 * @author Xein
 * @date 15 Dec 2026
 * @brief Entry point linked into editor extensions when an IDE builds them, so Run and Debug start the editor
 *
 * Not part of the editor itself. EditorExtension.props links this file into a
 * extension project when `ToastEditorLoad` isn't set (an IDE or a plain
 * `dotnet build`), turns the extension into a WinExe with this Program as
 * startup object, and stores the editor's path in the
 * `ToastEditorExe` assembly metadata.
 *
 * @ingroup editor_extensions
 */

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using Avalonia;

namespace ToastEditorPreview;

/**
 * @brief Launcher that starts the real editor, plus the hook the Avalonia XAML previewer needs
 *
 * Debugging this process doesn't debug the editor; attach the debugger to
 * `editor.exe` instead (or enable child process debugging).
 *
 * @ingroup editor_extensions
 */
internal static class Program {
	/**
	 * @brief Starts the editor with the same arguments and waits for it
	 * @param args  Passed through, e.g. a `.toast` path to open
	 * @return The editor's exit code, or 1 when no editor was found
	 */
	[STAThread]
	public static int Main(string[] args) {
		var editor = typeof(Program).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
			.FirstOrDefault(a => a.Key == "ToastEditorExe")?.Value;
		if (editor is null || !File.Exists(editor)) {
			Console.Error.WriteLine($"No Toast Editor at {editor}, open the Toast Editor once (it sets TOAST_EDITOR_SDK) or build toast-editor");
			return 1;
		}

		var start = new ProcessStartInfo(editor) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(editor)! };
		foreach (var arg in args) start.ArgumentList.Add(arg);
		using var process = Process.Start(start)!;
		process.WaitForExit();
		return process.ExitCode;
	}

	/**
	 * @brief Found by the Avalonia previewer on the entry point type; sets up the editor's App so styles resolve
	 * @return The builder
	 */
	public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<editor.App>().UsePlatformDetect().WithInterFont();
}
