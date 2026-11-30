# Publication authorization record

The publication workflow publishes **only** an artifact that is already bound to an owner
authorization record. The record is a JSON file committed at `publication/authorization.json` on
the release tag that carries the publication. The publication workflow refuses to run when the
record is absent, malformed, incomplete, or inconsistent with the artifact.

This directory intentionally contains **no** authorization record. A record is created only in the
separately authorized publication commission, after the artifact has been independently qualified.

## Release invariant

> The package submitted to NuGet must be byte-identical to the exact artifact accepted for
> publication.

The workflow enforces this by comparing the SHA-256 of the retrieved artifact against
`packageSha256` in the authorization record, and again immediately before transport. The
publication workflow performs no build, pack, restore or repack step.

## Required fields

| Field | Meaning |
| --- | --- |
| `schema` | Must be `boltsharp.publication.authorization/v1`. |
| `packageId` | NuGet package id, `BoltSharp`. |
| `packageVersion` | Package version, for example `1.0.0-preview.3`. |
| `packageSha256` | SHA-256 of the accepted nupkg, lowercase hex. |
| `packageSize` | Exact byte length of the accepted nupkg. |
| `assemblySha256` | SHA-256 of `lib/net8.0/BoltSharp.dll` inside the accepted package. |
| `assemblySize` | Exact byte length of the packaged assembly. |
| `combinedFingerprintSha256` | Public API / method body IL / assembly reference fingerprint of the packaged assembly. |
| `artifactRunId` | Workflow run id of the preparation workflow that produced the artifact. |
| `artifactId` | Immutable artifact id of the retained artifact. |
| `sourceCommit` | Frozen source revision the artifact was built from. |
| `sourceTree` | Git tree of `sourceCommit`. |
| `sourceBranch` | Branch the source revision was read from, for example `refs/heads/main`. |
| `buildSdkVersion` | Exact .NET SDK version used for the authoritative pack. |
| `buildRunner` | Runner image used for the authoritative pack. |
| `releaseTag` | Release tag that will carry this record. Must equal `v<packageVersion>`. |
| `authorizedBy` | Owner identity granting publication authorization. |
| `authorizedAt` | UTC timestamp of the authorization. |

`publication/authorization.example.json` is a template with placeholder values. It is not an
authorization record: the verification script rejects it because the placeholder digest does not
match any artifact.

## Identity separation

Five distinct identities are recorded and checked separately:

1. **Production source identity** — `sourceCommit` and `sourceTree`.
2. **Publication workflow identity** — the workflow file and its SHA-256, recorded in the artifact
   provenance and verified against the artifact.
3. **Publication artifact identity** — `artifactRunId`, `artifactId`, `packageSha256`.
4. **Independent qualification identity** — `combinedFingerprintSha256` and the qualification
   evidence package that established it.
5. **Future owner authorization identity** — this record, created in the publication commission.

## Retention and expiry

The retained artifact is stored in GitHub Actions artifact storage with an explicit 90 day
retention period. The publication workflow reads the artifact's expiry and refuses to publish an
expired artifact. If custody expires before publication, a new preparation run produces a new
artifact, which must be independently qualified and separately authorized.
