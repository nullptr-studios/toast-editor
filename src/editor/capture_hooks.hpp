/**
 * @file capture_hooks.hpp
 * @author Xein
 * @date 25 Dec 2026
 * @api EDITOR_API
 *
 * @brief Keeps an extension's previewed values out of saves and undo
 *
 * It's a service of its own rather than part of IWorkspaceHost so an
 * extension can tell whether the editor it runs in has it. An editor from
 * before it existed gives null, and calling a function the host doesn't have
 * would crash.
 *
 * @ingroup api_editor_sdk
 * @see @ref editor_extensions_cpp
 */

#pragma once

#include "workspace_host.hpp"

#include <functional>
#include <string_view>
#include <toast/types.hpp>

namespace editor {

/// Which side of a scene capture a CaptureHook is called on
enum class CapturePhase : u8 {
	before,    ///< The tree is about to be read
	after,     ///< The tree has been read
};

/**
 * @brief Runs around everything that reads a workspace's live tree to keep it
 *
 * Saving, autosaving, undo steps, starting Play, copying, duplicating,
 * promoting and prefab reloads all read node fields as they are at that
 * moment. An extension that previews values by writing into those fields puts
 * the real ones back on CapturePhase::before and its own again on
 * CapturePhase::after, so the preview never ends up in a file or an undo step.
 *
 * Calls come in pairs and never nest for one workspace: when a save closes an
 * undo step, the hook still sees a single pair. Set fields only; don't add or
 * remove nodes, record history or throw.
 */
using CaptureHook = std::function<void(IWorkspace&, CapturePhase)>;

/**
 * @brief The editor's service for capture hooks
 *
 * It comes and goes together with IWorkspaceHost, and registrations are gone
 * when IWorkspaceHost::instance() changes. Don't preview by writing into saved
 * fields when it's null.
 *
 * @ingroup api_editor_sdk
 */
class ICaptureHooks {
public:
	static constexpr std::string_view service_name = "editor.capture_hooks";

	/**
	 * @brief Adds a hook that runs right before and after the editor reads a workspace's tree
	 * @param hook  Called on the tick thread; see CaptureHook
	 * @return Id for unregisterCaptureHook()
	 * @threadsafe
	 */
	virtual auto registerCaptureHook(CaptureHook hook) -> u64 = 0;

	/**
	 * @brief Removes a hook
	 * @param id  Id from registerCaptureHook(), unknown ids are ignored
	 * @threadsafe
	 */
	virtual void unregisterCaptureHook(u64 id) = 0;

protected:
	~ICaptureHooks() = default;
};

}
