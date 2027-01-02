# Contributing to WU-FU

Use Windows x64, the latest stable .NET 10 SDK and PowerShell 7.5 or later. Windows PowerShell 5.1 is used by the enrollment tests. Run the following from the repository root.

## Build and test

```powershell
dotnet build .\wu-fu.sln -c Release
dotnet run --project .\tests\Tests.csproj -c Release
powershell.exe -NoProfile -File .\tests\Enrollment.ps1
powershell.exe -NoProfile -File .\tests\WorkstationGpo.ps1
.\tests\Retention.ps1
.\scripts\build-release.ps1 -Rebuild -SkipTestCopy -TestSigning
$exe = Get-ChildItem .\artifacts\test-signing -Recurse -Filter wu-fu.exe |
    Sort-Object LastWriteTime -Descending | Select-Object -First 1
.\tests\Config.ps1 -Controller $exe.FullName
```

The test project is a console harness. A failed assertion exits with an error. It uses simulated inventories and updates, local TLS sessions, and temporary state files. The missing-SMTP test deliberately reports an email configuration error. Enrollment tests use synthetic service data. The optional credential test writes and removes temporary entries under the current Windows user.

```powershell
dotnet run --project .\tests\Tests.csproj -c Release -- --test-credential
```

For a signed release, copy the matching `wu-fu-rda.exe`, `wu-fu-rda-linux-x64`, manifest and signature into
the test output directory (`tests\bin\Release\net10.0-windows\win-x64`), then run
`dotnet run --project .\tests\Tests.csproj -c Release -- --test-upgrade-package`.
This tests both Windows-only and unified manifests with the actual RDA over
local mutual TLS, simulates a service restart and checks that the controller
reconnects to the pinned identity.

For changes to deployment or reboot handling, also test in an isolated domain with disposable machines. Include a controller, member computer and, where applicable, two DCs. Verify pairing, upgrade, one complete update cycle, a failed health check, recovery after interruption and agent removal. Do not include real inventory, credential references, private keys or unredacted logs in a pull request.

For the optional SSH integration test, build the test project in Release and run
`python tests/ssh-loopback.py` with Paramiko installed. It starts a disposable
SSH server bound to loopback, uses temporary vault entries and simulates Linux
command responses. Also test a real Linux machine before deployment, including
the target's elevation policy and a changed host key.

## Source layout

| Directory | Responsibility |
| --- | --- |
| `wu-fu.Native/` | Controller, dashboard, queues, policy and recovery |
| `wu-fu.Native/Modules/Ad/` | Inventory, enrollment, remote operations and AD checks |
| `wu-fu.Native/Modules/Ssh/` | SSH transport, trust records and Linux assessment |
| `wu-fu.Native/Modules/Linux/` | Package provider detection, APT and DNF queries and review data |
| `wu-fu.Native/Modules/History/` | Run history, formatting and email |
| `wu-fu.Rda/` | Windows agent service, authenticated requests and installation receipts |
| `wu-fu.LinuxRda/` | Linux x64 systemd service, setup, package execution, receipts and signed upgrades |
| `Shared/` | Protocol, Windows Update integration and health probes |
| `tests/` | Regression harness and packaging checks |

## Adding a module

The built-in module manages Windows and Linux targets. SSH and the Linux
RDA share APT and DNF providers. See the [provider architecture](docs/architecture.md)
for current interfaces and planned WSL2 support.

Modules with on-demand discovery also implement `IInventoryDiscovery`. Set
`Target.GroupPath` to a root-first hierarchy, separate from static groups.
Modules can implement `IAgentDeployment`, `IAgentRemoval` and `IUpdateInstaller` independently.
The controller selects one built-in `IUpdateModule` for the inventory.
Implement the interface in `wu-fu.Native/Modules/<Name>` and register its
factory in `Modules.cs`. The module interprets inventory sections, loads
targets, describes hosts, performs assessments and scans, and owns its
host management screen. The dashboard owns selection, parallelism, progress
and cancellation. Keep platform-specific code inside the module. The AD
implementation is in `Modules/Ad`. New modules require a rebuild. No external
plugin files or shell commands are loaded from configuration.

## Prepare a release

The build produces three self-contained, compressed single-file executables with .NET 10. Trimming stays off for Windows Update COM support. Keep the controller and both agents at the same build number.

| Command | Result |
| --- | --- |
| `.\scripts\build-release.ps1 -Version 0.2.12` | Publish the next rolling build with today's local date |
| `.\scripts\build-release.ps1 -Rebuild` | Package the stamp in `Version.props` without incrementing it |
| Add `-NoRestore` | Use an existing restore for the same SDK and runtime |
| Add `-SkipTestCopy` | Leave the local test folder untouched |

By default, the script refreshes **C:\utils** after verification. It overwrites the controller, both agents, sample, signed WU-FU manifest and signature. An existing `wu-fu.conf` is preserved. Use `-SkipTestCopy` on shared machines and in CI.

After a successful release build, including `-Rebuild`, the script keeps the five highest rolling build numbers in each of `artifacts\release` and `artifacts\stage`. Source ZIPs and checksums expire with their matching portable ZIP. Preview the cleanup with `.\scripts\cleanup-builds.ps1 -WhatIf`. Ordinary `dotnet build` runs leave release artifacts alone.

Keep the final ZIPs, checksums and release notes for each GitHub release under **`artifacts\github\vX.Y.Z\`**. Cleanup never enters that directory. The entire artifacts folder is ignored by Git, so upload or back up these assets separately. To rebuild an interim version you need its exact source and `Version.props` in a commit or source archive. Use `-Rebuild -SkipTestCopy` in a separate checkout. SDK updates and ZIP timestamps can change the hashes, so retain the original downloads for exact copies.

1. Run the checks above. Update [the changelog](CHANGELOG.md). Run one release build at a time.
2. Review the new stamp in `Version.props`. All banners share the date and rolling number. The Windows and Linux agents add `-rda` and `-linux-rda` respectively before the plus sign. File versions use the build number as the fourth component.
3. Review the source diff and commit the exact release sources including the stamp. Tag that commit with the version number, for example `0.2.12`. Keep private deployment files out of the repository.
4. In GitHub Releases, create a draft from the tag and copy the matching changelog section. Attach the matching portable ZIP and its `.zip.sha256` file from `artifacts\release`. Provide the matching source archive alongside the binaries and verify its contents.
5. Check the ZIP digest, run each extracted executable with `--verify-release` and `--version`, and complete the lab checks before publishing. The Windows workflow verifies a rebuild and never publishes or pushes a tag.

Please submit contributions under the project's [GPL-3.0-only license](LICENSE).
