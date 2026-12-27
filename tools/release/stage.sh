#!/usr/bin/env bash
# Builds the app and lays out an install folder, the input of both installers
#
#     tools/release/stage.sh <release name> <win-x64|linux-x64> <output folder>
#
# Run it on the system you package for, the native tools in Resources/ follow the
# build machine. The native extension goes in as sources because the engine
# compiles it on the user's machine, against the SDK they picked.
set -euo pipefail

if (($# != 3)); then
	echo "usage: $0 <release name> <win-x64|linux-x64> <output folder>" >&2
	exit 2
fi
name="$1"
rid="$2"
out="$3"
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"

if [[ -e "${out}" ]]; then
	echo "${out} already exists" >&2
	exit 1
fi
mkdir -p "${out}/editor"
out="$(cd "${out}" && pwd)"

dotnet publish "${root}/app/editor.csproj" -c RelWithDebInfo -r "${rid}" --self-contained false \
	-p:PublishSingleFile=true -o "${out}/editor" -nologo -v:q

# include/ isn't in git
# These are the headers the SDK's toast.public_headers rule copies there when it builds
grep -rlE --include='*.hpp' 'EDITOR_API|@api[[:space:]]+TOAST_API' "${root}/src" | while IFS= read -r header; do
	copy="${out}/include/${header#"${root}/src/"}"
	mkdir -p "$(dirname "${copy}")"
	{
		echo "// ============================================================"
		echo "// AUTO-GENERATED FILE - DO NOT MODIFY DIRECTLY"
		echo "// Changes will not persist"
		echo "// ============================================================"
		echo
		cat "${header}"
	} > "${copy}"
done

# headers for the extensions that talk to the editor
mkdir -p "${out}/editor/sdk/editor/include"
cp -r "${out}/include/editor" "${out}/editor/sdk/editor/include/"

cp -r "${root}/src" "${root}/protos" "${out}/"
cp "${root}/editor.toast" "${root}/xmake.lua" "${root}/LICENSE" "${out}/"
printf '%s' "${name}" > "${out}/version.txt"

exe="editor"
if [[ "${rid}" == win-* ]]; then exe="editor.exe"; fi
for file in "editor/${exe}" editor/Resources editor/Resources/toast_file.ico editor/sdk/editor/EditorExtension.props \
	editor/sdk/editor/include/editor/viewport.hpp editor.toast xmake.lua src/editor/editor_extension.cpp; do
	if [[ ! -e "${out}/${file}" ]]; then
		echo "the staged editor has no ${file}" >&2
		exit 1
	fi
done
if [[ "${rid}" == linux-* ]]; then
	native="${out}/editor/Resources/Native"
	chmod +x "${out}/editor/editor" "${native}/toktx"
	# git on Windows turns these links into text files, and toktx can't load those
	ln -sf libktx.so.4.4.2 "${native}/libktx.so.4"
	ln -sf libktx.so.4 "${native}/libktx.so"
fi
echo "staged ${name} (${rid}) in ${out}"
