/**
 * @file ReflectedAsset.cs
 * @author Xein
 * @date 08 Dec 2026
 * @brief Asset type declared by the engine's reflection, optionally merged with an editor-side definition
 * @ingroup editor_assets
 */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using editor.Engine;
using Lucide.Avalonia;

namespace editor.Assets.Types;

/**
 * @brief An asset type from the engine's reflection (a C++ asset loader), merged with an editor-side definition of the same name
 *
 * Values the engine sets win; the definition (a built-in BaseAsset or a
 * extension's) fills the gaps and supplies behavior the engine doesn't have:
 * its own create, thumbnails and editor. Booleans are ORed.
 *
 * @ingroup editor_assets
 */
public sealed class ReflectedAsset : BaseAsset {
	private readonly AssetInfo m_info;
	private readonly BaseAsset? m_builtin;

	/**
	 * @brief Wraps a reflected type
	 * @param info     Engine reflection
	 * @param builtin  Editor definition of the same name, or null
	 */
	public ReflectedAsset(AssetInfo info, BaseAsset? builtin) {
		m_info = info;
		m_builtin = builtin;
	}

	public AssetInfo Info => m_info;

	public override string Type => m_info.Type;
	public override string Extension => m_info.Extensions is { Length: > 0 } e ? e[0] : m_builtin?.Extension ?? "";

	public override IReadOnlyList<string> ExtraExtensions =>
		m_info.Extensions is { Length: > 1 } e ? e.Skip(1).ToList() : m_builtin?.ExtraExtensions ?? [];

	public override string DisplayName => string.IsNullOrEmpty(m_info.DisplayName) ? m_info.Name : m_info.DisplayName;
	public override string ChipText => !string.IsNullOrEmpty(m_info.Chip) ? m_info.Chip : m_builtin?.ChipText ?? m_info.Type.ToUpperInvariant();
	public override string ChipColor => string.IsNullOrEmpty(m_info.Color) ? m_builtin?.ChipColor ?? "TextMuted" : m_info.Color;

	public override LucideIconKind Icon =>
		!string.IsNullOrEmpty(m_info.Icon) && Enum.TryParse<LucideIconKind>(m_info.Icon.Replace("-", ""), true, out var kind)
			? kind
			: m_builtin?.Icon ?? LucideIconKind.File;

	public override bool CanBeCreated => m_info.Creatable || (m_builtin?.CanBeCreated ?? false);
	public override string Category => string.IsNullOrEmpty(m_info.Category) ? m_builtin?.Category ?? "Other" : m_info.Category;
	public override bool HasThumbnail => m_info.HasThumbnail || (m_builtin?.HasThumbnail ?? false);
	public override bool CanBeEdited => m_info.Editable || (m_builtin?.CanBeEdited ?? false);

	public override string EditorTool => m_builtin is { EditorTool.Length: > 0 } b ? b.EditorTool : ReflectedEditor();

	public override string SchemaPath => string.IsNullOrEmpty(m_info.Schema) ? m_builtin?.SchemaPath ?? "" : m_info.Schema;

	public override IReadOnlyList<string> CppTypeNames => m_builtin?.CppTypeNames ?? [m_info.Name];

	/**
	 * @brief The definition's thumbnail when it has one, else the engine render
	 * @param realPath  File
	 * @param uid       Asset UID
	 */
	public override void GenerateThumbnail(string realPath, string uid) {
		if (m_builtin is { HasThumbnail: true }) m_builtin.GenerateThumbnail(realPath, uid);
		else base.GenerateThumbnail(realPath, uid);
	}

	/**
	 * @brief The definition's create when it's creatable, else the engine's
	 * @param path  Real path
	 * @return Completes when written
	 */
	public override Task CreateAsync(string path) => m_builtin is { CanBeCreated: true } ? m_builtin.CreateAsync(path) : base.CreateAsync(path);

	/**
	 * @brief Editor tool name from the reflected `editor` value
	 *
	 * Only TOML-loaded types get an editor unless the C++ side set the Editor
	 * attribute explicitly. "generic" and "schema" map to GenericEditor;
	 * names ending in "Editor" pass through; anything else is turned into
	 * PascalCase plus "Editor" (`voxel_palette` gives `VoxelPaletteEditor`).
	 *
	 * @return Tool name, or "" for none
	 */
	private string ReflectedEditor() {
		var explicitEditor = m_info.Attributes.ValueKind == JsonValueKind.Object && m_info.Attributes.TryGetProperty("Editor", out _);
		var name = m_info.Editor;
		if (string.IsNullOrEmpty(name)) return "";
		if (!explicitEditor && m_info.Loader is not ("schema_toml" or "toml")) return "";
		if (name is "generic" or "schema" && !explicitEditor) return "GenericEditor";
		if (name == "generic") return "GenericEditor";
		if (name.EndsWith("Editor", StringComparison.Ordinal)) return name;
		var parts = name.Split(['_', '-', ' '], StringSplitOptions.RemoveEmptyEntries);
		return string.Concat(parts.Select(p => char.ToUpperInvariant(p[0]) + p[1..])) + "Editor";
	}
}
