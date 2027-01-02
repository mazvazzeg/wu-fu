# Provider architecture and managed targets

[Roadmap](../ROADMAP.md) · [Current module guide](../CONTRIBUTING.md#adding-a-module)

**Implemented in 0.2.12** — SSH, the Linux x64 RDA and the APT/DNF providers.
The [Linux guide](ssh.md) covers setup and operations. The provider registry,
relationship graph and WSL2 integration below are proposals for 0.3.0.

An operator should be able to select a workload, see where it runs and
answer **what else will be affected if I restart this machine?** The same
target, selection and job history should follow the operator across views.

## SSH in 0.2.x

The controller already supports the following SSH workflow. Use this checklist
to verify it when moving the transport into the proposed provider registry.

1. Configure a named host with a DNS name or IP, port (default 22), credential
   reference and elevation mode. Keep passwords and private keys out of
   configuration, process arguments, receipts, reports and logs.
2. Check the SSH host key before authenticating. Show the endpoint, algorithm
   and SHA-256 fingerprint on first contact. Allow an interactive operator to
   verify and save it. Unattended sessions require an existing trusted key.
   Stop on a changed key and require explicit review before replacing it.
   Keep SSH trust records separate from RDA certificate pins.
3. Authenticate using a password or private key. Check effective privileges
   using direct access, `sudo` or `su -`. Support passwordless sudo and a
   separate elevation credential. A missing credential must produce an
   actionable failure without leaving a background job waiting at a prompt.
4. Return the OS, kernel, architecture, uptime, effective privilege and
   available package managers. Report connection and assessment progress
   through the existing TUI, event log and host details. Assessment leaves
   installed packages unchanged.
5. Exercise both authentication methods against a disposable Linux host.
   Test nonstandard ports, failed elevation, first contact, changed keys,
   timeout, cancellation and reconnection. Verify that unattended errors
   finish without prompts and that logs contain no secrets.

The transport owns the connection, standard streams, exit status, timeout and
cancellation. Package operations belong to the update provider. A disconnected
session alone cannot establish whether a remote operation finished.

## Provider boundaries

Today the controller selects a single built-in `IUpdateModule`. Its
`Target.GroupPath` describes one route through the inventory tree. Introduce
a registry that resolves capabilities per target. Start by adapting the
existing AD, local Windows and paired RDA paths. Keep providers compiled
into the self-contained binaries. Configuration selects registered names
and supplies data. It cannot load DLLs or provide arbitrary commands.

| Proposed interface | Owns | Examples |
| --- | --- | --- |
| `IDiscoveryProvider` | Inventory observations, identifiers and relationships | AD, static hosts, WSL2 |
| `ITransportProvider` | Authenticated operations and progress delivery | Local Windows, RDA, SSH, WSL |
| `IPrivilegeProvider` | Privilege checks and elevation in a supported session | Direct, sudo, su |
| `IHostingProvider` | Child discovery, placement, lifecycle and restart scope | WSL2, Hyper-V, Docker, Proxmox |
| `IUpdateProvider` | Scan, resolve, install and verify approved changes | WUA, APT, DNF, OCI images |
| `IProtectionProvider` | Pre-update protection, retention and recovery options | System Restore, VM checkpoints |
| `IHealthProvider` | Baseline and post-change checks | AD, DNS, systemd, HTTP |

One plugin can implement several interfaces. For example, WSL can discover
distributions, start them and run package operations in them. APT should
receive the same operation contract over WSL and SSH. An RDA continues to
expose its specific operations over the paired channel.

The core owns target identity, policy, approvals, scheduling, recovery,
history, reports and presentation. **F2** exposes only actions the selected
targets support in their current state. Unsupported operations should say
why they are unavailable in target details.

## Inventory and relationships

Store one record per target and keep relationships as separate typed edges.
Render views from this graph. The following example includes future providers.

```text
Infrastructure                     OS / image        Provider     Status
├─ WINADMIN                        Windows 11        Local        2 pending
│  ├─ Ubuntu-24.04                 Ubuntu 24.04      WSL2/APT    18 pending
│  └─ Fedora                       Fedora            WSL2/DNF    Stopped
└─ HV01                            Windows Server    Hyper-V      Restart pending
   ├─ DC01                         Windows Server    RDA          Healthy
   └─ DOCKER01                     Debian            SSH/APT      4 pending
      └─ monitoring                                  Compose
         ├─ grafana                grafana:12        Docker       New image
         └─ prometheus             prometheus:v3     Docker       Current
```

**F3** on `grafana` should show the full hosting path
`HV01 > DOCKER01 > monitoring > grafana`, even in a flat or filtered view.
On `HV01`, show affected descendants, active jobs, dependencies, health,
available protection and the last successful discovery time.

| Relationship | Example | Scheduling effect |
| --- | --- | --- |
| Hosted by | Linux VM on HV01, distribution on WINADMIN | Parent maintenance can interrupt descendants |
| Runs inside | Service in a Compose project on DOCKER01 | Service replacement has a narrower scope than a host reboot |
| Member of | Computer in an OU or custom group | Selection and display only |
| Depends on | Web application needs a database | Check availability and coordinate recovery order |
| Managed through | Distribution reached through its Windows owner session | Work waits for management access |
| Protected by | VM mapped to a checkpoint provider | Apply configured protection policy before installation |

- Persist a stable internal target ID. Bind provider identifiers to it and
  record the source and freshness of each observation. Names and IP addresses
  are display and connection data. Use a VM GUID for Hyper-V matching and
  scope WSL identity to the Windows host, owner and distribution registration.
  Confirm ambiguous matches and flag a replaced registration for review.
- A VM migration changes its hosting relationship while preserving history.
  Reject containment cycles. Detect circular service dependencies and show
  the conflict before dispatching affected restarts.
- Support **Directory**, **Infrastructure**, **Groups**, **Operating system**,
  **Flat** and **Dependencies** views. Start with Infrastructure alongside
  the existing directory and groups. Share marks, status and history by ID.
  Deduplicate the same requested operation across views while preserving
  intentionally separate jobs and exact package selections.
- **Space** on a managed target marks that target alone. On a group it marks
  descendants. **Shift+Space** on a host includes its descendants. Preserve
  the existing filter rules for actions and show the final target count.
  **Left/Right** collapse or expand the tree. **Enter** reviews updates.

## WSL2 as the first hosting provider

Discover local WSL2 distributions for the current Windows user. Show the
owner, distribution name, WSL version and running state. Enumerate stopped
distributions without launching them. Starting one for assessment or updates
requires explicit policy or approval. Exclude application-managed distributions
such as Docker Desktop's internal environments by default.

WSL registrations belong to Windows users. A LocalSystem RDA cannot assume
that its inventory represents the interactive user's distributions. Treat
an unavailable owner session as unavailable inventory. Defer remote WSL
management until a user-context design has been tested. See Microsoft's
[WSL account guidance](https://learn.microsoft.com/en-us/windows/wsl/setup/environment)
and [distribution lifecycle commands](https://learn.microsoft.com/en-us/windows/wsl/basic-commands).

Keep Windows updates, WSL runtime and kernel servicing, and distribution
packages separate. A distribution restart affects one distribution. A WSL
shutdown affects every distribution sharing that environment. A Windows
reboot affects the whole host. Approval for a narrower action never
authorizes a broader one.

## Package transactions

Version 0.2.3 covers scanning, review, installation and restarts over SSH.
`PackageProviders` selects an `IPackageProvider` from the detected tools.
Each provider requests fixed operations through `RunPackageQuery` and parses
the results. The SSH adapter owns authentication and execution. The queue
uses stable package identities derived from the provider, name, architecture
and candidate version. Dispatch resolves those identities against fresh
metadata. Recovery verifies installed versions and never repeats an uncertain
transaction. WSL2 transport remains future work.

Version 0.2.5 adds an optional systemd service. Deployment uses the verified SSH
endpoint. A separate Linux agent pin binds that endpoint to the controller's
mutual TLS transport. The local package runner shares the providers and progress
parsers with SSH. The service records one durable installation receipt and
continues independently of the connection. Reconnecting clients query the saved
operation ID and ordered package identities. The controller retains ownership
of the serial reboot queue.

Since 0.2.6 an operator can also register a Linux RDA directly by verifying
both fingerprints. The controller indexes the pairing by address and SSH
port even when no SSH login exists. A renewal keeps the original queue
binding and stages the proposed server pin before activation. The agent
persists its active identity and staged change together. After a disconnect
the controller probes the two recorded pins. Controller key handoff uses the
same journal as Windows. A proposed controller can only activate its own key.
The encrypted controller archive carries both kinds of pairing and any
incomplete handoff.

The current providers detect APT, DNF and DNF5. Both the SSH and Linux RDA
paths use them. The following design goals apply to future providers and
extensions, including WSL2, APK, YUM, Zypper and BSD-specific providers.

1. **Scan** and return installed and candidate versions, architecture,
   repository, download size, holds, classification and reboot status when
   known. Expose unknown values explicitly.
2. **Resolve** the transaction and distinguish requested packages from extra
   dependencies, removals and replacements. Show disk requirements. Respect
   holds and block unapproved removals, downgrades and distribution upgrades.
   A saved exact plan must stop for review if approved versions are unavailable
   or the transaction expands beyond its authorization.
3. **Install** under a transaction ID. Report phase, package, counts and bytes
   where available. Keep overall progress monotonic and show activity with
   elapsed time when a percentage would be misleading.
4. **Verify** actual installed versions and package database health. Persist
   results per package and a restart state of required, unnecessary or unknown.
   Include before/after versions, downtime and failures in shared reports.
5. **Recover** after disconnect or controller restart by checking the host's
   receipt, live transaction and installed state. Reattach to active work.
   If the outcome is uncertain, block duplicate installation and parent
   restarts until reconciled.

A future Docker provider should track a Compose service by host, project
and service identity across container replacement. Review image digests,
recreate the approved service and verify health. Treat persistent data
recovery separately from reverting an image.

## Queue and restart safety

Reuse the [JOB and HOLD queue](queues.md) and [serial restart policy](restarts.md).
Compute impact across all descendants and dependencies, including collapsed,
unmarked and filtered targets. Show affected workloads, critical services,
active transactions and stale or missing discovery data before approval.

- Allow independent installations up to the worker limit. Reserve the affected
  scope before dispatching a disruptive operation so a child job cannot start
  between the impact check and the restart.
- Wait for active child transactions. Block new child work while a parent is
  restarting. Recheck placement and health before dispatch. If the affected
  scope has grown or cannot be verified, pause and request review.
- When a permitted Windows reboot covers pending distribution restarts,
  finish package work first and avoid redundant restarts. Recheck the parent
  and then affected children against the assessment baseline. Keep deferred
  checks visible when the owner session is unavailable.
- Apply the configured failure threshold. Delay optional RDA removal until
  dependent checks and recovery operations have finished.

## Acceptance scenarios

| Test for 0.3.0 | Expected result |
| --- | --- |
| Discover running Ubuntu and stopped Fedora under one Windows host | Both appear in the tree. Fedora stays stopped. |
| Scan an APT target over SSH and another over WSL2, then repeat with DNF | Both transports use the same provider for each package manager and return comparable review data. |
| Mark a VM in two views and switch to a filtered tree | One target remains marked and the same requested job is queued once. |
| Simulate Hyper-V → Linux VM → Compose project → service | F3 shows the full hosting path. Restart impact includes hidden descendants without authorizing updates on them. |
| Queue a Windows reboot while a WSL transaction is active | The reboot waits. Once reserved, the host accepts no new child work until recovery. |
| Interrupt an exact package plan and restart WU-FU | Confirmed installs stay complete. A running transaction is reattached and an uncertain result is flagged. |
| Run a Windows-only regression plan | Existing AD deployment, pinned agents, DC health gates, saved plans and reporting still work. |
