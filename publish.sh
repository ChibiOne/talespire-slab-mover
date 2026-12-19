#!/bin/sh
# Upload the package package.py built to Thunderstore, under the Gamemastery team.
# The token is read from ~/.config/thunderstore/token (a team service account token) and never printed.
set -e
cd "$(dirname "$0")"
version=$(python3 -c 'import json; print(json.load(open("package/manifest.json"))["version_number"])')
zip="dist/Gamemastery-SlabMover-$version.zip"
[ -f "$zip" ] || { echo "no $zip: run python3 package.py first"; exit 1; }
TCLI_AUTH_TOKEN=$(cat "$HOME/.config/thunderstore/token") exec "${TCLI:-tcli}" publish --file "$zip"
