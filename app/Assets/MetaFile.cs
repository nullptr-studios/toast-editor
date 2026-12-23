/**
 * @file MetaFile.cs
 * @author Xein
 * @date 06 Jun 2026
 * @brief Reading and writing the `.meta` sidecar file every asset has.
 * @ingroup editor_assets
 */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Tomlyn;
using Tomlyn.Model;
using Tomlyn.Serialization;

namespace editor.Assets;

/**
 * @brief Contents of a `.meta` file: identity, type, source and tags of the asset next to it
 *
 * On disk it's TOML with snake_case keys:
 *
 * @code{.toml}
 * uid = "q8Zr0bN4xTk"
 * type = "texture"
 * source = "artwork://rocks/rock_albedo.png"
 * created_at = "2026-06-06T10:12:00.0000000Z"
 * modified_at = "2026-06-06T10:12:00.0000000Z"
 * tags = ["environment"]
 * import_type = "texture"
 * import_settings = "{...}"
 * @endcode
 *
 * @ingroup editor_assets
 */
public record MetaHeader {
	public required string Uid { get; init; }
	public required string Type { get; init; }
	public string? Source { get; init; }
	public string CreatedAt { get; init; } = DateTime.UtcNow.ToString("o");
	public string ModifiedAt { get; set; } = DateTime.UtcNow.ToString("o");
	public IReadOnlyList<string>? Tags { get; init; }

	public string? ImportType { get; init; }
	public string? ImportSettings { get; init; }
}

/**
 * @brief Static helpers for `.meta` files, every reader swallows parse errors and returns null or false
 * @ingroup editor_assets
 * @threadsafe
 */
public static class MetaFile {
	private static readonly AsyncLocal<List<(string Uid, string Path)>?> s_capture = new();

	/**
	 * @brief Records every Write() in the current async flow into @p writes until disposed
	 *
	 * @code
	 * var written = new List<(string Uid, string Path)>();
	 * using (MetaFile.Capture(written)) await importer.Import(realSource, context, log);
	 * @endcode
	 *
	 * @param writes  Receives (uid, asset path) pairs
	 * @return Scope that stops the capture
	 */
	public static IDisposable Capture(List<(string Uid, string Path)> writes) {
		s_capture.Value = writes;
		return new CaptureScope();
	}

	private sealed class CaptureScope : IDisposable {
		public void Dispose() {
			s_capture.Value = null;
		}
	}

	/**
	 * @brief Writes `<asset>.meta`, keeping existing tags when the header has none
	 * @param outputAssetRealPath  Asset file (without `.meta`)
	 * @param header               Contents
	 */
	public static void Write(string outputAssetRealPath, MetaHeader header) {
		s_capture.Value?.Add((header.Uid, outputAssetRealPath));

		var tags = header.Tags ?? ReadHeader(outputAssetRealPath)?.Tags;
		var dto = new MetaFileDto {
			Uid = header.Uid,
			Type = header.Type,
			Source = header.Source,
			CreatedAt = header.CreatedAt,
			ModifiedAt = header.ModifiedAt,
			Tags = tags is { Count: > 0 } ? tags.ToList() : null,
			ImportType = header.ImportType,
			ImportSettings = header.ImportSettings
		};

		File.WriteAllText(outputAssetRealPath + ".meta", TomlSerializer.Serialize(dto));
	}

	/**
	 * @brief Reads a meta file
	 * @param path  Asset path or its `.meta` path
	 * @return Header, or null when missing or unreadable
	 */
	public static MetaHeader? ReadHeader(string path) {
		var metaPath = path.EndsWith(".meta") ? path : path + ".meta";
		if (!File.Exists(metaPath)) return null;
		try {
			var dto = TomlSerializer.Deserialize<MetaFileDto>(File.ReadAllText(metaPath))!;
			return new MetaHeader {
				Uid = dto.Uid,
				Type = dto.Type,
				Source = dto.Source,
				CreatedAt = dto.CreatedAt,
				ModifiedAt = dto.ModifiedAt,
				Tags = dto.Tags,
				ImportType = dto.ImportType,
				ImportSettings = dto.ImportSettings
			};
		} catch {
			return null;
		}
	}

