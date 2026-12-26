#!/usr/bin/env bash
# Builds the mod and puts it in the game's LocalMods folder, ready to test.
#
#   ./build.sh                      build the version that's in the project file
#   ./build.sh 2.2.14               change the version first
#   GAME_DIR=/path/to/game ./build.sh   if the game isn't in the default Steam folder
#
# Needs the .NET 8 SDK. Works in WSL.
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")"

name="WorkingSalvagersAndMiners"
project="Source/$name.csproj"
game="${GAME_DIR:-/mnt/c/Program Files (x86)/Steam/steamapps/common/Barotrauma}"
mod="$game/LocalMods/Working Salvagers and Miners"

[ -f "$game/Barotrauma.dll" ] || { echo "Can't find Barotrauma in $game. Set GAME_DIR to the right folder." >&2; exit 1; }

if [ $# -gt 0 ]; then
  [[ "$1" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || { echo "The version should look like 2.2.14." >&2; exit 1; }
  sed -i "s|<Version>[^<]*</Version>|<Version>$1</Version>|" "$project"
fi
version="$(sed -n 's|.*<Version>\([^<]*\)</Version>.*|\1|p' "$project")"

# The game keeps DLLs locked while it's running, so every version has its own file name.
sed -i -E "s/(${name}(Server)?)_[0-9.]+\.dll/\1_$version.dll/" PluginInfo.xml
sed -i -E "s/modversion=\"[^\"]*\"/modversion=\"$version\"/" filelist.xml

out="$(mktemp -d)"
trap 'rm -rf "$out"' EXIT
build() { # output folder, extra arguments
  rm -rf Source/obj Source/bin
  dotnet build "$project" -c Release -o "$out/$1" -p:GameDir="$game" -nologo -v quiet "${@:2}"
}
echo "Building v$version..."
build client
build server -p:Server=true
rm -rf Source/obj Source/bin

mkdir -p "$mod/Source"
cp "$out/client/$name.dll" "$mod/${name}_$version.dll"
cp "$out/server/${name}Server.dll" "$mod/${name}Server_$version.dll"
rm -f "$mod"/Source/*.cs
cp Source/*.cs "$project" "$mod/Source/"
cp ./*.xml "$mod/"

# Leftovers from older versions would be uploaded to the Workshop too.
for old in "$mod/$name"*.dll; do
  case "$old" in *"_$version.dll") continue ;; esac
  rm -f "$old" 2>/dev/null || echo "Couldn't delete $(basename "$old"). Is the game running? Run this again after closing it."
done

echo "v$version is in LocalMods. Restart the game and approve the new DLLs."
