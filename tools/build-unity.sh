#!/bin/sh
# Builds WebPSharp.dll (Release) and copies it into the Unity package.
set -e
ROOT=$(cd "$(dirname "$0")/.." && pwd)
dotnet build "$ROOT/src/WebPSharp/WebPSharp.csproj" -c Release -o "$ROOT/artifacts/bin" >/dev/null
cp "$ROOT/artifacts/bin/WebPSharp.dll" "$ROOT/unity/com.bourbonspoon.webpsharp/Runtime/Plugins/WebPSharp.dll"
echo "copied $(ls -la "$ROOT/artifacts/bin/WebPSharp.dll" | awk '{print $5}') bytes into the Unity package"
