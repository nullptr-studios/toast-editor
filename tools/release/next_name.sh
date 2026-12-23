#!/usr/bin/env bash
# Prints the name of the next release: the first animal that isn't taken yet
#
#     git ls-remote --tags --refs origin | sed 's|.*refs/tags/||' | tools/release/next_name.sh
#
# Reads the taken names from stdin, one per line. Once every animal is taken the
# list starts over with a suffix: axolotl-2, badger-2...
set -euo pipefail

animals="$(dirname "${BASH_SOURCE[0]}")/animals.txt"
taken="$(tr -d '\r')"

lap=1
while true; do
	while IFS= read -r animal || [[ -n "${animal}" ]]; do
		animal="${animal%$'\r'}"
		[[ -z "${animal}" ]] && continue
		name="${animal}"
		if ((lap > 1)); then name="${animal}-${lap}"; fi
		if ! grep -qxF -- "${name}" <<< "${taken}"; then
			echo "${name}"
			exit 0
		fi
	done < "${animals}"
	lap=$((lap + 1))
done
