#!/bin/sh
# Installs Toast Editor for the current user, no root needed
set -eu

src="$(cd "$(dirname "$0")" && pwd)"
dest="${XDG_DATA_HOME:-$HOME/.local/share}/nullptr-studios/toast-editor"

if [ "$src" != "$dest" ]; then
	# copy first and swap after, a failed copy leaves the current install alone
	rm -rf "$dest.new" "$dest.old"
	mkdir -p "$(dirname "$dest")"
	cp -r "$src" "$dest.new"
	if [ -d "$dest" ]; then mv "$dest" "$dest.old"; fi
	mv "$dest.new" "$dest"
	rm -rf "$dest.old"
fi

chmod +x "$dest/editor/editor"
"$dest/editor/editor" --register

echo "Toast Editor installed to $dest"
