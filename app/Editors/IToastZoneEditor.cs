/**
 * @file IToastZoneEditor.cs
 * @author Xein
 * @brief Interface for an asset editor that can be asked to open a file and to confirm closing
 * @ingroup editor_editors
 * @date 04 Jul 2026
 */

using System.Threading.Tasks;
using editor.Assets.Types;

namespace editor.Editors;

// Rough edge: nothing implements or calls this interface right now. GenericViewModel and
// SchemaViewModel have the same members but don't declare it, and MainWindowViewModel switches
// on BaseAsset.EditorTool instead. It's kept as the shape a single-document editor should have.
// MainWindowViewModel routes Asset Browser double-clicks through this
/**
 * @brief A single-document asset editor: one file open at a time, with an unsaved-changes prompt
 * @see GenericViewModel, SchemaViewModel
 * @ingroup editor_editors
 */
public interface IToastZoneEditor {
	bool IsDirty { get; }

	/**
	 * @brief Asks to save if dirty
	 * @return False if the user canceled, so the caller must not switch files
	 */
	Task<bool> ConfirmCloseCurrentAsync();

	// contentSourceRealPath loads the content from another file while staying bound to virtualPath
	/**
	 * @brief Loads a file, replacing whatever was open
	 * @param uid                    Asset uid
	 * @param virtualPath            Project-virtual path the editor stays bound to
	 * @param definition             Asset type
	 * @param contentSourceRealPath  Read content from this file instead (autosave recovery); the editor starts dirty
	 */
	void OpenFile(string uid, string virtualPath, BaseAsset definition, string? contentSourceRealPath = null);
}
