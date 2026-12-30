# WU-FU roadmap

The 0.1 series is feature complete. Later milestones describe planned
work. The [module guide](CONTRIBUTING.md#adding-a-module) covers the current implementation.

## 0.1 — Windows Update management

- Discover Active Directory computers by OU and manage Windows RDAs.
- Scan and install updates, coordinate reboots and verify domain controller health.
- Create optional System Restore points on supported Windows clients.
- Save, schedule and resume plans. Keep run history and send email reports.
- Edit waiting JOB and HOLD entries in one queue. Move or delete multiple
  marked updates. Optionally remove the paired RDA after a successful job.
- Manage separate Windows and SMTP accounts and store SSH passwords or
  private keys in Windows Credential Manager for the future Linux provider.

## 0.2.0 — Signed agent upgrades

- Verify release manifests with overlapping public keys.
- Upgrade paired Windows agents over the authenticated RDA connection.

## Later in 0.2 — Linux support

- Connect over SSH without an agent. Support SSH keys or credentials referenced
  in Windows Credential Manager, with `sudo` or `su -` for privilege elevation.
- Start with APT on Debian and Ubuntu and DNF/YUM on RHEL-compatible systems.
  Add Zypper later.
- Detect the distribution and kernel version, determine whether a reboot is
  needed and verify the host after it restarts.
- Allow Windows and Linux hosts in the same plan, history and reports.

## 0.3 — Package caching and Hyper-V integration

### Modular package cache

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

### Hyper-V integration\*

\* **The host hypervisor is a separate provider.** Hyper-V is the first
implementation. A future Proxmox provider should use the same orchestration
interface. The guest OS and its update method are independent of the hypervisor.

- Discover Hyper-V hosts and guests. Normalize VM names and AD computer names
  to suggest matches. Require confirmation for ambiguous matches.
- Allow manual mapping in `wu-fu.conf` and the host details screen. Persist
  the hypervisor connection and the provider's guest identifier. For Hyper-V,
  use the VM GUID so a rename preserves the association.
- Create production checkpoints before updates. Make retention, cleanup and
  the action on checkpoint failure configurable.

## 0.4 — Application and service health

- Check IIS sites and application pools, SQL Server connectivity and database
  availability, and Exchange services and database health.
- Check SSH, Windows services, systemd units, HTTP/HTTPS endpoints and TCP ports.
- Record a baseline during assessment and verify health after reboot. Support
  configurable timeouts and failure policies for each check.

## Provider responsibilities

Keep the orchestrator, TUI, recovery, history and reporting shared. A host
can combine providers according to its OS, infrastructure and workloads.

| Provider | Responsibility | Examples |
| --- | --- | --- |
| Update | Scan, install and request reboots | Windows RDA, Linux SSH |
| Cache | Identify reusable package downloads and serve them from the controller | Windows Update, APT, DNF/YUM |
| Hypervisor | Discover hosts and guests, resolve guest identity and perform VM operations | Hyper-V, later Proxmox |
| Protection | Apply pre-update protection and retention policies, calling the hypervisor provider for VM operations | Windows System Restore, VM checkpoints or snapshots |
| Health | Assess services before updates and verify recovery afterward | AD, DNS, IIS, SQL Server, Exchange, SSH |

For example, a Linux guest on Hyper-V can receive updates over SSH, use a
production checkpoint for protection and pass an HTTPS check before the
orchestrator proceeds to the next reboot.
