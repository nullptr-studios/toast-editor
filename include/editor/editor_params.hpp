/**
 * @file editor_params.hpp
 * @author Xein
 * @date 24 Nov 2026
 *
 * @brief The editor's user settings (the `editor.*` group in Preferences)
 *
 * @ingroup api_editor_native
 */

#pragma once
#include <algorithm>
#include <array>
#include <string>
#include <string_view>
#include <toast/export.hpp>
#include <toast/settings/group.hpp>
#include <vector>

namespace toast {

/// Choice lists for the enum-like settings; the stored value is the index
namespace editor_options {
inline constexpr std::array<std::string_view, 3> asset_card_size {"Small", "Medium", "Large"};    ///< Asset browser card sizes
inline constexpr std::array<std::string_view, 3> asset_sort_by {"Name", "Type", "Modified"};      ///< Asset browser sort keys
inline constexpr std::array<std::string_view, 2> asset_search_scope {
  "Everywhere", "CurrentFolder"
};    ///< Asset browser search scopes
}

/**
 * @brief Every setting in the `editor` group, registered with the engine's settings registry
 *
 * Each member is declared with `param(&member, "key", default, meta)`, which
 * registers it as `editor.` plus the key and returns the default. The engine
 * saves them per user and the C# Preferences window edits them. All are
 * `Kind::user`, so they show up in Preferences rather than in project
 * settings.
 *
 * C++ reads the camera, gizmo and snapping ones. The autosave, git, logs and
 * asset browser ones live here so they're saved with the rest, but only
 * the C# app reads them.
 *
 * Get the one instance with editorParams().
 *
 * @ingroup api_editor_native
 */
struct EditorParams : params::Group<"editor"> {
	using Kind = params::Kind;    ///< Shorthand for the meta `kind` field