	/**
	 * @brief Replaces the tags, editing the TOML as a table so unknown keys survive
	 * @param path    Asset path or its `.meta` path
	 * @param tagIds  New tag ids; empty removes the key
	 * @return False when the meta is missing or unreadable
	 */
	public static bool SetTags(string path, IReadOnlyCollection<string> tagIds) {
		var metaPath = path.EndsWith(".meta") ? path : path + ".meta";
		if (!File.Exists(metaPath)) return false;
		try {
			var table = TomlSerializer.Deserialize<TomlTable>(File.ReadAllText(metaPath))!;
			if (tagIds.Count == 0) {
				table.Remove("tags");
			} else {
				var array = new TomlArray();
				foreach (var id in tagIds) array.Add(id);
				table["tags"] = array;
			}

			File.WriteAllText(metaPath, TomlSerializer.Serialize(table));
			return true;
		} catch {
			return false;
		}
	}

	/**
	 * @brief Points the asset at a different artwork source and bumps modified_at, keys this class doesn't know are dropped
	 * @param path       Asset path or its `.meta` path
	 * @param newSource  New source virtual path, or null
	 * @return False when the meta is missing or unreadable
	 */
	public static bool UpdateSource(string path, string? newSource) {
		var metaPath = path.EndsWith(".meta") ? path : path + ".meta";
		if (!File.Exists(metaPath)) return false;
		try {
			var dto = TomlSerializer.Deserialize<MetaFileDto>(File.ReadAllText(metaPath))!;
			dto.Source = newSource;
			dto.ModifiedAt = DateTime.UtcNow.ToString("o");
			File.WriteAllText(metaPath, TomlSerializer.Serialize(dto));
			return true;
		} catch {
			return false;
		}
	}

	/**
	 * @brief After a reimport wrote a fresh meta, puts back the old UID, creation time and tags so references keep working
	 * @param assetPath  Asset file
	 * @param previous   Header from before the reimport
	 */
	internal static void ReuseIdentity(string assetPath, MetaHeader previous) {
		var metaPath = assetPath + ".meta";
		var dto = TomlSerializer.Deserialize<MetaFileDto>(File.ReadAllText(metaPath))!;
		dto.Uid = previous.Uid;
		dto.CreatedAt = previous.CreatedAt;
		dto.Tags = previous.Tags?.ToList();
		File.WriteAllText(metaPath, TomlSerializer.Serialize(dto));
	}

	/**
	 * @brief Sets modified_at to now on an existing meta
	 * @param virtualPath  Asset virtual path
	 * @return False when missing or unreadable
	 */
	public static bool Touch(string virtualPath) {
		var metaPath = ProjectContext.Resolve(virtualPath);
		if (!metaPath.EndsWith(".meta")) metaPath += ".meta";
		if (!File.Exists(metaPath)) return false;
		try {
			var dto = TomlSerializer.Deserialize<MetaFileDto>(File.ReadAllText(metaPath))!;
			dto.ModifiedAt = DateTime.UtcNow.ToString("o");
			File.WriteAllText(metaPath, TomlSerializer.Serialize(dto));
			return true;
		} catch {
			return false;
		}
	}

	/**
	 * @brief Every `.meta` below a folder, lazily
	 * @param directory  Root folder
	 * @return Paths
	 */
	public static IEnumerable<string> FindAll(string directory) {
		return Directory.EnumerateFiles(directory, "*.meta", SearchOption.AllDirectories);
	}
}

/**
 * @brief TOML shape of a `.meta` file, see MetaHeader
 * @ingroup editor_assets
 */
file sealed class MetaFileDto {
	[TomlPropertyName("uid")] public string Uid { get; set; } = "";
	[TomlPropertyName("type")] public string Type { get; set; } = "";
	[TomlPropertyName("source")] public string? Source { get; set; }
	[TomlPropertyName("created_at")] public string CreatedAt { get; set; } = "";
	[TomlPropertyName("modified_at")] public string ModifiedAt { get; set; } = "";
	[TomlPropertyName("tags")] public List<string>? Tags { get; set; }

	[TomlPropertyName("import_type")] public string? ImportType { get; set; }
	[TomlPropertyName("import_settings")] public string? ImportSettings { get; set; }
}
