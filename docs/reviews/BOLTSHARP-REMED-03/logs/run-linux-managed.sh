#!/usr/bin/env bash
set -u
cd /mnt/c/Users/Laszlos/source/repos/Solo/boltsharp-consumer-remed-01 || exit 1
scratch=$(mktemp -d /tmp/boltsharp-remed03.XXXXXXXX) || exit 1
sdk=/mnt/d/Solo-Consolidation-P05A-R1/linux-tools/dotnet/dotnet
export NUGET_PACKAGES=/mnt/d/temp/boltsharp-consumer-remed-01/linux-managed-final/cache
uname -sm
"$sdk" --list-sdks
"$sdk" --list-runtimes
status=0
for suite in BoltSharp.slnx tests/BoltSharp.DriverInteropTests tests/BoltSharp.DriverIntegrationTests tests/BoltSharp.IntegrationTests; do
    echo "dotnet test $suite -c Release"
    "$sdk" test "$suite" --artifacts-path "$scratch/artifacts" -c Release --nologo --disable-build-servers -v quiet || status=1
done
exit "$status"