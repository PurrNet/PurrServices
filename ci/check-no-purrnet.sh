#!/usr/bin/env bash
# PurrServices works in games without PurrNet. Code can only use PurrNet if its asmdef references it, and only Capture,
# which is left out of a game without PurrNet, may.
set -euo pipefail

cd "$(dirname "$0")/.."

# PurrNet.Runtime, PurrNet.Editor and ToolbarExtender.Editor, by name and by GUID
purrnet='"(PurrNet\.Runtime|PurrNet\.Editor|ToolbarExtender\.Editor|GUID:(6e20f757a1bae164fa42750dd2b27dcb|629ad64ea20117f43b28b33033f75b88|0a0471484b079be408cb3a0d7fe94736))"'

if find Assets/Tool -name '*.asmdef' -not -path '*/Capture/*' -print0 | xargs -0 grep -nE "$purrnet"; then
  echo "::error::PurrServices must work without PurrNet: use PurrNet Essentials, or move the code to Capture."
  exit 1
fi

echo "No PurrNet references outside Capture."
