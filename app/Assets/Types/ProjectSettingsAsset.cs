/**
 * @file ProjectSettingsAsset.cs
 * @author Xein
 * @date 07 Jul 2026
 * @brief Built-in type for the project manifest (`.toast`)
 * @ingroup editor_assets
 */

using Lucide.Avalonia;

namespace editor.Assets.Types;

/**
 * @brief `project_settings`: the `.toast` manifest, edited in the generic editor against the core schema
 * @ingroup editor_assets
 * @see @ref manual_settings
 */
public sealed class ProjectSettingsAsset : BaseAsset {
	public override string Type => "project_settings";
	public override string Extension => ".toast";
	public override string DisplayName => "Project Settings";
	public override string ChipText => "SETTINGS";
	public override string ChipColor => "DeepPink";
	public override LucideIconKind Icon => LucideIconKind.Settings;
	public override bool CanBeCreated => false;
	public override string Category => "Project";
	public override bool HasThumbnail => false;
	public override bool CanBeEdited => true;
	public override string EditorTool => "GenericEditor";
	public override string SchemaPath => "core://schemas/project_settings.schema.json";
}
