# Update Linux hosts

[WU-FU](../README.md) · [Credential manager](active-directory.md#ad-credentials-and-inventory) · [Sample configuration](../wu-fu.conf.SAMPLE)

WU-FU 0.2.12 can assess, scan and update Linux hosts from the Windows controller.
Direct SSH and SSH deployment require an SSH server and shell access.
You can also [install the systemd agent manually](#install-the-linux-rda-manually)
and manage it without SSH.
Deployment and direct SSH installs require root or noninteractive sudo or su.

## First connection

1. Open the full inventory. Press **Insert**, supply a name and a DNS name or
   IPv4 address, and choose **SSH (Linux)**.
2. Select an SSH password or private key. Use **Insert** in the picker to
   create a credential. For an encrypted key, select a separate SSH password
   entry containing the passphrase. For an unencrypted key choose **Clear explicit
   credential** in the passphrase picker.
3. Choose the port and elevation policy. Use **none** for a read-only assessment
   with the login account. Press **Shift+F9** to save the host configuration.
4. Mark one or more hosts under **Custom hosts** with **Space** and press **A**.
   On first contact, WU-FU shows the server key before sending credentials.
5. Compare the endpoint, algorithm and full SHA-256 fingerprint with a trusted
   source, such as the server administrator or console. If they match, press
   **Y** to save the key and continue the assessment. **N** or **Esc** skips
   just this host without saving anything.
6. Press **F3** for the distribution, kernel, architecture, uptime, detected
   package tools, privilege result and server fingerprint. **F4 → C** changes
   the login. **F4 → E** edits the port, passphrase reference and elevation.

Only the worker checking that host waits for your answer. Other workers keep
running. WU-FU shows one fingerprint at a time. **2/6** means the second of
six requests so far. The total can grow as workers reach more hosts. The
SSH connection closes during review and reconnects with the approved key
and a fresh timeout. **F4** remains available for manual key management.

Pins are saved immediately per Windows user under
`%LOCALAPPDATA%\wu-fu\ssh`, keyed by address and port. Controller backups
include SSH pins associated with Linux RDA pairings. Deleting a host leaves its pin intact.
If a key changes, WU-FU blocks authentication. Investigate the change first.
For a verified replacement, use **F4 → Delete** to review and forget the old
pin, then repeat steps 4 and 5. A DNS name and its IP address are separate
trust decisions when configured as different endpoints.

## Deploy the Linux RDA

The agent keeps an installation running if the controller disconnects. Try one
non-critical host first. Use an x86_64 glibc distribution with systemd running,
APT or DNF, `flock`, `sha256sum` and the [native prerequisites for .NET 10](https://learn.microsoft.com/en-us/dotnet/core/install/linux).
The Linux binary includes the runtime. ARM, musl and other init systems still
use direct SSH where the package tools are supported.

1. Keep `wu-fu-rda-linux-x64` beside `wu-fu.exe` from the same ZIP. The signed
   `wu-fu-sha256sums.txt` contains its SHA-256 digest. Run `wu-fu.exe --verify-release`
   to check the adjacent payload. The controller checks again during deployment.
2. Allow inbound **TCP 54322** from the controller on the Linux host, or use
   the global RDA port configured in WU-FU. The SSH port stays separate.
   To let **P** add the exception, set `firewall_controller_ip=192.0.2.10`
   under the host or enter the controller source IPv4 in **F4 → E**.
   When adding an SSH host, WU-FU suggests the controller IPv4 that Windows
   would use to reach the target. Check it if you use NAT. Clear the field
   to leave firewall rules unchanged and rely on your existing network controls.
3. Configure the SSH login and elevation, mark the host and press **A**.
   Confirm the SSH fingerprint. When **P Linux RDA** appears, press **P** and
   confirm. For a previously trusted target you can also run
   `wu-fu.exe --host WEB01 --deploy`. A scan alone never deploys the agent.
4. WU-FU checks the transferred file as root, enrolls the controller certificate,
   enables `wu-fu-rda.service` at boot and verifies the returned agent fingerprint
   over mutual TLS. **A** now shows the RDA version. **S** scans, **Enter**
   opens package review, and the same job and reboot queues apply.

The service runs as root. The executable is `/usr/local/bin/wu-fu/wu-fu-rda-linux-x64`,
the unit under `/etc/systemd/system`, and the identity and latest installation
receipt under `/var/lib/wu-fu-rda`. Protect this directory. The controller
stores Linux pairings beside the SSH pins and includes them in encrypted backups.
After pairing, routine work and upgrades use mutual TLS. You can remove the
SSH login and elevation credentials. Keep the host address and SSH port unchanged
because they identify the pairing. Keep the saved public host fingerprint too.
WU-FU never automatically falls back to SSH when a paired agent is unreachable.

If a deployment fails, check `systemctl status wu-fu-rda`, `journalctl -u wu-fu-rda`
and the configured TCP port. **F4 → Delete**
on a paired Linux host forgets the RDA locally and returns to direct SSH. It
leaves the remote service running. A second Delete in F4 forgets the SSH key.
Finish any active installation before changing trust or management mode.

## Linux RDA files and SELinux

The self-contained Linux x64 binary includes .NET 10 and uses the host's
native libraries. Check [Microsoft's .NET 10 platform requirements](https://github.com/dotnet/core/blob/main/release-notes/10.0/supported-os.md)
and [Linux dependencies](https://learn.microsoft.com/en-us/dotnet/core/install/linux)
if the executable fails before reporting a version.

| Purpose | Path |
| --- | --- |
| Installed executable | `/usr/local/bin/wu-fu/wu-fu-rda-linux-x64` |
| Temporary verified upgrade payload | `/usr/local/bin/wu-fu/.upgrade/wu-fu-rda-linux-x64` |
| systemd unit | `/etc/systemd/system/wu-fu-rda.service` |
| Private identity and latest installation receipt | `/var/lib/wu-fu-rda/identity.json` and `/var/lib/wu-fu-rda/installation.json` |
| Current and previous agent logs | `/var/lib/wu-fu-rda/rda.log` and `rda.log.1` in the same directory |

If the binary works in a shell but the unit fails to load
`System.Private.CoreLib.dll` with `0x8007000C`, check the service journal
and executable label. A failure before .NET starts may leave no RDA log.

```sh
bin=/usr/local/bin/wu-fu/wu-fu-rda-linux-x64
sudo systemctl status wu-fu-rda.service --no-pager
sudo journalctl -u wu-fu-rda.service -b -n 40 --no-pager
sudo ls -lZ "$bin"
sudo matchpathcon -V "$bin"
sudo systemd-run --wait --pipe --collect "$bin" --version
```

On AlmaLinux 9 the standard executable type is `bin_t`. The installer uses
`restorecon` when available. If the **new** path has the wrong label, check
the [local SELinux file context policy](https://docs.redhat.com/en/documentation/red_hat_enterprise_linux/9/html/using_selinux/troubleshooting-problems-related-to-selinux_using-selinux)
before restoring its expected context. Keep SELinux enforcing. For the old
`/usr/local/lib/wu-fu/` layout, follow the redeployment steps below.

## Uninstall or redeploy a Linux RDA

Mark hosts or groups on the main screen and press **U**, or choose
**F2 → Uninstall RDA**. With no visible marks, highlight one host.
Package review always targets its own host. Assign an SSH login with **F4 → C**
and set elevation with **F4 → E** if needed. Uninstall requires root access
over SSH and works even when the systemd service cannot start.

Review the host count and exclusions, then press **Y** once for the batch.
Busy hosts, hosts in HOLD and Linux hosts without SSH logins are excluded.
Workers use the configured parallel limit. **F7** shows waiting and active
jobs. Verify any previously unknown SSH fingerprints when prompted. WU-FU checks
the controller fingerprint on the host and, if paired, the agent fingerprint.
The installed agent removes its service, executable, identity, receipts, logs
and managed firewall rule. After verified removal WU-FU forgets the RDA pairing
and keeps the inventory entry, SSH fingerprint and credentials. Press **P**
to deploy fresh agents after checking the results. Marks are preserved.
If you also started `--serve` manually, stop that
process before uninstalling.

**Build 110 and earlier** used `/usr/local/lib/wu-fu`. On SELinux systems
such as AlmaLinux 9 the executable could receive the library type `lib_t`,
preventing systemd startup. Use **U** then **P** for these installations.
There is no automatic migration. New installations keep the service and its
temporary upgrade executable under `/usr/local/bin/wu-fu` so both receive
the executable label on standard SELinux policies. No policy change is required.

## Upgrade a paired Linux RDA

Start with a **fresh installation from build 111 or later**. Both manual and SSH installations
support subsequent upgrades using only the paired RDA port.

1. Keep the new controller, `wu-fu-rda-linux-x64` and both signed checksum files
   together from the same release. The agent needs no internet access for the upgrade.
2. Press **A** to check versions. Mark the hosts and press **P**, or run
   `wu-fu.exe --host WEB01 --deploy`. This upgrades older agents without scanning
   packages. A current or newer agent stays in place. **S** also upgrades before
   scanning. With `auto_upgrade=no` or `--no-upgrade`, an outdated agent is
   reported and the operation stops for that host. Assessment remains available.
3. The installed agent checks the signature, version and Linux SHA-256 digest.
   It rejects upgrades during package work or a pending restart. A separate
   [systemd-run](https://man7.org/linux/man-pages/man1/systemd-run.1.html)
   service runs the verified installer. The main service restarts once the new
   file is in place. Its pairing, settings, firewall scope and package receipt
   stay intact. The host does not need to reboot.
4. The controller reconnects with the original pins and checks the exact build
   before continuing. If startup fails, the installer attempts to restore the
   previous executable and identity. On a timeout, assess again before retrying.
   Review `journalctl -u wu-fu-rda-upgrade -u wu-fu-rda` on the host.

The target needs systemd with `systemd-run --wait --collect` and `Type=exec`
support. If local policy prevents transient services, use the local upgrade
command below.

## Install the Linux RDA manually

1. On Windows, run `wu-fu.exe --init-controller`. Copy the controller's 64-digit
   SHA-256 fingerprint over a trusted channel. Note the controller's source
   IPv4 as seen by this Linux host.
2. From a trusted release copy `wu-fu-rda-linux-x64`, `wu-fu-sha256sums.txt`
   and `wu-fu-sha256sums.txt.sig` to a protected directory on the Linux host.
   Keep both checksum files byte-for-byte unchanged. Verify the download on
   the trusted controller before running the binary as root.
3. Run the following from that directory, substituting the fingerprint and
   controller address. Use `--port` and `--certificate-lifetime-months` if
   your settings differ from 54322 and 24 months.

   ```sh
   chmod 700 wu-fu-rda-linux-x64
   ./wu-fu-rda-linux-x64 --verify-release
   sudo ./wu-fu-rda-linux-x64 --install --controller-pin CONTROLLER_SHA256 --controller-ip 192.0.2.10
   sudo ./wu-fu-rda-linux-x64 --show-pin
   ```

4. On Windows, press **Insert**, supply the name and address, choose
   **Linux RDA (manual enrollment)** and save with **Shift+F9**. Alternatively,
   add the following to `wu-fu.conf`. The SSH port is part of the stored
   endpoint identity. Leave its default of 22 in place even without SSH.

   ```ini
   [host:WEB01]
   address=192.0.2.20
   management=ssh
   ```

5. Select the host and press **F4 → R**. Paste the **agent** fingerprint
   from step 3. The controller verifies mutual TLS before saving the pairing.
   The command-line equivalent is `wu-fu.exe --host WEB01 --enroll RDA_SHA256`.
   Assess with **A**, then scan with **S**.

### Firewall rules

For SSH deployment with a controller address, WU-FU uses the active firewall
manager. If UFW and firewalld are both absent or inactive, the RDA restricts
incoming connections to that source IPv4 before mutual TLS. It also uses this
filter when reusing an existing matching UFW exception. The host firewall
stays unchanged in both cases. A firewall query error or ambiguous configuration
stops setup. An external firewall must still allow the RDA port.

The agent stores this source filter with its identity. If the controller's
source address changes, an agent using this filter needs local reinstallation
and pairing with the new address. Certificate renewal and signed upgrades keep
the filter.

Manual install defaults to `--firewall auto`. WU-FU expects one active firewall,
[UFW](https://manpages.ubuntu.com/manpages/resolute/man8/ufw.8.html) or
[firewalld](https://firewalld.org/documentation/man-pages/firewall-cmd.html).
It adds an inbound TCP exception for the specified controller IPv4 and RDA
port. It leaves other policies in place. Check for broader existing rules.
Use `--firewall ufw` or `--firewall firewalld` to require a specific backend.
For firewalld, select the receiving interface's zone with `--firewall-zone NAME`
if it differs from the default zone. WU-FU sets runtime and permanent rules
without reloading the firewall. Use `--firewall none` for externally managed
firewalls or an existing UFW rule. WU-FU never enables a disabled firewall.

### Maintenance and certificate changes

Use the newer portable binary with both matching checksum files and run
`sudo ./wu-fu-rda-linux-x64 --upgrade` to preserve the pairing, port, firewall
settings and receipt. To retire the agent locally, finish any jobs, record its pin
and run the **installed** executable with `--uninstall` as root. Then use **F4 → Delete**
or `wu-fu.exe --host WEB01 --forget-agent RDA_SHA256` on the controller.

**Controller options** lists
Linux pairings by endpoint and includes them in gradual or strict rotation.
The controller checks certificate expiry after contact and renews at a safe
batch boundary, using the same renewal window as Windows. Keep offline agents
reachable before the old key expires. If the controller disconnects during a
handoff, assess the host to resume. [Back up and verify the controller](active-directory.md#back-up-or-move-the-controller)
after pairing, renewal or rotation. The archive excludes login credentials
and Linux agents' private keys.

## Scan and review

Mark one or more hosts with **Space** and press **S**. You can mix Linux and
Windows hosts. A direct SSH scan checks the host key and detects the package manager,
so a separate assessment is optional. The first connection prompts above also
apply to scans. SSH hosts use their configured repositories and network settings.
The controller's Windows Update source and proxy apply only to Windows.

Highlight a scanned host and press **Enter**. Use the arrow keys to browse,
**F3** for package details, **S** to rescan that host and **Esc** to go back.
Use **Space** to mark individual packages.
The tree shows a short release name such as **Debian 12.12**. Use **F3** on
the host for its full distribution name.

| Provider | What the scan does |
| --- | --- |
| APT (Debian, Ubuntu) | With root, sudo or su, refreshes the indexes with `apt-get update`. With an unprivileged login and no elevation, reads existing indexes and labels the result **cached**. Check freshness before relying on a zero count. Missing indexes or a failed refresh fail the scan. |
| DNF (Rocky, Fedora and compatible systems) | Reads installed versions with RPM and requests fresh repository metadata using DNF or DNF5 `repoquery --upgrades`. The login needs access to the repositories and the repoquery command. |

APT scans distinguish two reasons a package may stay at its current version.

- **HELD** means the administrator put the package on hold. WU-FU excludes it from installation.
- **KEPT** means APT deferred the package during a simulated upgrade without
  removals. Press **F3** on the package for a reason, such as a phased rollout,
  an unmet dependency or a required removal. WU-FU checks up to eight kept
  packages individually per scan. If no specific reason is available, the
  package still appears as **KEPT**. A failed simulation shows **KEPT unknown**
  and preserves the candidate list.

The **KEPT** label is advisory. You can still select that version for an
exact installation preview. A new scan recalculates the label. Upgrade paired
Linux RDAs with **P** to build 110 or later to see this during scans.

DNF combines duplicate
offers for the same package, architecture and version. Multiple installed
kernel versions can appear together. Candidate counts include deferred
versions. Download sizes, holds and
classification are shown as unknown when unavailable. The APT reboot
indicator follows `/run/reboot-required`. DNF uses that marker or the
`needs-restarting` plugin. If DNF cannot establish a result it shows
**unknown**. A missing marker on Debian does not guarantee a reboot is unnecessary.

## Linux installation settings

Open **F9 → Options → Installation settings**. Save with **Shift+F9**.
Both settings default to **no** and apply to direct SSH and Linux RDAs.
Upgrade paired Linux agents with **P** to build 109 or later for removal previews and kept-back package handling.

| Setting | Global configuration | When enabled |
| --- | --- | --- |
| APT allow removals | `apt_allow_removals=yes` | Permit APT to remove conflicting packages needed to complete the selected upgrades. This can remove software or services outside the selection. |
| Allow partial repos | `allow_partial_repositories=yes` | After a refresh fails, retry using working repositories. The yellow **WARN partial repos** means some updates may be missing, even if the pending count is zero. |

Review the APT transaction on a test host before permitting removals. The option
lifts WU-FU's removal veto. WU-FU still requests exact versions, respects
APT holds and does not request removal of essential packages or automatic cleanup.
DNF's removal policy is unchanged.

Partial mode uses fresh, isolated APT indexes for the retry and transaction.
For DNF and DNF5 it restricts the retry and transaction to repositories that
supplied package metadata after refresh. No system repository settings are
changed. If there are no usable sources the operation fails. Authentication,
signature and dependency checks still apply. An unprivileged SSH scan of
cached APT indexes cannot perform a refresh or determine repository health.

Highlight the host and press **F3** to see failed repositories and recognized
reasons, including HTTP status, DNS, TLS and signing errors. The controller
also writes these warnings to the update and per-host logs. APT URLs show
the origin and known distribution paths. DNF usually reports a repository ID.
If the package manager only reports a generic failure, details can be limited.
Read **F2 → View RDA log** on a paired host for additional diagnostics.
Repair it and rescan for full coverage. A fresh host job can install the
available updates. A queued exact selection still requires every selected
version to be available, so rescan and revise it if a package disappears.

## Install packages

Assess or scan each SSH endpoint and verify its key first. Confirm the
login can run the package manager and, if requested, schedule a restart.
An elevation check with `id` alone cannot establish those permissions.

| Where | F5 adds to JOB | F6 adds to HOLD |
| --- | --- | --- |
| Host tree | Scan marked hosts and install all eligible offers | Stage those hosts for a fresh scan later |
| Package review | Install the marked versions, or the highlight with no marks | Stage those exact versions for later |

Hold **Shift** with either shortcut to permit reboots. Use **F7** to review
the queue, **Tab** to move an unstarted item between JOB and HOLD, **R** to
change its reboot permission and **F8** to pause or resume dispatch.
Windows and Linux share the parallel worker limit and serial restart queue.
An active package transaction continues when dispatch is paused.

Before installation WU-FU refreshes metadata and checks the requested
package names, architectures and versions. A missing, changed or held
candidate stops that transaction. Exact selections stay fixed. Only
automatic jobs can pick up new offers during configured follow-up passes.
For interactive APT jobs, the queue confirmation authorizes a fresh check.
Once the worker knows the exact selection, it simulates the transaction.
If packages would be removed, a second dialog lists them before installation.
Use **PgDn** and **PgUp** to review the list. Only the affected worker waits.
**Esc** stops this host's installation. With **APT allow removals** off,
press **F** on the last page to approve just the displayed removals for this
host and pass. The setting stays off. When enabled, use **Y** instead.
WU-FU repeats the simulation and stops if
the list changes. Simulations do not lock the package database between calls.
Scheduled runs have no dialog and follow the configured removal policy.

If APT reports a dependency conflict, WU-FU simulates an upgrade with new
dependencies allowed and removals blocked. It checks the remaining selection
again and requests only matching names, architectures and exact versions.
An upgrade count from the scan can exceed what APT can install together.
**KEPT** marks deferred versions in the review. The logs and history record
them as skipped. They stay in saved exact plans and are excluded from automatic
retries in this run. If every selected version is deferred, WU-FU skips the
installation and reboot. A new scan lets you retry after fixing dependencies.
Database locks, failed simulations of the safe upgrade and missing exact
versions still stop the transaction.

APT keeps local configuration files on conffile conflicts and disallows
package removal by default. DNF uses versioned upgrade requests. Both package managers
can change required dependencies and restart services. Test one host first.

During installation, the host tree and **F7** show the current package
and action when the package manager reports them. The update log records
the phase percentage and the overall percentage. APT supplies download
and dpkg status. DNF reports transaction steps, which can include
dependencies, cleanup and verification. DNF5 can also report progress
within a step. The counters may cover more steps than the selected packages.

When WU-FU detects a download phase it gives downloads and installation
half the progress range each. Otherwise installation uses the whole range.
Progress never moves backward within a pass. If a package manager is quiet,
WU-FU keeps the latest reading or shows **RUN** until a reading arrives.
**100%** requires successful version verification and a rescan. Reboot
progress is tracked separately.

WU-FU checks selected versions in the package database and rescans. An
interrupted direct SSH installation is verified on recovery without issuing
another install command. A paired agent also saves the operation ID, selected
versions and final result. Resume checks the matching receipt. If the agent
itself stopped mid-transaction, inspect the package logs and rescan before
retrying. The agent never replays an interrupted installation on startup.

### Check and repair dpkg and initrd

On APT hosts, WU-FU runs a single versioned installation. APT progress uses
descriptor 3 so package scripts retain stderr. WU-FU checks `dpkg --audit`,
package states and initrd files during assessment, during scans, after
installation and before scheduling a restart.
Unfinished configuration, an unreadable audit, a broken `initrd.img` link
or a missing or empty initrd for a packaged versioned kernel under `/boot`
blocks even an always-restart job. The checks cover existing kernels too.
They cannot certify that an image will boot. DNF uses its own output stream
and package checks.

The host tree shows **DPKG**, **INITRD** or **DPKG + INITRD** in red.
Use **/ → Failed / unreachable** to find affected hosts and **F3** for package names and
missing image paths. A scan still lists available updates. A warning keeps
the scan from authorizing installation even when the update count is zero.
**APT CHECK UNKNOWN** means the checks could not complete. On direct SSH
hosts without elevation, WU-FU runs the read-only checks as the login user.
Retry with elevation if access is insufficient. A busy agent can defer
assessment until it is idle. Check the controller and per-host logs, or
**F2 → View RDA log** on a paired machine. A clean rescan clears the flag.

1. Upgrade a paired Linux RDA with **P** to 0.2.13 build 116 or later for
   initrd repair. Direct SSH recovery requires root or elevation.
2. With the queue idle, highlight an assessed APT host. Choose **F2 →
   Check / repair dpkg or initrd**. This checks only the highlighted host, even
   when other hosts are marked.
3. If configuration is pending, **Y** runs `dpkg --force-confold --configure -a`
   noninteractively for **all** pending packages, including dependencies and
   packages outside the original selection. Scripts can restart services.
   **Esc** cancels. WU-FU never requests a reboot as part of this action.
4. With a clean dpkg audit, a separate **Y** confirmation offers to repair
   missing or empty initrd images and broken links, then run `update-grub`.
   This also works when no packages need configuration. **Esc** leaves
   boot files alone. Check your backups and access to a recovery console first.
5. WU-FU repeats the health checks and starts a fresh scan after the repair.
   If the connection drops, check the host again before retrying.

The repair targets Debian-style systems with initramfs-tools and GRUB.
It checks for a separate `/boot` mount listed in `/etc/fstab` and uses
`update-initramfs` only for installed kernels with a kernel file and modules.
It leaves nonempty images alone. If a link is still broken after generation,
WU-FU matches `/initrd.img` to `/vmlinuz` or `/boot/initrd.img` to
`/boot/vmlinuz`. An unverified target requires manual inspection.

If a repair stops before GRUB refresh succeeds, the directory
`/boot/.wu-fu-grub-pending` keeps the **INITRD** warning and restart block
active. Resolve the cause and repeat the same F2 action. It can retry GRUB
alone. This action never installs a bootloader or schedules a restart.

Recognized failures include the package or hook and its exit status when
available. See the [host and agent logs](operations.md). The controller
filters script output that may contain credentials.

### Linux restarts

The default restart policy requires a positive reboot signal. With the
always-restart policy, a successful installation can reboot even when the
signal is absent. **B** requests a pending restart only. The controller
uses `shutdown -r +1` and waits for pinned SSH or the paired RDA, a new Linux boot ID and
a successful rescan before releasing the restart slot. A recovered restart
waits for verification without issuing the command again. The same timeout,
retry interval and failure threshold apply to Windows and Linux.

## Configuration

```ini
[host:WEB01]
address=web01.example.test
management=ssh
credential=web-key
port=22
elevation=sudo
elevation_credential=web-sudo
key_passphrase_credential=web-key-passphrase

[host:DB01]
address=192.0.2.20
management=ssh
credential=db-password
elevation=su
elevation_credential=db-root
```

All credential values are **names** in Windows Credential Manager. The login
entry supplies the username and password or private key. Only the password
part of a separate passphrase or elevation entry is used. Omit unused entries.

| Elevation | What assessment checks |
| --- | --- |
| `none` (default) | Read inventory as the login user and report its effective UID. |
| `sudo` | Check whether sudo can run `/usr/bin/id -u` without prompting. If a password is needed, use the elevation credential or the SSH login password. A key login needs a separate password in that case. |
| `su` | Check root access through `su -` with the root password in `elevation_credential`. |

An existing root login needs no elevation. The privilege check must return UID
zero. It verifies access to that check only. Inventory runs as the login user.
A policy requiring an interactive terminal or a second authentication factor
can prevent assessment. WU-FU does not change server policy.

## Unattended assessment

After verifying the pin interactively, run under the same Windows account.

```powershell
.\wu-fu.exe --config .\wu-fu.conf --host WEB01 --assess
.\wu-fu.exe --config .\wu-fu.conf --host WEB01 --scan
```

Unknown keys, key changes, missing credentials and failed elevation produce
an issue and a nonzero exit code. Connection attempts use a 12-second timeout,
inventory commands 10 seconds and the overall assessment 45 seconds. Package
queries have a five-minute command limit and a six-minute total limit. Reassess
after an interruption. Check the update log under
`%LOCALAPPDATA%\wu-fu\logs` for the outcome.

### Diagnosing package failures

Check the [per-host log](operations.md#update-logs) for the transport, timestamp
and installation operation ID. For **Linux RDA (mTLS)**, upgrade the paired
agent if needed and choose **F2 → View RDA log**.
The viewer reads the agent log over the existing secure connection. Press
**F5** for newer entries or **Tab** for the previous file. No SSH login is
needed. Save relevant logs before uninstalling an old test build.

If you have shell access, you can also look up the matching ID on the host.

```sh
sudo grep -F 'op=<operation-id>' /var/lib/wu-fu-rda/rda.log
```

The agent records the exact package requests, progress, selected error
messages, exit status and verification of each requested version. With
build 106 or later, an **APT index refresh** failure means the agent
stopped while updating repository metadata. Look for the first **Err:**,
**W:** or **E:** entry and the lines that follow. A repository access
error can explain a later message about a missing or unsigned Release file.
Use **S** to repeat the scan after correcting the source.

The normal status message uses a short failure category. The log viewer
can also show the repository host, distribution, HTTP response or signing
key ID. The agent filters URL credentials, query strings, unrecognized
paths and authentication headers before writing the log. Review it for
private information before sharing. Upgrading cannot recover text omitted
from older entries.

An APT exit of 100 means the command failed. A count of 0/11 means none
of those eleven exact versions verified as installed. Other packages or
dependencies may have changed. Check the first error before the exit line
and rescan before retrying. Direct SSH jobs and older agents have no RDA
transaction log for the attempt. Check `/var/log/apt/term.log`, `/var/log/apt/history.log`
and `/var/log/dpkg.log` if available, or the DNF logs on RPM hosts.
An early failure can occur before the package manager writes any of these logs.
