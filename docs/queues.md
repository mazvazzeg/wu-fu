# Queues and named plans

[WU-FU](../README.md) · [Configuration sample](../wu-fu.conf.SAMPLE) · [Security](../SECURITY.md)

- [Working with JOB and HOLD](#working-with-job-and-hold)
- [Starting more work while hosts are busy](#starting-more-work-while-hosts-are-busy)
- [Saving and loading the queue](#saving-and-loading-the-queue)
- [Restoring the queue](#restoring-the-queue)
- [Recovering an interrupted plan](#recovering-an-interrupted-plan)

## Working with JOB and HOLD

**F7** opens one editor with JOB entries first and HOLD entries below them.
Use **Esc** to return to the tree or update review and add more work while
workers run. The same actions are available under **F9 → Plans**.

| Destination | Install only | Allow reboot | When work starts |
|---|---|---|---|
| JOB | **F5** | **Shift+F5** | After **Y** confirms, as soon as a worker is free |
| HOLD | **F6** | **Shift+F6** | **Tab** promotes immediately. **F7 → F2** offers start actions with confirmation. |

**F2** and **F9 → Plans** offer two ways to fill either queue, each with
or without reboot permission. The shortcuts use these defaults.

* In the **tree**, highlight one computer or mark hosts or OUs. Visible marks
  take priority over the highlighted computer. Each host gets a fresh scan when its
  turn arrives and installs eligible offers under the confirmed policy.
* In **update review**, mark updates on one host. With no marks, the
  highlighted revision is used. WU-FU resolves these exact revisions against
  the local catalog. This selection never expands to new offers. Adding
  revisions for the same HOLD host merges them and keeps its existing reboot
  permission. Use **R** to change it. Delete the host and add it
  again to change between exact revisions and a fresh scan.

To edit a whole group's packages before any work starts, scan the marked
hosts, then choose **F2 → Scanned updates to HOLD** in the tree. Open **F7**
and delete the packages you want to omit. Press **F2** and choose **Start marked HOLD hosts** to run only the marked hosts. **Start all HOLD hosts** includes every host in HOLD, even unmarked ones. Check the host list before confirming with **Y**.

To keep some packages for later, pause dispatch with **F8** first. Choose
**F2 → Scanned updates to JOB**, confirm and open **F7**. Mark the updates
to park with **Space** and press **Tab** once. Resume with **F8**.
A host can appear in both sections.
Moving a package back appends it to the waiting job for that host. Both sides
must use the same source, proxy and reboot permission. Once a job starts,
its package list is locked. In update review, **Hosts (fresh scan)** queues
the current computer for a fresh scan regardless of package marks.

**F8** pauses or resumes dispatch in both worker lanes. An active install,
reboot or health check can finish. Waiting JOB entries stay queued.
When JOB drains, the run ends. HOLD stays parked and is automatically saved
when `state_file` is enabled. A package marked **HOLD** after a successful install is independently
protected from retry, even in a JOB entry.

You can mark exact updates across several hosts within JOB or within HOLD.
The footer shows the marked count and direction. While package marks exist,
**Tab** and **Delete** act on all marked updates, even if the cursor has
advanced to a host. **Esc** clears the marks. Package marks last only for
the current editor session. HOLD host marks for saving and starting plans
are independent. When no HOLD host is marked, highlight a HOLD row to save it
with **S** or start it with **F2**. A highlighted package includes only that
revision. **Start all HOLD hosts** remains an explicit separate command.
Marking updates does not pause workers.

| Editor key | Action |
|---|---|
| **Tab** | Move the highlighted host or exact update immediately between JOB and HOLD. A new HOLD host goes first. A new JOB host goes last and can start immediately, including any permitted reboot. |
| **R** | Toggle a host's reboot permission before it starts. Enabling it for a waiting JOB requires **Y**. The restart policy still applies. |
| **+** / **-** | Move a waiting host up or down within its section, or reorder exact updates within a HOLD host. The main keyboard and keypad both work. |
| **Delete** | Remove a HOLD host or an exact update in either section before dispatch. Removing the last update removes that host from the section. Deleting a whole JOB using its host row asks for confirmation. |
| **Left / Right** | Fold or expand revisions. **Enter** toggles the host or shows the selected revision. **F3** shows host versions. |
| **Insert** | Choose an idle host from inventory and add it to HOLD for a fresh scan. Reboot permission starts off. **R** changes it. |
| **Space** | Mark or unmark a waiting update and advance. On a HOLD host, toggle its plan selection. |
| `*` | Invert HOLD host marks. |
| **F2 → Actions** | When JOB is idle, start all HOLD hosts or just the marked hosts. Review the scope and confirm with **Y**. If paused, press **F8** to dispatch. |
| **F2** | Show available actions for this row. With hosts in HOLD, choose **Remove completed work from saved plan** to toggle cleanup. The menu shows its current setting. |
| **S** | Save marked HOLD entries and the cleanup setting as a named plan. |

Removing a waiting restart leaves the installed updates in place. Check the
host for any required reboot. A saved recovery queue is available separately
under **F9 → Plans → Edit recovery queue**. Reorder eligible remote hosts in
the same phase or stage removals, then press **S** and **Y** to save. **Esc**
discards these recovery edits. WU-FU verifies an in-flight reboot before
allowing another.

## Starting more work while hosts are busy

**Workers 2/4** means two of the four host slots are occupied. Mark other
computers and use **A**, **S**, **P**, **F5** or **Shift+F5** from the tree.
Update review targets its own host. **-** clears marks without affecting running
work. The same `parallel` limit applies across all tasks. You can submit
more work even at **Workers 4/4**. Each waiting host shows **WAIT** and the
requested action. The header counts hosts waiting to start. When a slot
opens, the next eligible host starts automatically unless paused. Confirm deployments
and installs when adding them to the queue.

Active and queued hosts cannot receive a second job. A finished host can
start new work while the rest of its batch continues. Each confirmed install
has its own History entry. **F7** or **Plans → Queue editor** shows queued and
running assessments, deployments, scans and installations together.
Highlight a **WAIT** host row and press **+** to move it up or **-** to
move it down. Both the keypad and the main keyboard work. On a US keyboard,
press **Shift** and **=** together for **+**. Each press swaps the host
with the next eligible host in the same queue, even across submissions.
Hosts waiting for a reboot move among pending remote restarts. Hosts waiting
for a worker slot move among queued tasks. Changes take effect immediately
and remain in effect after closing the queue window.

Priority edits apply to waiting entries. Running tasks and recovery steps
are protected. In a named sequence, adjacent waiting hosts can swap within
that sequence. This updates its recovery order and leaves the saved template
unchanged. All runs share a single restart queue and failure threshold.
The current restart and health checks must finish before the next restart
starts. The controller always reboots last. Waiting for restart and health
checks leaves host slots free. A continuation after reboot uses a host slot again.

Finish other work before scheduling a controller reboot or resuming recovery.
During a run, discovery, agent management and settings changes wait until idle.

Results are kept for this review session. A new assessment replaces only the
results of the computers it checks. Refreshing AD keeps statuses for matching
names, addresses, credential references and eligibility. Use **A** again to
check changes on the machines themselves.
The same check is available as `wu-fu.exe --assess` or from a host's menu.
Assessment authenticates where needed but does not install, activate, upgrade,
save pins, change firewall rules or run a Windows Update search.

By default a scan skips unpaired hosts. Set `deploy_missing=yes` to allow a
scan to enroll missing agents first, or request this once with `--deploy`.
Each machine proceeds independently within the parallel limit. For unattended
deployment and scanning use `default_action=scan` and `deploy_missing=yes` only
after reviewing the inventory. Startup actions cannot install Windows updates.

## Saving and loading the queue

1. Mark hosts or OUs and press **F6** or **Shift+F6**, then **F7**.
2. Arrange the hosts with **+** and **-**. Use **R** for individual reboot
   permissions. Use **Space** to toggle inclusion.
3. For a recurring host-only plan, leave **Remove completed** off. Press
   **S**, enter a name such as **Patch Tuesday**, then press **Enter**.
   Saving starts no work. Replacing an existing name requires **Y**.
4. On patch day, refresh discovery and choose **F9 → Plans → Load named plan**.
   The plan opens in HOLD with its per-host reboot permissions. Review it,
   then choose **F2 → Start all HOLD hosts** and confirm with **Y** to run the full sequence one host at a time.
   Individual promotions and subsets run as independent jobs. **Delete** in
   the saved list removes a named plan after confirmation.

Named plans store the included host names, addresses and local flags in
`%LOCALAPPDATA%\wu-fu\plans.dat`, protected for the current Windows user.
Saving resolves OU membership to individual hosts. New OU members are never added automatically.
Missing, disabled or changed targets appear in yellow in the editor and block
execution while included. Scheduled runs still require every target. The current inventory
supplies credential references. License acceptance and restart settings come
from the confirmed run.

**Remove completed** defaults to **yes** for manual and mixed plans and
**no** for automatic plans. Change it in the HOLD section and save with
**S**. The saved plan list shows **Remove done** or **Keep all**.

**Load named plan** shows completed hosts, installed updates, the last run's
local start time and its result. For example, **Hosts 3/7   Updates 12/24**
counts a revision separately on each host. A **?** means the update count
is unknown. A **+** after a total means more hosts still need scanning.
With **Remove done**, counts accumulate across retries even as the queue
shrinks. With **Keep all**, counts describe the latest run. Reordering the
same saved selection preserves the counters. Changing its scope starts new
counters. For older plans, only work in the remaining queue and the last
linked History report can be reconstructed.

* **Yes** keeps the saved plan through startup and removes exact revisions
  as installation receipts confirm success. A completed host leaves the
  queue after its final checks. Failed, skipped and untouched updates stay
  in order. Automatic hosts stay if they have unresolved offers. The plan
  disappears only when nothing remains.
* **No** preserves all hosts and selections for reuse. Automatic plans use
  the current source, proxy and automatic rescan settings. A retained manual
  plan can become stale once its revisions have been installed.

For example, if the first host finishes and the second installs only one
of two packages, the remaining plan starts with the second host's unfinished
package. Any later hosts remain in their original order.

Manual rows retain their source, proxy, update IDs and revision numbers.
WU-FU resolves those IDs in the local Windows Update catalog without a live
pre-install scan. A missing or no-longer-applicable revision stops that host.
Rescan and prepare a new queue in that case. Downloads may still require
network access. Post-install and reboot checks can report new offers but
never add them to a manual step, even with automatic rescans enabled.

Queues run one host at a time, regardless of the parallel setting.
An up-to-date automatic host needs no restart.
With **Shift+F5**, each updated host completes any required reboot, verification,
DC health checks where applicable, and rescan before the next host starts.
An incomplete scan, pre-existing pending reboot or failed install stops the
sequence. Restart and verification failures follow the restart failure policy.

**Resume plan** continues the interrupted run in order, preserving revisions
already selected for an installation. Hosts still awaiting their first scan
require the original source and proxy. Restore the inventory with **D** if
needed. Verify a failed installation before discarding its recovery record
and starting a new run. When all packages have installed but final checks
are still outstanding, the plan shows **Installed | Verify or resume recovery**.
Use **Resume plan** first. If recovery is unavailable, verify the host and
any required reboot before removing that row from HOLD and saving.
If it is the last row, delete the verified plan in the saved plan list.
With `--no-state` confirmed progress still updates the saved plan, but no
recovery record is available to reconcile an interrupted remote operation.

## Restoring the queue

WU-FU saves the interactive queue in the protected recovery file as you edit
it. This includes unmarked HOLD entries, exact update revisions and their order,
host order across JOB submissions, restart priority and per-host reboot permission.
Moving an installation between JOB and HOLD updates both sections in one write.
You can still use **S** to keep a separate, reusable named plan.

On the next interactive launch, **Restore queue?** takes precedence over a
startup scan or assessment. Review the JOB, HOLD, deployment, uninstall and reboot counts.

* **R** opens **F7** paused, even if workers were running when you exited.
  Check the restored jobs and press **F8** to dispatch them. HOLD stays parked.
* **Esc** keeps the saved queue for later. Press **F7** to return to the prompt.
* **X**, then **Y**, discards the waiting queue. Named plans are kept.

Waiting assessments, scans, deployments and RDA uninstalls are saved until
picked up by a worker. Restoring an uninstall checks the endpoint, credential
reference and saved trust information before it can run. Once started, these
actions must be checked and retried manually.
An install or reboot that might already have reached a computer goes through
interrupted-plan review first, including the remaining steps in that run.
Other waiting runs and HOLD entries stay saved. A completed install waiting
for its first restart retains its receipt and place in the restart queue.
Finished hosts are excluded from dispatch.

## Recovering an interrupted plan

Closing the controller or losing a connection can leave Windows Update running
on the target. An already scheduled reboot can still happen. By default the
controller saves confirmed installations and restart requests before dispatch
and checkpoints each host at installation and restart boundaries. Individual
download percentages and selections outside the queue are temporary.

On the next interactive launch, an interrupted plan takes precedence over a
configured startup scan or assessment. Press **R** to review the saved hosts,
stages, source, proxy and exact revisions. **Y** resumes. **Esc** leaves the
plan on disk. **J** reopens recovery from the tree. **X**, then **Y**, discards
only the displayed run. Discarding cannot cancel any operations on the computers.
Review the hosts before starting a replacement plan. The dashboard holds an
exclusive lock on the recovery file across concurrent installs. If interrupted,
review one run at a time, starting with any in-flight restart. Use **J** again
for the next record. The file is retired when all runs and both queue sections are empty.

* The RDA returns the original running or completed installation result over
  mutual TLS. It writes the most recent receipt to
  `%ProgramFiles%\wu-fu-rda\install.receipt`, protected with Windows DPAPI
  under the service account and bound to the controller and agent identities.
  Recovery accepts a completed receipt for 24 hours. The next install replaces
  it. Uninstall removes it. A service restart preserves an unused restart
  permission. If Windows already rebooted, the controller verifies that boot,
  checks DC health where applicable and rescans instead of rebooting again.
  If the RDA stopped before recording the outcome, the receipt is unreadable,
  or identity verification fails, inspect and rescan before discarding the plan.
* A saved restart request is **verified only**. WU-FU checks for a changed boot,
  verifies DC health as applicable and rescans. It does not send a duplicate
  restart if the original dispatch was interrupted. If no restart occurred,
  verify the host and use **B** after resolving the saved plan.
* An interrupted local install is reconciled against Windows Update's installed
  and pending revisions. The separate one-time local sign-in task handles
  scheduled intermediate controller restarts. Verify an uncertain local reboot
  manually before retrying.
* The file is protected by Windows DPAPI for the current Windows user. It holds
  host identities and pins, selected updates, operation IDs and restart receipts.
  It contains no account passwords or private keys. Use the same PC, account,
  controller identity, agent pins and RDA port. If directory lookup is unavailable,
  launch with `--no-config --state-file "C:\path\plan.state"` and the original
  `--port` to review the saved targets without an AD lookup.

Set `state_file=default` in `[global]` for `%LOCALAPPDATA%\wu-fu\plan.state`, use
a file path (relative to the configuration file), or set `state_file=off`.
`--state-file PATH` takes precedence and resolves relative paths against the
working directory. `--no-state` disables queue persistence and interrupted-plan recovery. Changes made
with **F9 → Options → Recovery file** or command-line overrides can be saved
with **Save settings**. Switching files
leaves the previous plan where it was. Use separate files only for independent
plans on different hosts.
