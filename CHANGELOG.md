# Release notes

## 0.2.0

- The controller and RDA now verify [digitally signed checksums](README.md#verify-the-download) to detect altered or mismatched executables.
- Use **P** to upgrade a paired 0.2+ RDA over its existing mutual TLS connection. Scans can do the same automatically. The agent checks the signed version, length and binary before restarting its service.
- Fixed a packaging error that prevented Kerberos upgrades and removal. Removing a paired agent requires no replacement RDA executable.
- **First upgrade from 0.1.x** uses Kerberos for domain deployments or [one local upgrade](docs/active-directory.md#upgrade-in-place) on standalone hosts. Pairing is retained.

## 0.1.5

- The main screens separate messages, movement and function keys. Hold **Shift** in the tree or update review to see the reboot and save shortcuts.
- Press **/** to filter by status, name or address. Text searches support wildcards such as `DTSRV01*` and `192.168.1.*`. Filtering preserves marks and OU folds. Hidden marks are excluded from tree commands.
- **F3** and **I** show information, **F4** manages a host, and **F10** quits. These replace **H**, **M** and **Q**. In Manage host use **V** to inspect the service.
- **F5** submits JOB work and **F6** stages HOLD work. Hold **Shift** to allow reboot. The tree queues fresh scans, update review queues exact revisions, and **F2** offers both scopes. **B** still requests only pending reboots.
- In **F7**, use **F2 → Start marked HOLD hosts** or **Start all HOLD hosts**. Both ask for confirmation.

## 0.1.4

- **Insert** adds entries. It replaces **N** in the host tree. **Space** marks and advances. In **F7**, Insert adds an idle host to HOLD with reboot permission off.
- **Shift+F9** reviews and saves settings. A yellow `*` flags unsaved changes, and quitting offers to save or discard them.
- Submenus open beside their parent. **Esc** steps back. Windows and SMTP credential pickers support **Insert** to create and **Enter** to assign.
- In the saved selections and named plans lists, **Insert** saves the current host marks or marked HOLD entries.

## 0.1.3

- [Agent-only management](docs/active-directory.md#custom-hosts-and-agent-only-management) supports standalone Windows hosts by IPv4 or DNS name. Assessment, scans, installs and restarts use the paired RDA directly. Manual installation now offers a Private firewall rule scoped to the controller.
- In the host tree use **N** to add a host, **C** to assign a Windows credential and **Delete** to remove a custom host. **F9 → Options → Save settings** writes changes to the config.
- **Inventory change.** Every `[host:NAME]` appears in **Custom hosts**, including entries outside existing groups. Review the expanded inventory before running an unfiltered assessment or scan.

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
