# WU-FU

## What is WU-FU?

WU-FU is a terminal application for managing Windows and Linux updates from one Windows PC. See which computers need patches, review individual updates and decide which machines may restart. Windows hosts use Windows Update or WSUS. Linux hosts use their configured APT, DNF or DNF5 repositories.

You can install updates on several computers at once while restarting them one at a time. After a domain controller restarts, WU-FU checks that the directory, DNS and replication are working before moving on.

**0.2.13** · Windows x64 controller · Windows x64 and Linux x64 agents · [GPL-3.0-only](LICENSE)

[Verify the download](#verify-the-download) · [First session](docs/getting-started.md) · [Configuration](wu-fu.conf.SAMPLE) · [Release notes](CHANGELOG.md) · [Build from source](CONTRIBUTING.md)

## Why WU-FU?

**WU** stands for Windows Update. Borrow the **fu** from *kung fu* and you get WU-FU, the ancient art of never rebooting both domain controllers at once.

Yes, I know it’s a stupid name. That’s why I like it.

## What do I need?

- **To update one computer locally**, extract the ZIP on that computer and run `wu-fu.exe --no-config --review`. Use **Run as administrator** to install updates. You don't need a domain, remote access or an agent.
- **To manage other Windows computers**, run `wu-fu.exe` on the **controller**. Domain admins can deploy the Remote Deployment Agent (RDA) over Windows Remote Management (WinRM). For standalone computers, [add a custom host and pair the RDA manually](docs/active-directory.md#custom-hosts-and-agent-only-management). Both installation methods need administrator rights on the target.
- **To manage Linux computers**, [add a host by DNS name or IP](docs/ssh.md#first-connection). Use SSH directly or install the Linux RDA so package installations can continue if the controller disconnects.

The controller and both agents are self-contained **.NET 10** builds. The controller runs on **64-bit Windows on an Intel or AMD processor**. Each Windows target needs a working Windows Update service and access to its update source.

### Which Windows versions can I use?

These are the intended Windows targets for WU-FU 0.2.13. Try one representative machine before rolling out to a group.

| Windows version (x64) | Install RDA from controller | Install RDA on target | Run WU-FU locally |
| --- | --- | --- | --- |
| Windows Server 2016, 2019, 2022 and 2025 | Yes, with WinRM | Yes | Yes |
| Windows 11 and [supported Windows 10 editions](https://github.com/dotnet/core/blob/main/release-notes/10.0/supported-os.md) | Yes, with PowerShell remoting enabled. Use [New-WuFuGPO.ps1](docs/New-WuFuGPO.ps1) or follow the [workstation GPO guide](docs/active-directory.md#workstation-gpo-settings). | Yes | Yes, including standalone PCs |
| Windows Server 2012 and 2012 R2 | Unsupported | Unsupported | Unverified. See below |
| Windows Server 2003, 2008 and their R2 editions, Windows XP, Vista, 7, 8 and 8.1 | No | No | No |
| 32-bit Windows, Windows on ARM and macOS | No | No | No |

Both Windows agent installation methods require Windows PowerShell 5.1. Automatic deployment requires a domain. A manually paired agent can run on a standalone PC or server. Running WU-FU locally means managing just the computer you're sitting at.

**When does deployment happen?** Press **P** to deploy or upgrade the agent on marked computers. To install missing agents automatically during a scan, set `deploy_missing=yes` in `wu-fu.conf`. The default is `no`.

**No WinRM?** [Install and pair the RDA manually](docs/active-directory.md#install-the-rda-without-winrm). You exchange two certificate fingerprints once. After pairing, scans, updates and restarts use the agent connection directly. Press **P** to send a signed upgrade to a paired 0.2+ agent. A standalone 0.1.x agent needs [one local upgrade](docs/active-directory.md#upgrade-in-place) first.

**Why is Server 2012 different?** [PowerShell remoting is enabled by default on Server 2012 and later](https://learn.microsoft.com/en-us/powershell/module/microsoft.powershell.core/about/about_remote_requirements?view=powershell-5.1). WU-FU's deployment script expects Windows PowerShell 5.1 and modern certificate tools. [Server 2012 shipped with PowerShell 3.0 and 2012 R2 with 4.0](https://learn.microsoft.com/en-us/powershell/scripting/windows-powershell/wmf-overview).

For local use, Microsoft lists 2012 and 2012 R2 under [.NET 10's Extended Security Updates conditions](https://github.com/dotnet/core/blob/main/release-notes/10.0/supported-os.md) and lists an [additional Visual C++ prerequisite](https://learn.microsoft.com/en-us/dotnet/core/install/windows). Neither version has been validated with WU-FU. Server 2003 and 2008 are outside .NET 10's supported Windows versions, even where WinRM is available.

### Which Linux hosts can I manage?

| Method | Requirements | How to start |
| --- | --- | --- |
| [Direct SSH](docs/ssh.md#first-connection) | Shell access and APT, DNF or DNF5. Installation needs root, sudo or su. | Add an SSH host, press **A** and verify its SSH fingerprint. |
| [Deploy the Linux RDA](docs/ssh.md#deploy-the-linux-rda) | Linux x64 (x86_64), glibc, systemd, the supported package tools and privileged SSH access for setup. | Assess with **A**, then deploy with **P**. |
| [Install the Linux RDA locally](docs/ssh.md#install-the-linux-rda-manually) | Same Linux requirements, local root access and the controller fingerprint. No SSH login required. | Install on the host and register its fingerprint with **F4 → R**. |

Use APT on Debian or Ubuntu and DNF on systems such as Fedora, AlmaLinux or Rocky Linux. The Linux RDA does not run on ARM, musl or non-systemd hosts. Direct SSH is an option where the required tools are available. See [native prerequisites and SELinux](docs/ssh.md#linux-rda-files-and-selinux).

Press **S** to scan and **Enter** to review packages. Use **F5** for JOB or **F6** for HOLD. Add **Shift** to permit a restart. Paired agents use mutual TLS for updates, [signed upgrades](docs/ssh.md#upgrade-a-paired-linux-rda) and [remote log viewing](docs/operations.md#update-logs).

**Upgrading a test installation?** Linux RDAs installed before build 111 need [removal and redeployment](docs/ssh.md#uninstall-or-redeploy-a-linux-rda) with **U** then **P**. The Linux agent now runs from `/usr/local/bin/wu-fu/`.

## Verify the download

Download the portable ZIP from [WU-FU releases](https://github.com/mazvazzeg/wu-fu/releases), compare its SHA-256 with the published digest and extract it in full. Keep all three binaries together with `wu-fu-sha256sums.txt` and `wu-fu-sha256sums.txt.sig` from the same build.

The signed checksum file covers `wu-fu.exe`, `wu-fu-rda.exe` and `wu-fu-rda-linux-x64`. Keep the Linux binary beside the controller for deployments and upgrades. The controller and Windows service verify their own files at startup. The controller verifies the selected agent before deployment, and both installed agents independently verify upgrades.

Run `wu-fu.exe --verify-release` to check the controller and every agent binary present beside it. Older Windows RDAs receive a compatible, signed Windows-only manifest automatically. Keep the original checksum file and signature together. If verification fails, replace the package with a fresh download from a trusted source.

## Try a local scan

No executable needs a separate .NET installation.

```powershell
.\wu-fu.exe --version
.\wu-fu.exe --no-config --scan
```

This checks the local computer through Windows Update Agent. It uses the configured update source and exits without installing updates or restarting the computer.

## Patch one test computer

For a standalone computer, press **Insert** in the host tree, enter a stable name and IPv4 address, then follow the [agent-only setup](docs/active-directory.md#custom-hosts-and-agent-only-management). For automatic deployment, start with a non-critical member of your Active Directory (AD) domain. Use its full DNS name, such as `pc01.example.test`, for Kerberos. Allow the following connections from the controller.

| Connection from controller | Default | Purpose |
| --- | --- | --- |
| WinRM with Kerberos | TCP 5985 | Automatic setup, remote service inspection, legacy upgrades and removal. Skip for manual pairing |
| Paired RDA | TCP 54322 | Signed agent upgrades, scans, installation, progress and restart checks |

1. Run `.\wu-fu.exe --no-config --review`. Press **D** to discover the joined domain with your current Windows identity. For a smaller scope or a named credential, use a [pilot OU](docs/active-directory.md#set-up-a-pilot-ou).
2. If the computer has no WinRM, [pair it manually](docs/active-directory.md#install-the-rda-without-winrm) first. Mark it with **Space**, then press **A** to assess it. Use **P** to deploy via Kerberos or upgrade a paired agent. Check the target before confirming.
3. Press **S** to scan. Highlight the computer and press **Enter** to review its updates.
4. Mark the desired packages and press **F6** to park them in **HOLD**. Press **F7** to review the queue. Nothing in HOLD starts automatically.

> **Tab in F7 moves work immediately.** Moving work to JOB can start an installation as soon as a worker is free. Press **F8** first to pause dispatch while editing. Active operations can still finish.

## Choose what runs

With no visible marks, commands act on the highlighted computer or update.
Use **Space** to mark multiple items or an entire OU. Highlighting an OU alone
never starts work on its members.

| Task | Keys |
| --- | --- |
| Help, available actions, full menus, quit | **F1**, **F2**, **F9**, **F10** |
| Filter by status, name or IP, show details, manage host | **/**, **F3** or **I**, **F4** |
| Reboot marked hosts with a pending restart | **B** |
| Assess, deploy or upgrade, scan, uninstall RDA | **A**, **P**, **S**, **U** |
| Read a paired agent's current or previous log | **F2 → View RDA log**, then **Tab** to switch files |
| Queue a fresh scan for marked hosts or pin exact updates | **F2** → choose the scope and JOB or HOLD |
| Add to JOB or HOLD using the current screen's scope | **F5** or **F6**. Hold **Shift** to allow reboot |
| Mark packages in F7, move or remove the marked set | **Space**, then **Tab** or **Delete** |
| Install from a completed scan | **F2 → Scanned updates to JOB** in the tree or **F5** in update review |
| Save marked HOLD hosts as a named plan | **F7**, then **S** |

For repeatable patch runs, save host-only plans to scan for new offers each time. For a change window with an approved list, save specific update IDs and revisions. The queue and installation receipts support [recovery after interruption](docs/queues.md#recovering-an-interrupted-plan).

## Operating guide

- [First session and keyboard reference](docs/getting-started.md)
- [Active Directory and agents](docs/active-directory.md)
- [Linux deployment, SSH authentication and APT/DNF updates](docs/ssh.md)
- [Controller, per-host and RDA log files](docs/operations.md#update-logs)
- [Certificate renewal](docs/active-directory.md#rotate-the-controller-certificate) starts within 90 days of expiry for the controller and each contacted RDA. Offline hosts catch up on their next connection. Use **F9 → Options → Controller options** to check progress or press **C** to rotate manually.
- [Back up or move the controller](docs/active-directory.md#back-up-or-move-the-controller) before replacing the PC or reinstalling Windows. Make a fresh backup after rotation.
- [Scanning and installing updates](docs/operations.md)
- [Queues and named plans](docs/queues.md)
- [Restarts and domain controller health](docs/restarts.md)
- [Scheduled runs, history and email](docs/automation.md)
- [Configuration and startup](docs/configuration.md)
- [Security and reporting vulnerabilities](SECURITY.md)
- [Build, tests and contributions](CONTRIBUTING.md)
- [Roadmap](ROADMAP.md) and [planned provider architecture](docs/architecture.md)

## Scope and defaults

The controller starts idle by default. Scans can upgrade paired agents unless you use `--no-upgrade` or set `auto_upgrade=no`. Automatic deployment of missing agents, automatic agent removal and unattended email are off by default.

Use a pilot group before broader deployment. Test your recovery procedure and the impact of reboots on dependent services. See [release verification](#verify-the-download) and [signed agent upgrades](docs/active-directory.md#signed-agent-upgrades).

## License

Copyright © 2026 WU-FU contributors. WU-FU is distributed under the [GNU General Public License, version 3 only](LICENSE), without warranty. The portable package includes separate license and notice files for its bundled .NET components.
