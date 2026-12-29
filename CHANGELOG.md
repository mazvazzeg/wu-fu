# Release notes

## 0.1.2

- Added [New-WuFuGPO.ps1](docs/New-WuFuGPO.ps1) to the portable ZIP. [Preview and create](docs/active-directory.md#workstation-gpo-settings) an unlinked workstation GPO for WinRM and controller-scoped firewall access to WinRM and the RDA.

## 0.1.1

- Save and load [named computer selections](docs/getting-started.md#navigating-the-directory-tree) from **F2** in the host tree. In the saved list, **F2** renames a selection and **Delete** removes it after confirmation.
- Arrow keys scroll at the top and bottom of the list. **PgUp** and **PgDn** keep the highlight on the same screen row while paging through hosts, updates and queued work.
- Document the [three workstation Group Policy settings](docs/active-directory.md#workstation-gpo-settings) for automatic agent deployment.

## 0.1.0

First public release of WU-FU for Windows x64. The controller and Remote Deployment Agent (RDA) include the .NET runtime.

### Highlights

- Discover Active Directory computers by OU, assess readiness, deploy paired agents and scan local or remote Windows systems.
- [Manage saved agent fingerprints](docs/active-directory.md#manage-controller-pairings) from Controller options, or forget one pairing from Manage host.
- [Renew controller and RDA certificates](docs/active-directory.md#rotate-the-controller-certificate) automatically within a configurable 90-day window. Gradual rotation lets offline hosts catch up on contact. Strict mode checks all hosts first. Controller options shows progress.
- Set certificate lifetime in **Controller options** with **L**. New certificates default to 24 months. Rotation warns when older backups will lose access and reminds you to make and verify a fresh backup.
- During gradual controller rotation, **P** and upgrade-enabled scans can [upgrade older agents](docs/active-directory.md#upgrade-an-older-rda-during-rotation) over their existing pairing before switching controller keys. Assessment identifies these hosts as needing an upgrade.
- [Back up, verify and restore](docs/active-directory.md#back-up-or-move-the-controller) both controller identities, remaining rotation work and agent pairings in one encrypted file.
- [Upgrade or remove an RDA locally](docs/active-directory.md#upgrade-or-remove-the-rda-without-winrm) without WinRM. Upgrades keep the pairing. After removal, `--forget-agent` clears the matching fingerprint on the controller.
- Review available updates, select exact revisions or run fresh scans. Save reusable plans or queue specific packages for an approved change window.
- Install on several hosts in parallel, restart one at a time and verify domain controller health before continuing. The controller restarts last.
- Pause dispatch, reorder waiting work and move marked updates between JOB and HOLD. Recover interrupted work using the controller journal and agent receipts.
- Review installation history, downtime and per-host results. Run named plans unattended and optionally email reports.
- Manage credentials in Windows Credential Manager. Optionally request restore points on Windows clients and remove paired agents after successful jobs.

### Installation and upgrade

Download the portable ZIP and matching SHA-256 file. Follow the [quick start](README.md#try-a-local-scan). Keep the controller, RDA and deployment manifest together. When upgrading a test build, finish or reconcile outstanding jobs first. Preserve your own configuration, controller identity and state. Update both executables and the checksum file at the same time.

### Before rolling out

- Start with one lab host. Automatic deployment requires Active Directory, Kerberos WinRM and administrative access. For domain computers without WinRM, [install the RDA locally and exchange fingerprints](docs/active-directory.md#install-the-rda-without-winrm). Workgroup enrollment is unavailable.
- The package is unsigned. Use a trusted distribution channel. Automatic RDA removal is off by default. Upgrade older agents before enabling removal.
- A JOB can start immediately after a Tab transfer. Press F8 before editing if you need to keep workers paused.
- Windows Server restore points, hypervisor snapshots, Linux hosts and application-specific health checks are outside 0.1.0.
