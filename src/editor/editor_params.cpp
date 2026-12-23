/**
 * @file editor_params.cpp
 *
 * @ingroup api_editor_native
 */

#include "editor_params.hpp"

namespace toast {

auto editorParams() -> EditorParams& {
	static EditorParams instance;
	return instance;
}

}
