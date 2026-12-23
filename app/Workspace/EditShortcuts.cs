/**
 * @file EditShortcuts.cs
 * @author Xein
 * @date 27 Sep 2026
 * @brief Window-level undo, redo and hierarchy edit shortcuts
 * @ingroup editor_workspace
 */

using System.Windows.Input;
using Avalonia.Input;

namespace editor.Workspace;

/**
 * @brief Maps edit keys to history and hierarchy commands, wherever focus is in the workspace
 *
 * | Keys | Command |
 * |---|---|
 * | Ctrl+Z | undo |
 * | Ctrl+Shift+Z, Ctrl+Y | redo |
 * | Ctrl+A | add node |
 * | Ctrl+Shift+A | load (instance) a node file |
 * | Ctrl+X / Ctrl+C / Ctrl+V | cut / copy / paste |
 * | Ctrl+Shift+V | paste as child |
 * | Ctrl+D | duplicate |
 * | Ctrl+Up / Ctrl+Down | move up / down among siblings |
 * | F2 | rename |
 * | Delete | delete |
 *
 * MainWindowView calls this from its key handler only when ShortcutScope::TargetsWorkspace() agrees, so
 * Ctrl+C in a text box still copies text.
 * @ingroup editor_workspace
 */
public static class EditShortcuts {
	/**
	 * @brief Runs the command bound to the pressed keys, if any, on the selected node
	 * @param e         Key event; marked handled when a command ran
	 * @param undo      History undo command, or null with no workspace
	 * @param redo      History redo command
	 * @param hierarchy Hierarchy view model whose commands and selection to use
	 * @return True if a command ran
	 */
	public static bool Run(KeyEventArgs e, ICommand? undo, ICommand? redo, HierarchyViewModel? hierarchy) {
		var ctrl = e.KeyModifiers == KeyModifiers.Control;
		var ctrlShift = e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift);
		ICommand? command = null;
		object? parameter = null;

		if (ctrl && e.Key == Key.Z) command = undo;
		else if ((ctrlShift && e.Key == Key.Z) || (ctrl && e.Key == Key.Y)) command = redo;
		else if (ctrl && e.Key == Key.A) command = hierarchy?.AddNodeCommand;
		else if (ctrlShift && e.Key == Key.A) command = hierarchy?.LoadNodeCommand;
		else if (ctrl && e.Key == Key.X) command = hierarchy?.CutCommand;
		else if (ctrl && e.Key == Key.C) command = hierarchy?.CopyCommand;
		else if (ctrl && e.Key == Key.V) command = hierarchy?.PasteCommand;
		else if (ctrlShift && e.Key == Key.V) command = hierarchy?.PasteAsChildCommand;
		else if (ctrl && e.Key == Key.D) command = hierarchy?.DuplicateCommand;
		else if (ctrl && e.Key == Key.Up) command = hierarchy?.MoveUpCommand;
		else if (ctrl && e.Key == Key.Down) command = hierarchy?.MoveDownCommand;
		else if (e.KeyModifiers == KeyModifiers.None && e.Key == Key.F2) command = hierarchy?.RenameCommand;
		else if (e.KeyModifiers == KeyModifiers.None && e.Key == Key.Delete) command = hierarchy?.DeleteCommand;

		if (command is null) return false;
		parameter = hierarchy?.SelectedNode;
		if (!command.CanExecute(parameter)) return false;
		command.Execute(parameter);
		e.Handled = true;
		return true;
	}
}
