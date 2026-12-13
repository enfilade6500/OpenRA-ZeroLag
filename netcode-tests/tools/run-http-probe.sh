#!/bin/bash
# Compile and run http-probe/HttpProbe.cs: does the server's HTTP code recover after the far end went quiet?
# It runs on the release's bundled .NET runtime, in place of OpenRA.Server.dll, with the OpenRA.Game.dll under test.
# Usage: run-http-probe.sh <the release's usr/lib/openra directory> <OpenRA.Game.dll under test> [probe arguments]
# Needs a .NET SDK for its compiler only. Leaves nothing behind. Exit code: the probe's (0 pass, 1 wedged).
set -e
REL=$(readlink -f "$1"); GAME=$(readlink -f "$2"); shift 2
HERE=$(cd "$(dirname "$0")/.." && pwd)
CSC=$(ls -d /usr/lib/dotnet/sdk/*/Roslyn/bincore/csc.dll /usr/share/dotnet/sdk/*/Roslyn/bincore/csc.dll 2>/dev/null | tail -1)
[ -n "$CSC" ] || { echo "no C# compiler found (a .NET SDK under /usr/lib/dotnet or /usr/share/dotnet)"; exit 2; }
T=$(mktemp -d); trap 'rm -rf "$T"' EXIT
# The runtime looks for the program next to the launcher, so the launcher is copied and the rest linked
cp -as "$REL"/. "$T"/
rm -f "$T/OpenRA.Server" "$T/OpenRA.Server.dll" "$T/OpenRA.Game.dll"
cp "$REL/OpenRA.Server" "$T/OpenRA.Server"; cp "$GAME" "$T/OpenRA.Game.dll"
RSP="$T/probe.rsp"
{
  echo "-nologo -target:exe -langversion:latest -optimize+ -nostdlib+ -nowarn:CS1701,CS1702,CS8632 -out:$T/OpenRA.Server.dll"
  for f in "$REL"/*.dll; do
    case "$(basename "$f")" in OpenRA.*|Eluant.dll|Linguini.*|ICSharpCode.*|Mono.Nat.dll|Microsoft.Extensions.DependencyModel.dll|BeaconLib.dll|DiscordRPC.dll|FuzzyLogicLibrary.dll|MP3Sharp.dll|NVorbis.dll|TagLibSharp.dll|Pfim.dll|Newtonsoft.Json.dll|OpenAL-CS.dll|SDL2-CS.dll|OpenGL*.dll) ;; *) echo "-r:$f";; esac
  done
  echo "-r:$T/OpenRA.Game.dll"
  echo "$HERE/http-probe/HttpProbe.cs"
} > "$RSP"
dotnet "$CSC" -noconfig @"$RSP"
cd "$T" && ./OpenRA.Server "$@"
