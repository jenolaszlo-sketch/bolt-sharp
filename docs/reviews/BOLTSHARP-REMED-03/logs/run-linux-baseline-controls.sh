#!/usr/bin/env bash
set -u
cd /mnt/d/projects/bolt-sharp || exit 1
git rev-parse HEAD
scratch=$(mktemp -d /tmp/boltsharp-remed03-base.XXXXXXXX) || exit 1
sdk=/mnt/d/Solo-Consolidation-P05A-R1/linux-tools/dotnet/dotnet
export NUGET_PACKAGES=/mnt/d/temp/boltsharp-consumer-remed-01/linux-managed-final/cache
for suite in BoltSharp.DriverIntegrationTests BoltSharp.IntegrationTests; do
    case "$suite" in
      BoltSharp.DriverIntegrationTests) filter='FullyQualifiedName~ShutdownCompetingWithInjectedTransportFailure_RetainsError|FullyQualifiedName~UnexpectedSocketFault_DuringNegotiation_IsError_AndCleanupRetainsIt' ;;
      BoltSharp.IntegrationTests) filter='FullyQualifiedName~T07_HandshakeFragmentation_DriverRejectsIt' ;;
    esac
    echo "dotnet test tests/$suite -c Release --filter $filter"
    "$sdk" test "tests/$suite" --artifacts-path "$scratch/artifacts" -c Release --filter "$filter" --nologo --disable-build-servers --logger 'console;verbosity=normal'
    printf 'Suite exit status: %s\n' "$?"
done