	/// `camera.default_speed`: editor camera speed a new viewport starts at, 5 m/s
	float camera_default_speed = param(
	    &camera_default_speed, "camera.default_speed", 5.0F,
	    {.name = "Start speed",
			 .min = 0.1F,
			 .max = 500.0F,
			 .unit = "m/s",
			 .kind = Kind::user,
			 .description = "Fly speed a new viewport starts at"}
	);
	/// `camera.min_speed`: lower clamp for the camera speed, 0.5 m/s
	float camera_min_speed = param(
	    &camera_min_speed, "camera.min_speed", 0.5F,
	    {.name = "Slowest speed",
			 .min = 0.01F,
			 .max = 100.0F,
			 .unit = "m/s",
			 .kind = Kind::user,
			 .description = "The slowest the scroll wheel goes"}
	);
	/// `camera.max_speed`: upper clamp for the camera speed, 50 m/s
	float camera_max_speed = param(
	    &camera_max_speed, "camera.max_speed", 50.0F,
	    {.name = "Fastest speed",
			 .min = 1.0F,
			 .max = 5000.0F,
			 .unit = "m/s",
			 .kind = Kind::user,
			 .description = "The fastest the scroll wheel goes"}
	);
	/// `camera.boost`: speed multiplier while Shift is held, 3x
	float camera_boost = param(
	    &camera_boost, "camera.boost", 3.0F,
	    {.name = "Boost",
			 .min = 1.0F,
			 .max = 50.0F,
			 .kind = Kind::user,
			 .description = "Speed multiplier while the boost key is held"}
	);
	/// `camera.look_sensitivity`: radians turned per pixel of mouse, 0.0025
	float camera_look_sensitivity = param(
	    &camera_look_sensitivity, "camera.look_sensitivity", 0.0025F,
	    {.name = "Look sensitivity",
			 .min = 0.0002F,
			 .max = 0.05F,
			 .kind = Kind::user,
			 .description = "Radians turned per pixel of mouse"}
	);
	/// `camera.zoom_sensitivity`: zoom per pinch or wheel unit, 0.01; in orbit mode it's the exponent of the radius change
	float camera_zoom_sensitivity = param(
	    &camera_zoom_sensitivity, "camera.zoom_sensitivity", 0.01F,
	    {.name = "Zoom sensitivity", .min = 0.001F, .max = 0.5F, .kind = Kind::user}
	);
	/// `camera.pan_sensitivity`: trackpad pan per unit, scaled by camera speed, 0.01
	float camera_pan_sensitivity = param(
	    &camera_pan_sensitivity, "camera.pan_sensitivity", 0.01F,
	    {.name = "Pan sensitivity", .min = 0.001F, .max = 0.5F, .kind = Kind::user}
	);
	/// `camera.default_fov`: vertical field of view a new viewport starts at, 70 degrees
	float camera_default_fov = param(
	    &camera_default_fov, "camera.default_fov", 70.0F,
	    {.name = "Start FOV",
			 .min = 30.0F,
			 .max = 110.0F,
			 .unit = "deg",
			 .kind = Kind::user,
			 .description = "Vertical field of view a new viewport starts at"}
	);
	/// `camera.min_fov`: lower clamp for the vertical field of view, 30 degrees
	float camera_min_fov = param(
	    &camera_min_fov, "camera.min_fov", 30.0F,
	    {.name = "Narrowest FOV", .min = 1.0F, .max = 90.0F, .unit = "deg", .kind = Kind::user}
	);
	/// `camera.max_fov`: upper clamp for the vertical field of view, 110 degrees
	float camera_max_fov = param(
	    &camera_max_fov, "camera.max_fov", 110.0F,
	    {.name = "Widest FOV", .min = 30.0F, .max = 170.0F, .unit = "deg", .kind = Kind::user}
	);
	/// `camera.default_near`: near clip distance a new viewport starts at, 0.01 m
	float camera_default_near = param(
	    &camera_default_near, "camera.default_near", 0.01F,
	    {.name = "Start near plane", .min = 0.001F, .max = 100.0F, .unit = "m", .kind = Kind::user}
	);
	/// `camera.default_far`: far clip distance a new viewport starts at, 5000 m
	float camera_default_far = param(
	    &camera_default_far, "camera.default_far", 5000.0F,
	    {.name = "Start far plane", .min = 1.0F, .max = 100000.0F, .unit = "m", .kind = Kind::user}
	);
	/// `camera.default_ortho_height`: meters visible vertically in a new orthographic viewport, 10 m
	float camera_default_ortho_height = param(
	    &camera_default_ortho_height, "camera.default_ortho_height", 10.0F,
	    {.name = "Start ortho height", .min = 0.01F, .max = 10000.0F, .unit = "m", .kind = Kind::user}
	);
	/// `camera.orbit_min_radius`: closest the orbit camera gets to the origin, 0.1 m
	float camera_orbit_min_radius = param(
	    &camera_orbit_min_radius, "camera.orbit_min_radius", 0.1F,
	    {.name = "Closest orbit",
			 .min = 0.01F,
			 .max = 10.0F,
			 .unit = "m",
			 .kind = Kind::user,
			 .description = "Closest an orbiting camera gets to its target"}
	);
	/// `gizmo.precision_factor`: how fast a gizmo drag follows the cursor while Shift is held, 0.1
	float gizmo_precision_factor = param(
	    &gizmo_precision_factor, "gizmo.precision_factor", 0.1F,
	    {.name = "Precision drag speed",
			 .min = 0.01F,
			 .max = 1.0F,
			 .kind = Kind::user,
			 .description = "How fast a gizmo drag follows the cursor while Shift is held"}
	);
	/// `gizmo.size_px`: pixels one gizmo unit covers on screen, 100; a move arrow is 1.05 units long
	float gizmo_size_px = param(
	    &gizmo_size_px, "gizmo.size_px", 100.0F,
	    {.name = "Gizmo size",
			 .min = 40.0F,
			 .max = 400.0F,
			 .unit = "px",
			 .kind = Kind::user,
			 .description = "Roughly the length of a move arrow on screen"}
	);
	/// `gizmo.line_width_px`: width of the gizmo's shafts, rings and drag line, 2 px
	float gizmo_line_width_px = param(
	    &gizmo_line_width_px, "gizmo.line_width_px", 2.0F,
	    {.name = "Gizmo line width",
			 .min = 1.0F,
			 .max = 6.0F,
			 .unit = "px",
			 .kind = Kind::user,
			 .description = "Only the drawing; the area you can grab stays the same"}
	);
	/// `gizmo.show_labels`: show the value label (`1.0 m`, `-70.0°`, `+3.53x`) next to the gizmo while dragging, on by default
	bool gizmo_show_labels = param(
	    &gizmo_show_labels, "gizmo.show_labels", true,
	    {.name = "Drag labels", .kind = Kind::user, .description = "Show the value next to the gizmo while dragging"}
	);
	/// `autosave.enabled`: the app keeps crash-recovery copies of unsaved work, on by default
	bool autosave_enabled = param(
	    &autosave_enabled, "autosave.enabled", true,
	    {.name = "Autosave", .kind = Kind::user, .description = "Keep a copy of unsaved work to recover from a crash"}
	);
	/// `autosave.interval_seconds`: seconds between autosaves, 60
	int autosave_interval = param(
	    &autosave_interval, "autosave.interval_seconds", 60,
	    {.name = "Autosave every", .min = 10, .max = 3600, .unit = "s", .kind = Kind::user, .description = "Between autosaves"}
	);
	/// `git.fetch_seconds`: seconds between background git fetches, 300
	int git_fetch_interval = param(
	    &git_fetch_interval, "git.fetch_seconds", 300,
	    {.name = "Fetch every",
			 .min = 10,
			 .max = 7200,
			 .unit = "s",
			 .kind = Kind::user,
			 .description = "Between checks for new commits"}
	);
	/// `git.locks_seconds`: seconds between file lock refreshes, 60
	int git_locks_interval = param(
	    &git_locks_interval, "git.locks_seconds", 60,
	    {.name = "Refresh locks every",
			 .min = 10,
			 .max = 600,
			 .unit = "s",
			 .kind = Kind::user,
			 .description = "Between lock refreshes"}
	);
	/// `snapping.translate_enabled`: move snapping starts on in a new workspace
	bool snap_translate_enabled = param(
	    &snap_translate_enabled, "snapping.translate_enabled", true,
	    {.name = "Move snapping", .kind = Kind::user, .description = "On for a new viewport"}
	);
	/// `snapping.translate_step`: starting move snap, 0.1 m
	float snap_translate_step = param(
	    &snap_translate_step, "snapping.translate_step", 0.1F,
	    {.name = "Move step",
			 .min = 0.001F,
			 .max = 100.0F,
			 .unit = "m",
			 .kind = Kind::user,
			 .description = "Where a new viewport starts"}
	);
	/// `snapping.rotate_enabled`: rotate snapping starts on in a new workspace
	bool snap_rotate_enabled = param(
	    &snap_rotate_enabled, "snapping.rotate_enabled", true,
	    {.name = "Rotate snapping", .kind = Kind::user, .description = "On for a new viewport"}
	);
	/// `snapping.rotate_step`: starting rotate snap, 30 degrees
	float snap_rotate_step = param(
	    &snap_rotate_step, "snapping.rotate_step", 30.0F,
	    {.name = "Rotate step",
			 .min = 0.1F,
			 .max = 180.0F,
			 .unit = "°",
			 .kind = Kind::user,
			 .description = "Where a new viewport starts"}
	);
	/// `snapping.scale_enabled`: scale snapping starts on in a new workspace
	bool snap_scale_enabled = param(
	    &snap_scale_enabled, "snapping.scale_enabled", true,
	    {.name = "Scale snapping", .kind = Kind::user, .description = "On for a new viewport"}
	);
	/// `snapping.scale_step`: starting scale snap, 0.1
	float snap_scale_step = param(
	    &snap_scale_step, "snapping.scale_step", 0.1F,
	    {.name = "Scale step", .min = 0.001F, .max = 10.0F, .kind = Kind::user, .description = "Where a new viewport starts"}
	);
	/// `logs.max_message_length`: the log panel cuts lines past this many characters, 500
	int logs_message_length = param(
	    &logs_message_length, "logs.max_message_length", 500,
	    {.name = "Longest log line",
			 .min = 80,
			 .max = 5000,
			 .unit = "chars",
			 .kind = Kind::user,
			 .description = "Longer log lines are cut in the list"}
	);
	/// `camera.orbit_max_radius`: farthest the orbit camera gets from the origin, 5000 m
	float camera_orbit_max_radius = param(
	    &camera_orbit_max_radius, "camera.orbit_max_radius", 5000.0F,
	    {.name = "Farthest orbit", .min = 10.0F, .max = 100000.0F, .unit = "m", .kind = Kind::user}
	);

