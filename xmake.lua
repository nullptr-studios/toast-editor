--[[
 * @file xmake.lua
 * @author Xein
 * @date 12 Dec 2026
 * @brief C++ editor extension and the Avalonia app
 *
 * The SDK comes from TOAST_SDK. When that's unset, the first engine build found
 * in ../toast-engine/build (debug, then releasedbg, then release) is used, so
 * a fresh checkout next to the engine builds without any setup.
]]

set_project("toast-editor")
set_xmakever("3.0.0")
add_rules("mode.debug", "mode.releasedbg", "mode.release")

local sdk = os.getenv("TOAST_SDK")
if not sdk or #sdk == 0 then
	-- some checkouts of the engine are in a folder called engine-plugins
	for _, checkout in ipairs({ "toast-engine", "engine-plugins" }) do
		for _, mode in ipairs({ "debug", "releasedbg", "release" }) do
			local candidate = path.join(os.scriptdir(), "..", checkout, "build", os.host(), os.arch(), mode)
			if not sdk and os.isfile(path.join(candidate, "xmake", "xmake.lua")) then
				sdk = candidate
			end
		end
	end
end

if not sdk or #sdk == 0 then
    print("error: Open Toast Editor and select an SDK or pass --toast_sdk")
end

-- the rules read the SDK from TOAST_SDK or --toast_sdk
set_config("toast_sdk", sdk)
includes(path.join(sdk, "xmake"))

add_requires("protobuf-cpp", { configs = { cxxflags = (is_plat("windows") and "/D" or "-D") .. "TOAST_PROTOBUF_CXX20" } })
add_requireconfs("protobuf-cpp.abseil", { configs = { cxx_standard = "20" } })

target("editor", function()
	add_rules("toast.extension", "protobuf.cpp")
	add_files("src/**.cpp")
	add_files("protos/workspace_events.proto", { proto_public = true })
	add_packages("protobuf-cpp")
	set_policy("build.fence", true) -- editor_app waits until the headers are copied
	-- the header-only contracts renderer and voxel extensions build against (camera_view, viewport,
	-- workspace_events, workspace_host) carry an `@api EDITOR_API` line, so toast.public_headers mirrors
	-- them into include/ with the exported ones
	-- The SDK copy below takes that mirror as a whole: the folder is emptied first, so a header that\
	-- stops being public doesn't linger there
	after_build(function(target)
		import("core.project.config")
		local sdk = path.join(os.projectdir(), "build", config.get("plat") or os.host(), config.get("arch") or os.arch(), config.get("mode") or "releasedbg", "sdk", "editor", "include", "editor")
		os.tryrm(sdk)
		os.mkdir(sdk)
		os.cp(path.join(os.projectdir(), "include", "editor", "*"), sdk)
	end)
end)

-- editor_app runs `dotnet publish` on app/editor.csproj
-- The xmake mode maps to a .NET configuration, and the platform/arch to a runtime id
-- The app lands in the same build folder as the editor extension
target("editor_app", function()
	set_kind("phony")
	set_default(false)
	-- the extension's build copies the editor SDK's headers next to the app
	-- they have to be there before the app first starts or extensions build against the headers of another installed editor
	add_deps("editor")
	on_build(function(target)
		import("core.project.config")
		local configurations = { debug = "Debug", releasedbg = "RelWithDebInfo", release = "Release" }
		local rids = { windows = "win", linux = "linux", macosx = "osx" }
		local archs = { x64 = "x64", x86_64 = "x64", arm64 = "arm64" }
		local plat = config.get("plat") or os.host()
		local arch = config.get("arch") or os.arch()
		local mode = config.get("mode") or "releasedbg"
		local moddir = path.join(os.projectdir(), "build", plat, arch, mode)
		local outdir = moddir
		os.execv("dotnet", {
			"publish", path.join(os.projectdir(), "app", "editor.csproj"),
			"-c", configurations[mode] or "Release",
			"-r", (rids[plat] or plat) .. "-" .. (archs[arch] or arch),
			"--self-contained", "false",
			"-p:PublishSingleFile=true",
			"-p:OutputPath=" .. path.join(moddir, "editor_app_obj") .. "/",
			"-o", outdir,
			"-nologo", "-v:m",
		})
		cprint("${green}editor_app${clear} -> %s", outdir)
	end)
end)
