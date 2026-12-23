/**
 * @file ScriptAsset.cs
 * @author Xein
 * @date 27 Jun 2026
 * @brief Built-in type for Lua scripts
 * @ingroup editor_assets
 */

using System.IO;
using System.Threading.Tasks;
using Lucide.Avalonia;

namespace editor.Assets.Types;

/**
 * @brief `script`: a `.lua` file
 * @ingroup editor_assets
 * @see @ref scripting_overview
 */
public sealed class ScriptAsset : BaseAsset {
	public override string Type => "script";
	public override string Extension => ".lua";
	public override string DisplayName => "Script";
	public override string ChipText => "LUA";
	public override string ChipColor => "Magenta";
	public override LucideIconKind Icon => LucideIconKind.CodeXml;
	public override bool CanBeCreated => true;
	public override string Category => "Logic";
	public override bool HasThumbnail => false;
	public override bool CanBeEdited => true;
	public override string EditorTool => "LuaEditor";
	public override string SchemaPath => "";

	/**
	 * @brief Writes an empty module (`local M = {}` and `return M`)
	 * @param path  Real path
	 * @return Completed task
	 */
	public override Task CreateAsync(string path) {
		File.WriteAllText(path, "-- Toast Engine Script\nlocal M = {}\n\nreturn M\n");
		return Task.CompletedTask;
	}
}