	/// `asset_browser.show_tags`: show tags on asset cards
	bool asset_show_tags = param(&asset_show_tags, "asset_browser.show_tags", true, {.name = "Show tags", .kind = Kind::user});
	/// `asset_browser.show_type_badge`: show the type badge on asset cards
	bool asset_show_type_badge =
	    param(&asset_show_type_badge, "asset_browser.show_type_badge", true, {.name = "Show type badge", .kind = Kind::user});
	/// `asset_browser.card_size`: index into editor_options::asset_card_size, Medium
	int64_t asset_card_size = param(
	    &asset_card_size, "asset_browser.card_size", 1,
	    {.name = "Card size", .kind = Kind::user, .options = editor_options::asset_card_size}
	);
	/// `asset_browser.show_core`: list the engine's core assets
	bool asset_show_core =
	    param(&asset_show_core, "asset_browser.show_core", true, {.name = "Show core assets", .kind = Kind::user});
	/// `asset_browser.show_cache`: list the `.toast/cache` folder, off by default
	bool asset_show_cache = param(&asset_show_cache, "asset_browser.show_cache", false, {.name = "Show cache", .kind = Kind::user});
	/// `asset_browser.sort_by`: index into editor_options::asset_sort_by, Name
	int64_t asset_sort_by = param(
	    &asset_sort_by, "asset_browser.sort_by", 0,
	    {.name = "Sort by", .kind = Kind::user, .options = editor_options::asset_sort_by}
	);
	/// `asset_browser.folders_first`: folders sort before files
	bool asset_folders_first =
	    param(&asset_folders_first, "asset_browser.folders_first", true, {.name = "Folders first", .kind = Kind::user});
	/// `asset_browser.search_scope`: index into editor_options::asset_search_scope, Everywhere
	int64_t asset_search_scope = param(
	    &asset_search_scope, "asset_browser.search_scope", 0,
	    {.name = "Search in", .kind = Kind::user, .options = editor_options::asset_search_scope}
	);
	/// `asset_browser.confirm_delete`: ask before deleting assets
	bool asset_confirm_delete =
	    param(&asset_confirm_delete, "asset_browser.confirm_delete", true, {.name = "Confirm delete", .kind = Kind::user});
	/// `asset_browser.hidden_patterns`: wildcard names left out of the browser, empty by default
	std::vector<std::string> asset_hidden_patterns = param(
	    &asset_hidden_patterns, "asset_browser.hidden_patterns", std::vector<std::string> {},
	    {.name = "Hidden patterns", .kind = Kind::user, .description = "Names matching these wildcards are left out of the browser"}
	);
};

/**
 * @brief Clamps without asserting when a user sets min above max
 * @param value  Value
 * @param low    Lower bound; wins if it's above `high`
 * @param high   Upper bound
 * @return The clamped value
 */
[[nodiscard]]
inline auto clampedBetween(float value, float low, float high) -> float {
	return std::clamp(value, low, std::max(low, high));
}

/**
 * @brief Returns the editor settings, created and registered on first call
 * @return The single instance
 */
[[nodiscard]]
EDITOR_API auto editorParams() -> EditorParams&;

}
