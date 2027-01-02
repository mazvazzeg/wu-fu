# Scanning and installing updates

[WU-FU](../README.md) · [Configuration sample](../wu-fu.conf.SAMPLE) · [Security](../SECURITY.md)

- [Update sources, proxies and installation](#update-sources-proxies-and-installation)
- [System restore points](#system-restore-points)
- [Installing updates](#installing-updates)
- [Automatically installing new offers](#automatically-installing-new-offers)
- [Reoffered updates](#reoffered-updates)

## Update sources, proxies and installation

Scanning keeps the OU tree, focus and marks intact. Completed rows show pending
updates and whether Windows Update needs a restart. Folded groups summarize
scanned hosts, pending updates and computers needing a reboot. Highlight a
completed computer and press **Enter** to review its updates, even while other
hosts are scanning. **Esc** returns to the tree. **F3** shows status or errors.

The tree and live queue show **Windows version** and **RDA version** beside
the host. A suffix of **AD** marks the [directory version](https://learn.microsoft.com/en-us/windows/win32/adschema/a-operatingsystemversion),
which can be stale or omit the patch revision. A dash means unknown.
Assessment, deployment and scanning refresh the versions over the authenticated
connection. RDA build 30 and later report the Windows build and, when available,
its update revision. Post-reboot verification refreshes the values again.
The controller reads its own Windows build locally.

**Windows / build** shows a short release and the build with its revision,
such as `2019 17763.8123`, `2022 20348.4529` or `W11 24H2 26100.12345`.
RDA build 31 and later report the release directly. Older agents can use
a matching AD product name. WU-FU leaves out the release when the family
is unknown because [Windows Server](https://learn.microsoft.com/en-us/windows/release-health/windows-server-release-info),
[Windows 10](https://learn.microsoft.com/en-us/windows/release-health/release-information)
and [Windows 11](https://learn.microsoft.com/en-us/windows/release-health/windows11-release-information)
can share build numbers. **F3** shows the full version, for example
`10.0.17763.8123`, plus the AD OS name when available.
**Yellow RDA versions** are older than the controller's bundled RDA.
Use **P** to upgrade marked hosts. Very narrow windows hide version columns
to leave room for progress and status.

The **Progress** column in the tree and live queue is blank for untouched hosts.
**WAIT** means queued, including a host waiting for its turn to reboot.
**RUN** means work is active without a numeric estimate, such as a scan,
restart or health check. **DONE** marks completion,
**FAIL** a failed job and **SKIP** skipped or deferred work.

Windows Update reports download and installation separately. WU-FU gives
download 0–50% and installation 50–100%. For example, 20% through installation
means 60% through a batch that needed downloading. If everything in the batch
is cached, installation uses 0–100%. Separate batches for exclusive updates
share the current pass in proportion to their update counts. An intermediate
restart preserves progress through the selection. A new automatic pass for
newly discovered offers has its own percentage. These are estimates of work,
not elapsed time. **Status** shows the current package percentage. Logs include
the package, phase and combined percentages.

During a run, a group tracks only its targeted hosts. A single target shows
the host's progress. Multi-host groups and the installation header give each
target equal weight and include work in progress. Finished jobs count as 100%
even when they failed. The group status also shows the numbers
finished, running and waiting, even when the OU is folded.

```ini
[global]
source=default
proxy=system
```

Use **F9 → Options → Installation settings → Update source** before **S**, `--online`, or `source=online` to explicitly request
[public Windows Update](https://learn.microsoft.com/en-us/previous-versions/windows/desktop/aa387280%28v%3Dvs.85%29)
even on a WSUS client. This selects Windows Update without registering the
broader Microsoft Update catalog. Machine policy is preserved. If Internet
updates are blocked, the request fails without retrying against WSUS.

`proxy=system` leaves WUA settings untouched. Use `proxy=proxy.example.test:8080`
or `--proxy proxy.example.test:8080` for a custom HTTP proxy (DNS name or
IPv4 and port, no credentials). This applies to the
[WUA session](https://learn.microsoft.com/en-us/windows/win32/api/wuapi/nf-wuapi-iupdatesession-get_webproxy)
on the local computer or RDA. It leaves WinHTTP defaults, controller-to-agent
connections and directory access alone. Windows may use separate transfer
services for downloads.

Enter shows the requested source, default Automatic Updates service, WSUS policy
endpoint, static system WinHTTP proxy and WUA session settings. Auto detection
does not identify the resolved proxy for a particular request. The controller
also prints this information in plain mode and appends results to
`%LOCALAPPDATA%\wu-fu\logs\updates-YYYYMMDD.log`.

### Update logs

Highlight a paired Windows or Linux computer and choose **F2 → View RDA log**.
You can also open it from update review while an install is running. The viewer
reads the highlighted computer only, regardless of which hosts are marked.
Remote viewing requires build 105 or later. Upgrade older Windows agents with
**P**. For Linux agents installed before build 111, [read the local log](ssh.md#diagnosing-package-failures)
before [removing and redeploying](ssh.md#uninstall-or-redeploy-a-linux-rda).

| Key | Action |
| --- | --- |
| Up / Down, PgUp / PgDn | Scroll through entries |
| Home / End | Jump to the oldest or newest entry in this file |
| F5 | Fetch a fresh snapshot and show its newest entries |
| Tab | Switch between the current log and the previous rotated file |
| Esc | Cancel the read or return to the previous screen |

The viewer uses the existing paired connection with mutual TLS. It requests
only the agent's own log, with no SSH or WinRM sign-in. The snapshot stays
in memory. The controller does not append remote log contents to its logs.
Read errors and common failure messages appear in yellow. Closing the viewer
leaves the host's jobs running.

The controller writes a daily log for all hosts at
`%LOCALAPPDATA%\wu-fu\logs\updates-YYYYMMDD.log`. To follow one computer, open
`%LOCALAPPDATA%\wu-fu\logs\hosts\updates-<host>-YYYYMMDD.log`. The filename
uses the lowercase inventory name. Long or unusual names use a hash.
Linux entries distinguish direct SSH from Linux RDA (mTLS) and include
the endpoint. Before build 104 the controller labeled both paths SSH.

On direct SSH hosts, use the controller's per-host log and the package
manager's own logs. The remote viewer requires a paired RDA.

On agents running build 104 or later, match the install's `op=` value
with the one in the controller log. Agent times are UTC. Controller times
include the local offset.

| Agent | Local log |
| --- | --- |
| Windows | `%ProgramFiles%\wu-fu-rda\rda.log` |
| Linux | `/var/lib/wu-fu-rda/rda.log` (root only) |

Agent logs include package progress, results and scheduled restarts.
Each agent rolls its log at 4 MiB, retains the previous file as `rda.log.1`
and removes both on uninstall. Copy relevant entries before removal.
See [Linux package diagnostics](ssh.md#diagnosing-package-failures) for APT and DNF.

### Comparing Windows Update results

When Windows Settings and WU-FU disagree, compare the machine name, check
time and source in **F3** with the Windows Settings screen. A scan first reads
the selected service's local WUA cache when available, then explicitly requests
a live search from that service. The default source still honors WSUS.
Both searches use [WUA's default pending filter](https://learn.microsoft.com/en-us/windows/win32/api/wuapi/nf-wuapi-iupdatesearcher-search).
The prior cache is a diagnostic snapshot and can differ from Settings.
Only the live result supplies install candidates. A zero result after positive
cached results appears in yellow. The log shows the WUA selector, result code,
prior and fresh counts, prior KBs for the first 100 cached offers and the live KBs.

## System restore points

Select **F9 → Options → Installation settings → System restore point** or set `restore_point` in
`[global]`. WU-FU requests one point on each target before downloading or
installing the first applicable selection. Scans, reboot-only runs, follow-up
passes and intermediate reboots do not request additional points.

| Value | Behavior |
| --- | --- |
| `off` | Default. No restore point requested. |
| `best_effort` | Attempt creation. Record a warning and continue if unavailable. |
| `required` | Block installation if a new point cannot be verified. This includes Windows Server and DCs. |

Enable System Protection on eligible Windows clients beforehand. WU-FU checks
for its own newly created point because Windows can report success when the
default 24-hour limit prevents creation. It leaves protection settings and
creation frequency unchanged. Review the result in History, the log or email.
See [Microsoft's System Restore documentation](https://learn.microsoft.com/en-us/windows/win32/sr/createrestorepoint-systemrestore)
for platform support and frequency limits. No automatic rollback is performed.

## Installing updates

After scanning, **Space** toggles the current entry and advances one row.
The cursor stays on the last row.
Use **F5** to install or **Shift+F5** to install and restart in either view.

* In the tree, **F5** queues a fresh scan and all eligible updates for the marked hosts.
  To use the last successful scans, choose **F2 → Scanned updates to JOB**.
  Hosts in multiple groups appear once. With no visible marks, the highlighted
  computer is the only target. A whole OU must be marked explicitly.
* In a computer's update review, mark one or more updates. With no marks,
  the highlighted update is used. Only this computer is affected. Cancelling
  confirmation keeps the marks. Leaving the review clears the update marks.

Review the hosts and any pinned revisions before pressing **Y** to confirm
or **Esc** to cancel. Local installation needs an elevated controller.
For exact revisions, each host rechecks applicability against its original source and proxy before
download. Newly offered updates are excluded by default. Switch sources by rescanning.
A pending reboot, incomplete scan or changed revision blocks that host's batch.
A batch supports up to 1,024
revisions per host. A failed installation may have applied some updates.
Rescan before retrying.

Set **Manual updates** under **F9 → Options → Installation settings** or
set `interactive_updates` in `[global]`. Save settings to retain menu changes.
The confirmation screen shows the policy and recovery preserves it.

| Value | Behaviour |
|---|---|
| `skip` (default) | Skip **MANUAL** packages that may prompt or lack license consent. Install the rest. |
| `abort` | Stop that host's batch at preflight if any selection is **MANUAL**, before accepting licenses or installing. |
| `force` | Try each potentially interactive installer separately in quiet mode. Look for **FORCED** in update review. |

**Accept update licenses** (`accept_eula=no` by default) is independent.
Enable it only if authorized to accept terms for selected updates, including
automatic passes and scheduled runs. Scans never accept licenses. Without
consent, a package needing license acceptance stays **MANUAL** even in
`force` mode. Under the default policy, **EULA** identifies an otherwise
silent installer whose license WU-FU is authorized to accept.

For a one-time override, mark updates in one host's review with **Space**. With no marks, the highlighted update is the target. Use **f**
to install without rebooting or **Shift+F** to apply the **Shift+F5** restart
policy. Both commands are also under **F9 → Updates** in review.

Ordinary updates in a mixed selection install normally. WU-FU tries each
potentially interactive installer separately. If prompted, **L** authorizes
license acceptance for the selected revisions only. Review the **FORCED**
labels, then press **Y** to start or **Esc** to cancel. Unmark any **INTERACTIVE**
updates before trying the rest. Held revisions stay excluded.

**Shift+F** continues the selection after verified intermediate restarts.
Neither force command adds new offers after a rescan, even when all updates
were marked. Your global settings and HOLD entries stay unchanged.

If Windows rejects quiet installation (`0x80242004`) or requires input
(`0x8024200A`), WU-FU records **INTERACTIVE** and the HRESULT in the log
and History, then continues with the remaining updates. Review that package
in Windows Update on the host. Automatic passes in this run skip the same
revision across restarts. A new run can retry it. A skipped-only batch
never requests a restart. Other installation failures still stop that batch.

WU-FU installs updates marked exclusive by Windows Update (including some
servicing stack updates) first, one at a time. After each one, it checks the
remaining confirmed revisions again before continuing. Ordinary updates install
together. **F5** stops at a required restart. Use **B** to finish the reboot
and then review what remains. **Shift+F5** automatically resumes as described below.

**F5** and **Shift+F5** both install on up to `parallel` computers at a time.
The tree shows download and installation progress from Windows Update. Press **F3**
on a computer to see the full message. Package names, reported percentages,
per-package outcomes, errors and restart status go to the daily update log.
Windows may report progress in jumps, and short jobs may only report completion.

**Shift+F5** sends only hosts due for a restart to a separate reboot queue,
including hosts that need an intermediate restart. The first ready host can restart
while other hosts are still installing. The header counts initial installs,
the active reboot sequence and queued reboots. Failed installs are excluded.
WU-FU handles one reboot sequence at a time and restarts the controller last.
After each intermediate restart,
it verifies the host, waits for DC health if applicable, and rescans using the
confirmed source and proxy. Only the remaining selected IDs and exact revisions
may install during that pass. Missing or changed selections, incomplete
scans or a failed continuation stop the restart queue. Each host keeps its
place through as many successful passes as needed. Keep the controller running
throughout remote operations.

**B** resolves "Restart and rescan first". Mark computers or OUs in the tree
or open a single computer with **Enter**, even with zero updates. Press **B**
then **Y** to confirm. Only hosts showing a pending reboot are eligible.
WU-FU rechecks the Windows Update reboot flag immediately before scheduling.
Remote hosts follow the same serial restart, health check and rescan sequence.
**B** never installs updates or resumes a stopped **F5** batch.

Each restart has a 60-second countdown. Save work first. Applications can block
the restart. The controller checks the pinned RDA, new agent instance and changed
Windows boot time for up to 45 minutes by default. For remote domain controllers, the
checks below must also pass before the rescan. By default the first failed
restart, verification or rescan defers the remaining restarts.

Some cumulative updates restart Windows several times. If the RDA reports
[shutdown in progress](https://learn.microsoft.com/en-us/windows/win32/debug/system-error-codes--1000-1299-)
(`0x8007045B`) during verification, WU-FU keeps the reboot queue paused and waits
for a new boot without sending another restart command. A changed boot invalidates
the previous health checks and scan. WU-FU rechecks the RDA, role, applicable DC
health and pending updates. Additional restarts share a single retry window
controlled by `restart_timeout_minutes` and `retry_interval_seconds`.

Remote **Shift+F5** restart authorization applies once per completed pass and expires
after 24 hours, a new installation or a changed Windows boot. Allow up to three hours for
each remote install and initial rescan. Quitting stops the queue but cannot cancel
work already sent to a computer, including a scheduled restart. Verify the target
before retrying.

The controller PC always restarts last. An **intermediate local restart** or
a local restart with automatic follow-up installs or **Remove completed** enabled creates
the elevated Task Scheduler entry `WU-FU local update continuation` for the
same administrator. Sign back in within 24 hours to resume. No password is saved.
The task uses a hash-verified controller copy cached under
`%ProgramFiles%\WU-FU Resume` with administrator and SYSTEM access. It checks
the new boot, consumes the saved selection once, waits for local DC health
when applicable, then rescans and continues. A later intermediate restart
creates a fresh task. If task creation fails the restart is stopped.
Local **B** and the final local restart with follow-up installs disabled end the
controller session. Check that PC and rescan after signing back in.

## Automatically installing new offers

Use **F9 → Options → Installation settings → Install new offers** and **Max install passes**. Select
**Save settings** to keep the change. The equivalent settings in `wu-fu.conf` are

```ini
[global]
auto_rescan=yes
max_passes=3
```

By default `auto_rescan=no`. Enabling it authorizes installation of **all**
new offers from the same source and proxy after a full selection. This applies
to the host tree, automatic queue steps and a review that includes every
pending update. The confirmation screen shows the scope. A partial selection
and every exact step added from update review stay limited to the exact selected revisions.
**B** never installs updates.

The initial installation counts as pass 1 for each computer. The default limit
is 3, configurable from 1 through 20. A pass can include several intermediate
reboots to finish its selected revisions. **Shift+F5** uses the verified
post-reboot scan when a restart is due. Otherwise WU-FU uses the post-install
scan. **F5** stops if Windows requires a reboot. Incomplete results or failed
health checks stop automatic installation.

At zero pending updates the host is done. If updates remain at the limit,
WU-FU shows **LIMIT** and keeps the pending list for review. Rescan before
starting another run. A named sequence
stops there. In ordinary batches other healthy hosts can continue. The tree,
live queue and logs show the pass number. Recovery preserves the count and
limit confirmed for the run. On the controller PC, sign back in as the same
administrator within 24 hours after each reboot to continue.

## Reoffered updates

WU-FU tracks successfully installed [update IDs and revisions](https://learn.microsoft.com/en-us/windows/win32/api/wuapi/nn-wuapi-iupdateidentity)
per host for the current run, including recovery. If Windows offers the same
revision again, WU-FU skips it, logs the KB, title, ID and revision, and continues
with other eligible offers. A new revision or a different update sharing the
same KB remains eligible. Updates still awaiting an intermediate reboot are
checked after the reboot.

**HOLD** means a reoffered revision is still pending. WU-FU saves holds by
host address, update ID and revision in `%LOCALAPPDATA%\wu-fu\holds.dat`,
protected by Windows for the controller user. They survive manual scans and
controller restarts even with `state_file=off`. A held revision stays visible
in Windows Update. WU-FU excludes it from installation, including named plans.

Press **Enter** on the host, highlight **[!] REOFFERED**, then press **R**
or choose **F9 → Updates → Release held update**. Confirm with **Y** to
release just that revision on this host. **Esc** keeps the hold. Release is
logged and starts no installation. Use **F5** or **Shift+F5** to retry.
