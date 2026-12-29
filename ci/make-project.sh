#!/usr/bin/env bash
set -euo pipefail

out=$1
ver=$2
cfg=$3
purrnet=${4:-}
here=$(cd "$(dirname "$0")" && pwd)
repo=$(cd "$here/.." && pwd)

if [ -z "$purrnet" ]; then
  purrnet=$(git ls-remote --tags --refs https://github.com/PurrNet/PurrNet.git 'v*' |
    awk -F/ '{print $3}' | grep -v -- - | sort -V | tail -1)
fi

ver_ge() { [ "$(printf '%s\n%s\n' "$2" "$1" | sort -V | head -1)" = "$2" ]; }

rm -rf "$out"
mkdir -p "$out/Packages" "$out/Assets" "$out/ProjectSettings"
cp -r "$repo/Assets/Tool" "$out/Packages/dev.purrnet.services"
cp -r "$here/Tests" "$out/Assets/CITests"
find "$out/Packages/dev.purrnet.services" -name '*.asmdef' | while read -r asmdef; do
  printf -- '-warnaserror+:CS0612,CS0618,CS0672\n' > "$(dirname "$asmdef")/csc.rsp"
done
echo "m_EditorVersion: $ver" > "$out/ProjectSettings/ProjectVersion.txt"

deps=()
add() { deps+=("\"$1\": \"$2\""); }

# standalone: a game without PurrNet, which has only Essentials
if [ "$cfg" = standalone ]; then
  add dev.purrnet.essentials "https://github.com/PurrNet/PurrNet.git?path=/Assets/PurrNet/Essentials#$purrnet"
else
  add dev.purrnet.purrnet "https://github.com/PurrNet/PurrNet.git?path=/Assets/PurrNet#$purrnet"
fi

if ver_ge "$ver" 6000.5; then
  add com.unity.test-framework 1.7.0
  ugui=2.5.0; inputsystem=1.19.0
elif ver_ge "$ver" 6000.0; then
  add com.unity.test-framework 1.6.0
  ugui=2.0.0; inputsystem=1.18.0
else
  # What a project with PurrNet gets. 1.1 can't run async tests.
  add com.unity.test-framework 1.4.6
  ugui=1.0.0; inputsystem=1.18.0
fi

if [ "$cfg" = full ] || [ "$cfg" = standalone ]; then
  add com.unity.ugui "$ugui"
  ver_ge "$ver" 6000.0 || add com.unity.textmeshpro 3.0.9
  add com.unity.inputsystem "$inputsystem"
  add com.rlabrecque.steamworks.net "https://github.com/rlabrecque/Steamworks.NET.git?path=/com.rlabrecque.steamworks.net#2025.165.0"
elif [ "$cfg" != bare ]; then
  echo "unknown config: $cfg" >&2
  exit 2
fi

modules="ai androidjni animation assetbundle audio cloth director imageconversion imgui jsonserialize
  particlesystem physics physics2d screencapture terrain terrainphysics tilemap ui uielements umbra
  unityanalytics unitywebrequest unitywebrequestassetbundle unitywebrequestaudio unitywebrequesttexture
  unitywebrequestwww vehicles video wind xr"
ver_ge "$ver" 6000.5 || modules="$modules vr"
ver_ge "$ver" 6000.0 && modules="$modules accessibility"
for m in $modules; do add "com.unity.modules.$m" 1.0.0; done

{
  echo '{'
  echo '  "dependencies": {'
  last=$((${#deps[@]} - 1))
  for i in "${!deps[@]}"; do
    sep=','; [ "$i" -eq "$last" ] && sep=''
    echo "    ${deps[$i]}$sep"
  done
  echo '  },'
  echo '  "testables": ["dev.purrnet.services"]'
  echo '}'
} > "$out/Packages/manifest.json"

echo "Unity $ver ($cfg) with PurrNet $purrnet -> $out"
