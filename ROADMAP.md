# WU-FU roadmap

**Released in 0.2.12** — A Windows x64 controller manages Windows and
Linux hosts together. APT, DNF and DNF5 updates work over direct SSH
or the optional Linux x64 RDA. See the [Linux guide](docs/ssh.md) for
requirements, deployment, package review and recovery.

**Next in 0.3.0** — Bring local WSL2 distributions into the same inventory,
show how targets relate to each other and reuse the existing package providers.

See the [architecture and implementation plan](docs/architecture.md) for the
proposed interfaces, relationship model, scheduling rules and acceptance tests.
The [module guide](CONTRIBUTING.md#adding-a-module) describes today's code.
Milestones after 0.3.0 are provisional.

## 0.1 — Windows Update management

- Discover Active Directory computers by OU and manage Windows RDAs.
- Scan and install updates, coordinate reboots and verify domain controller health.
- Create optional System Restore points on supported Windows clients.
- Save, schedule and resume plans. Keep run history and send email reports.
- Edit waiting JOB and HOLD entries in one queue. Move or delete multiple
  marked updates. Optionally remove the paired RDA after a successful job.
- Manage separate Windows and SMTP accounts and store SSH passwords or
  private keys in Windows Credential Manager.

## 0.2.0 — Signed agent upgrades

- Verify release manifests with overlapping public keys.
- Upgrade paired Windows agents over the authenticated RDA connection.

## 0.2.1 — Manual RDA installation

- Select the firewall profile from the route to the controller at install time.
  Allow explicit profiles and preserve the selected scope on upgrade.

## 0.2.2 — SSH transport and assessment

- [Connect to a configured Linux host](docs/ssh.md) by name or IP and configurable port.
  Use an SSH password or private key from Windows Credential Manager.
- Verify and pin the server identity. Support direct privileged access,
  `sudo` and `su -`, including a separate elevation credential.
- [Assess hosts](docs/architecture.md#ssh-in-02x) in the TUI. Check the SSH
  fingerprint, OS, privileges and available package managers.

## 0.2.3 — Linux updates over SSH

- Scan and review APT and DNF offers, queue all or exact versions and verify installations.
- Use the shared worker pool and verify Linux restarts one host at a time.

## 0.2.4 — .NET 10

- Move the controller and Windows RDA from .NET 8 to .NET 10. Keep both
  self-contained. The Linux RDA also bundles .NET 10.

## 0.2.5 — Linux RDA

- Optional SSH deployment to x64 glibc hosts with systemd. Use mutual TLS for updates and preserve the last installation receipt.

## 0.2.6 — Linux RDA enrollment and certificates

- Install and register an agent without SSH. Support controller-scoped UFW and firewalld rules.
- Renew Linux agent certificates, rotate controller identities and preserve Linux pairings in encrypted backups.
- Other init systems remain a future consideration.

## 0.2.7 — Signed Linux RDA upgrades

- Upgrade paired Linux agents over the existing mutual TLS connection.
- Add [per-host and agent logs](docs/operations.md#update-logs), remote log
  viewing, repository diagnostics, APT removal previews and kept-back reasons.
- Install the service and its upgrade helper under [the executable tree](docs/ssh.md#linux-rda-files-and-selinux) for SELinux hosts.

## 0.2.8–0.2.12 — Batch removal and Linux release

- Confirm **U** once for marked hosts. Use SSH with root access for Linux
  removal, including recovery from a failed first service start.
- Ship the controller, Windows agent and Linux x64 agent in one portable
  release with a signed checksum manifest. See the [release notes](CHANGELOG.md#0212).

## 0.3.0 — Shared inventory and WSL2

1. Register built-in providers by capability. Preserve the existing Windows
   workflows while supporting multiple providers in one inventory.
2. Identify each managed target once. Show its relationships in a nested
   infrastructure tree alongside directory and group views.
3. Discover local WSL2 distributions under their owning Windows account.
   Show stopped distributions without starting them during discovery.
4. Reuse the APT and DNF providers over WSL2 and the 0.2.x SSH transport.
5. Coordinate parent and child operations in the shared queue. Review
   restart impact and recover interrupted transactions from receipts.

The [0.3.0 acceptance scenarios](docs/architecture.md#acceptance-scenarios)
define the first end-to-end milestone.

## 0.4 — Broader Linux operations

- Expand tested distributions and SSH deployment scenarios. Harden unattended
  mixed Windows and Linux plans, recovery and post-reboot checks.
- Evaluate remote WSL2 management in the distribution owner's Windows session.
- Consider YUM, Zypper, APK and later FreeBSD and OpenBSD providers separately.

## 0.5 — Hyper-V and guest protection

- Discover Hyper-V hosts and guests. Normalize VM names and AD computer names
  to suggest matches. Require confirmation for ambiguous matches.
- Allow manual mapping in `wu-fu.conf` and the host details screen. Persist
  the hypervisor connection and the provider's guest identifier. For Hyper-V,
  use the VM GUID so a rename preserves the association.
- Create production checkpoints before updates. Make retention, cleanup and
  the action on checkpoint failure configurable.

## 0.6 — Docker and Compose

- Discover Docker hosts, Compose projects and services. Show the complete
  hosting path from a hypervisor through a Linux VM to an individual service.
- Compare image digests, review replacements, recreate approved services and
  verify health. Keep image replacement separate from guest package updates.

## 0.7 — Proxmox

- Reuse the hosting and protection interfaces for QEMU guests and LXC
  containers. Track guest placement changes and expose available snapshot
  operations for each target.

## 0.8 — Application and service health

- Check IIS sites and application pools, SQL Server connectivity and database
  availability, and Exchange services and database health.
- Check SSH, Windows services, systemd units, HTTP/HTTPS endpoints and TCP ports.
- Record a baseline during assessment and verify health after reboot. Support
  configurable timeouts and failure policies for each check.

## 0.9 — Modular package cache

Run an optional HTTP cache on the controller. Let each update provider use
the cache independently. Share disk storage, byte-range handling, concurrent
download deduplication, eviction and bandwidth reporting across modules.

| Proposed module | Scope |
| --- | --- |
| `cache/wu` | Cache eligible HTTP downloads from approved Microsoft update hosts. First verify which downloads reach the proxy through WU-FU's session settings, including when Delivery Optimization is active. |
| `cache/apt` | Use APT's HTTP proxy settings for Debian and Ubuntu package downloads. |
| `cache/rpm` | Use DNF or YUM HTTP proxy settings for RPM downloads on RHEL-compatible systems. |

Each module decides which URLs are eligible and when a cached file can be
reused. Keep metadata requests uncached, leave HTTPS traffic encrypted and
preserve the client's signature and integrity checks. Start with a two-host
pilot for each module to measure how many bytes the second host can reuse.
