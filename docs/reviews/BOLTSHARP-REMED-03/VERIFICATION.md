# Verification for `a8681614d5ca3b8311ddc73cc9503d6c3ff9aa14`

## Managed and live protocol

| Fresh campaign | Windows x64 | Linux x64 (Ubuntu WSL2) |
| --- | --- | --- |
| Full solution, including Bolt framing, negotiation, TLS, session states, lifecycle and the 17 provider control cases | 1,288 passed | 1,288 passed |
| Official Neo4j.Driver 6.4.0 live TCP/TLS, including exact Bolt 5.8 provider errors and recovery | 57 passed | 57 passed |
| Opt-in driver diagnostic scaffold | 75 passed, 10 gated skips | 73 passed, 2 inherited failures, 10 gated skips |
| Pipeline integration suite | 19 passed | 18 passed, 1 inherited intermittent failure |
| Published package reproduction of BOLT-01 and BOLT-02 | Both reproduced | Windows replay used for this work package |
| Package-only managed consumer with clean cache and local feed | .NET 8 and .NET 10 passed | Prior package-only trim and NativeAOT receipts below |

Both platforms ran release-mode managed `.NET 8` tests from the candidate source. The baseline replay uses the published package so the wire witnesses require no unpublished APIs. Candidate tests assert fixed wire status and driver classes, redaction, legacy fallback, recovery after RESET, and ownership with deterministic barriers. The focused transport campaign holds Prepare, PULL, DISCARD, cursor disposal and cancellation callbacks. It checks repeated RESET, peer EOF, concurrent stop, admission limits, session isolation, no stale records, and exactly one retirement attempt. The previous producer campaign repeated the race and lifecycle cases on both platforms. [Windows fresh results](logs/windows-managed-rerun.txt) · [Linux fresh results](logs/linux-managed-rerun.txt) · [Focused control log](logs/prior-producer/win-targeted-ProviderControlTests-final.log) · [Prior test counters](logs/prior-producer/producer-final-test-counters.stdout) · [Baseline replay](logs/windows-baseline-rerun.txt) · [Local package-only check](logs/windows-clean-package.txt)

The Linux diagnostic assertions compare an English Windows socket-error string and receive `Network is down` on Linux. The intermittent T07 test expects the diagnostic client to reject a split handshake. Its assertion can also fail on preview.2, and an earlier producer run passed on the exact candidate. These cases retain their original assertions. The ten driver-scaffold skips are explicit environment gates. [Prior baseline scaffold control](logs/prior-producer/linux-preview2-driver-scaffold-control.stdout) · [Prior T07 baseline control](logs/linux-baseline-t07.log) · [Fresh Linux baseline controls](logs/linux-baseline-controls-rerun.txt) · [Prior producer candidate T07 pass](logs/prior-producer/linux-managed-final-pipeline.stdout)

## Packaging, trimming and NativeAOT

| Candidate consumer target | Windows x64 | Linux x64 |
| --- | --- | --- |
| .NET 8 project reference | Analyzer, trimmed and NativeAOT executions passed | Analyzer, trimmed and NativeAOT executions passed |
| .NET 8 isolated package consumer | Trimmed and NativeAOT executions passed | Trimmed and NativeAOT executions passed |
| .NET 10 project reference | Analyzer, trimmed and NativeAOT executions passed | Analyzer, trimmed and NativeAOT executions passed |
| .NET 10 isolated package consumer | Trimmed and NativeAOT executions passed | Trimmed and NativeAOT executions passed |

The sealed producer inputs bind all local package-only cells to nupkg SHA-256 `0acf94048f015312424fb59e8c533769aa3c81f232051de726613e0d6edaecd5`. The verification audit hashes the restored assemblies, and the Windows PE and Linux ELF outputs that executed. Analyzer logs preserve the known harness nullable warnings and report zero unexpected trimming or AOT warnings. The fresh Windows managed package-only rerun independently checked the resolved DLL digest. [Producer package audit](logs/prior-producer/candidate-final-package-audit.stdout) · [Consumer artifact identities](logs/prior-producer/producer-package-consumer-audit.stdout) · [Trimming and AOT warning audit](logs/prior-producer/aot-trimming-warning-audit.stdout) · [Fresh clean consumer](logs/windows-clean-package.txt)

## Hosted CI

The exact candidate triggered the standard non-publication `pull_request` workflow. GitHub tested merge commit `67465d4a0c42cb899d60fb7aadb25c0179344d4e`, whose tree matches the candidate tree. The hosted jobs passed native Windows and Linux managed regressions and all four package and project-reference NativeAOT jobs. The separate manually dispatched TLS qualification workflow is scoped to a previous qualification and remains outside this implementation campaign. [Run 46176255536](https://github.com/jenolaszlo-sketch/bolt-sharp/actions/runs/46176255536) · [Job and step receipt](logs/hosted-ci.json) · [Tree identity receipt](logs/hosted-ci-tree.txt)

| Job | ID | Conclusion |
| --- | --- | --- |
| Windows managed and secret scan | `141075537805` | Success |
| Linux managed | `141075537459` | Success |
| Windows .NET 8 AOT | `141075537725` | Success |
| Windows .NET 10 AOT | `141075537695` | Success |
| Linux .NET 8 AOT | `141075537693` | Success |
| Linux .NET 10 AOT | `141075537745` | Success |

## Outstanding gates

Independent BoltSharp qualification and owner acceptance remain pending. In-flight RESET timing was exercised by a deterministic framed peer. The official driver verified the expected error interpretation and recovery over real sockets. A native synchronous call can outlast the transport and hold admission until it returns. Integrated adapter status translation, native retirement, upstream ABI agreement and macOS ARM64 execution remain downstream qualification gates.
