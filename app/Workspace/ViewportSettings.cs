/**
 * @file ViewportSettings.cs
 * @author Xein
 * @date 16 Sep 2026
 * @brief Per-file editor camera settings, stored as TOML in the project cache
 * @ingroup editor_workspace
 */

using System;
using System.IO;
using editor.Assets;
using Tomlyn;
using Tomlyn.Serialization;

namespace editor.Workspace;

/**
 * @brief Editor camera settings of one node file
 * @param Mode      Free or orbit
 * @param Speed     Fly speed preset
 * @param Minecraft  Horizontal-only WASD movement
 * @param Projection Perspective or orthographic
 * @param Fov        Vertical field of view in degrees
 * @param OrthoSize  Meters visible vertically in orthographic mode
 * @param Near       Near clip distance in meters
 * @param Far        Far clip distance in meters
 * @ingroup editor_workspace
 */
internal readonly record struct ViewportSettings(
	CameraMode Mode,
	double Speed,
	bool Minecraft = false,
	CameraProjection Projection = CameraProjection.Perspective,
	double Fov = ViewportSettingsStore.DefaultFov,
	double OrthoSize = ViewportSettingsStore.DefaultOrthoSize,
	double Near = ViewportSettingsStore.DefaultNear,
	double Far = ViewportSettingsStore.DefaultFar);

/**
 * @brief Reads and writes `cache://tools/viewport/<key>.toml`
 *
 * The file looks like this:
 * @code{.toml}
 * mode = "orbit"   # or "free"
 * speed = 5.0
 * minecraft = false
 * projection = "perspective"   # or "orthographic"
 * fov = 70.0
 * ortho_size = 10.0
 * near = 0.01
 * far = 5000.0
 * @endcode
 * Unknown modes, non-positive speeds and unreadable files fall back to the defaults. Files from
 * before the projection settings existed load the defaults for the missing fields.
 * @mainthread
 * @ingroup editor_workspace
 */
internal static class ViewportSettingsStore {
	private const double DefaultSpeed = 5.0;
	internal const double DefaultFov = 70.0;
	internal const double DefaultOrthoSize = 10.0;
	internal const double DefaultNear = 0.01;
	internal const double DefaultFar = 5000.0;

	/**
	 * @brief Loads settings for a file
	 * @param key          Asset uid of the `.tnode`, or the root node uid for unsaved tabs
	 * @param defaultOrbit Mode to use when nothing is stored (true for Node3D roots)
	 * @return Stored or default settings
	 */
	public static ViewportSettings Load(string key, bool defaultOrbit) {
		var fallback = new ViewportSettings(defaultOrbit ? CameraMode.Orbit : CameraMode.Free, DefaultSpeed);
		var path = PathFor(key);
		try {
			if (!File.Exists(path)) return fallback;
			var dto = TomlSerializer.Deserialize<ViewportSettingsDto>(File.ReadAllText(path));
			if (dto is null) return fallback;
			var speed = double.IsFinite(dto.Speed) && dto.Speed > 0 ? dto.Speed : DefaultSpeed;
			var mode = dto.Mode.ToLowerInvariant() switch {
				"orbit" => CameraMode.Orbit,
				"free" => CameraMode.Free,
				_ => fallback.Mode
			};
			var projection = dto.Projection.ToLowerInvariant() == "orthographic"
				? CameraProjection.Orthographic
				: CameraProjection.Perspective;
			// clamped to editor.camera.min_fov / max_fov by WorkspaceViewModel.SetRootNode()
			var fov = double.IsFinite(dto.Fov) && dto.Fov > 0 ? dto.Fov : DefaultFov;
			var ortho = double.IsFinite(dto.OrthoSize) && dto.OrthoSize > 0 ? dto.OrthoSize : DefaultOrthoSize;
			var near = double.IsFinite(dto.Near) && dto.Near > 0 ? dto.Near : DefaultNear;
			var far = double.IsFinite(dto.Far) && dto.Far > near ? dto.Far : Math.Max(DefaultFar, near + 0.01);
			return new ViewportSettings(mode, speed, dto.Minecraft, projection, fov, ortho, near, far);
		} catch {
			return fallback;
		}
	}

	/**
	 * @brief Writes settings through a `.tmp` file and a rename; cleans up the temp file on failure
	 * @param key      Same key as Load()
	 * @param settings Settings to store
	 */
	public static void Save(string key, ViewportSettings settings) {
		var path = PathFor(key);
		var temp = path + ".tmp";
		try {
			Directory.CreateDirectory(Path.GetDirectoryName(path)!);
			var dto = new ViewportSettingsDto {
				Mode = settings.Mode == CameraMode.Orbit ? "orbit" : "free",
				Speed = settings.Speed,
				Minecraft = settings.Minecraft,
				Projection = settings.Projection == CameraProjection.Orthographic ? "orthographic" : "perspective",
				Fov = settings.Fov,
				OrthoSize = settings.OrthoSize,
				Near = settings.Near,
				Far = settings.Far
			};
			File.WriteAllText(temp, TomlSerializer.Serialize(dto));
			File.Move(temp, path, true);
		} catch {
			try {
				if (File.Exists(temp)) File.Delete(temp);
			} catch {
				// best-effort cache cleanup
			}
		}
	}

	/**
	 * @brief Returns the absolute TOML path for a key
	 * @param key Settings key
	 * @return Path under the project cache
	 */
	private static string PathFor(string key) {
		return ProjectContext.Resolve($"cache://tools/viewport/{key}.toml");
	}

	private sealed class ViewportSettingsDto {
		[TomlPropertyName("mode")] public string Mode { get; set; } = "free";
		[TomlPropertyName("speed")] public double Speed { get; set; } = DefaultSpeed;
		[TomlPropertyName("minecraft")] public bool Minecraft { get; set; }
		[TomlPropertyName("projection")] public string Projection { get; set; } = "perspective";
		[TomlPropertyName("fov")] public double Fov { get; set; } = DefaultFov;
		[TomlPropertyName("ortho_size")] public double OrthoSize { get; set; } = DefaultOrthoSize;
		[TomlPropertyName("near")] public double Near { get; set; } = DefaultNear;
		[TomlPropertyName("far")] public double Far { get; set; } = DefaultFar;
	}
}
