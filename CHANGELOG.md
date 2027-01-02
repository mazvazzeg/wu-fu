# Release notes

## 0.2.13

- Keep stderr available to Debian package scripts during APT installations
  over SSH and the Linux RDA. Track progress on a separate descriptor.
- Audit dpkg and check initrd files during assessment, scan and installation.
  Flag problems in the host tree, update review and logs even when no updates
  are pending. Block unsafe restarts and log recognized package script failures.
- Use [F2 → Check / repair dpkg or initrd](docs/ssh.md#check-and-repair-dpkg-and-initrd)
  to finish pending configuration or separately repair missing initrd images
  and broken links on one host. WU-FU refreshes GRUB and rechecks health
  without rebooting. Upgrade paired Linux agents with **P** first.

## 0.2.12

Build 113 brings Linux updates to the Windows x64 controller. This is the first
published release since 0.2.0. The sections below record the interim builds.

- **Linux x64** — [Assess and update Linux hosts](docs/ssh.md) over SSH or
  use the optional systemd agent on glibc systems. Scan APT, DNF and DNF5,
  review held packages and repository warnings, queue exact versions or all
  eligible updates, and track progress. The RDA can finish an installation
  after a disconnect and report the saved result when the controller returns.
- **Deployment** — Verify SSH host keys, deploy with **P** or pair a manually
  installed RDA. Signed upgrades use the pinned connection. Use **U** on
  marked hosts to uninstall in parallel with one confirmation.
- **Runtime** — The Windows controller and Windows agent move from .NET 8 to
  .NET 10. All three binaries are self-contained. Keep both agent binaries and
  the two signed checksum files beside the controller.
- **Logs** — [Daily and per-host controller logs](docs/operations.md#update-logs)
  identify the transport and installation operation. **F2 → View RDA log**
  reads a paired agent's current or previous log over mutual TLS.
- **Windows** — Manual installation can select the active firewall profile
  automatically. Existing paired 0.2.0 Windows agents support signed upgrades.

**Linux test builds before 111** used `/usr/local/lib/wu-fu/`. Save any logs
you need, [uninstall and redeploy](docs/ssh.md#uninstall-or-redeploy-a-linux-rda)
with **U** then **P**. The service and temporary upgrade helper now live under
`/usr/local/bin/wu-fu/` for [SELinux compatibility](docs/ssh.md#linux-rda-files-and-selinux).
Fresh installations need no migration.

## 0.2.8

- **U** replaces **X** for RDA uninstall. Mark hosts or groups, confirm once, and track each result in the tree. Jobs use the normal parallel limit. Waiting removals appear in **F7** and restore paused with their original trust checks.

## 0.2.7

- Build 111 fixes Linux RDA startup on SELinux hosts by moving fresh installations and upgrade staging under `/usr/local/bin/wu-fu`. Highlight a Linux host and use **X** to [uninstall over SSH](docs/ssh.md#uninstall-or-redeploy-a-linux-rda), then **P** to redeploy. Existing installations are not migrated.

- Build 110 flags **KEPT** packages during APT scans and explains deferrals in **F3** package details when possible. The host tree now identifies RDA upgrades and queued deployments explicitly.

- Build 109 adds **F** for one-time approval in the APT removal preview. If dependency resolution fails, WU-FU checks which selected versions can be upgraded without removals and records the rest as skipped.

- Build 108 identifies failed APT and DNF repositories in host details and logs. Interactive APT jobs preview proposed removals before installation. With no marks, host actions use the highlighted computer and F7 can start or save a highlighted HOLD item.

- Build 107 adds opt-in [Linux installation settings](docs/ssh.md#linux-installation-settings) for APT package removals and continuing with working APT, DNF or DNF5 repositories. Incomplete repository coverage is flagged in the TUI and logs.

- Build 106 identifies the failing APT scan stage and retains repository hosts, HTTP responses and signing errors in the Linux RDA log while filtering sensitive URL and authentication fields.

- Build 105 adds **F2 → View RDA log** for paired Windows and Linux hosts. Inspect current or rotated logs over mutual TLS, even during installation.

- Build 104 records the Linux transport and endpoint, adds [per-host and agent logs](docs/operations.md#update-logs) and links installations by operation ID. APT and DNF failures now include a short explanation when recognized.

- Build 103 suggests the controller IPv4 for new SSH hosts. SSH enrollment reports the failed step and can restrict connections inside the agent when UFW and firewalld are inactive.
- Credential usage reflects edited and deleted hosts immediately, including changes made before saving.

- Start with a fresh Linux RDA deployment or manual installation. This is the first Linux agent baseline for signed upgrades over mutual TLS.
- **P** upgrades a paired Linux agent without SSH or a package scan. **S** follows `auto_upgrade`. **A** checks the version without upgrading.
- The Linux agent verifies the signed release, rejects older or altered packages and hands installation to systemd. The controller checks the requested build over the original pairing.
- Removed the earlier Linux pairing migration and SSH upgrade path. Windows compatibility is unchanged.

## 0.2.6

- Linux RDAs use the configured certificate lifetime and renewal window and participate in gradual and strict controller rotation. Upgrade older Linux agents first.
- Encrypted controller backups include Linux pairings, associated SSH host fingerprints and outstanding certificate changes. Create a fresh backup after upgrading.
- [Install and register Linux RDAs manually](docs/ssh.md#install-the-linux-rda-manually) without SSH. Local upgrade preserves the pairing. Local uninstall removes the agent and its managed firewall exception.
- Limit UFW or firewalld exceptions to the controller IPv4 address and configured RDA port. SSH deployment can opt in per host.

## 0.2.5

- One signed checksum file covers the controller and both agents. Older Windows RDAs receive a compatible signed manifest during upgrade.

- [Deploy the Linux RDA](docs/ssh.md#deploy-the-linux-rda) with **P** after SSH assessment on x64 glibc hosts running systemd.
- Scan and install APT and DNF updates over pinned mutual TLS. Installations continue if the controller disconnects. Resume queries the latest saved receipt.
- Linux RDA restarts share the serial queue and require a changed boot ID and a fresh package scan.

## 0.2.4

- The Windows controller and RDA now include .NET 10. Both remain self-contained x64 executables.
- Updated the Windows directory service and service controller packages and the certificate loader used to restore controller backups.

## 0.2.3

- [Scan APT and DNF packages over SSH](docs/ssh.md#scan-and-review) with **S** or `--scan`. Use **Enter** to review candidates and **F3** for details.
- [Install all eligible upgrades or selected package versions](docs/ssh.md#install-packages) using the shared JOB and HOLD queues. Linux restarts use the serial restart queue and verify the boot ID before continuing.
- Follow live APT, DNF and DNF5 package progress in the host tree, F7 and the update log.
- Show compact Linux release names in the tree and keep the full distribution name in host details.

## 0.2.2

- [Assess Linux hosts over SSH](docs/ssh.md) using password or private key credentials. Confirm new fingerprints one at a time during assessment while other workers continue. Changed keys block authentication.
- Check direct access, `sudo` or `su -` and review distribution, architecture, kernel, uptime and package tools with **F3**. Linux hosts are excluded from Windows update jobs.

## 0.2.1

- [Manual RDA installation](docs/active-directory.md#install-the-rda-without-winrm) now uses the profile of the network adapter that routes to the controller. Override it with `--firewall-profile domain`, `private`, `public`, a comma-separated list or `all`. Access stays restricted to the controller IP, RDA executable and TCP port.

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
