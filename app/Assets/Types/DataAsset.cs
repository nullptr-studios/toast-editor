/**
 * @file DataAsset.cs
 * @author Xein
 * @date 27 Jun 2026
 * @brief Built-in type for free-form TOML data files
 * @ingroup editor_assets
 */

using System.IO;
using System.Threading.Tasks;
using Lucide.Avalonia;

namespace editor.Assets.Types;

/**
 * @brief `data`: plain `.toml` files, edited in the generic editor without a schema; chip "DATA", cyan, category Data
 * @ingroup editor_assets
 */
public sealed class DataAsset : BaseAsset {
	public override string Type => "data";
	public override string Extension => ".toml";
	public override string DisplayName => "Data";
	public override string ChipText => "DATA";
	public override string ChipColor => "Cyan";
	public override LucideIconKind Icon => LucideIconKind.Database;
	public override bool CanBeCreated => true;
	public override string Category => "Data";
	public override bool HasThumbnail => false;
	public override bool CanBeEdited => true;
	public override string EditorTool => "GenericEditor";
	public override string SchemaPath => "";

	/**
	 * @brief Writes a file holding only the comment `# Toast Engine Data`
	 * @param path  Real path
	 * @return Completed task
	 */
	public override Task CreateAsync(string path) {
		File.WriteAllText(path, "# Toast Engine Data\n");
		return Task.CompletedTask;
	}
}
