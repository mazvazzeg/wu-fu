# First session and keyboard reference

[WU-FU](../README.md) · [Configuration sample](../wu-fu.conf.SAMPLE) · [Security](../SECURITY.md)

- [Run a scan](#run-a-scan)
- [Discover this computer's domain](#discover-this-computers-domain)
- [First session](#first-session)
- [Reading the queue](#reading-the-queue)
- [Which selection does the shortcut use?](#which-selection-does-the-shortcut-use)
- [Navigating the directory tree](#navigating-the-directory-tree)
- [Queue and menus](#queue-and-menus)

## Run a scan

[Verify the download](../README.md#verify-the-download) and extract the complete ZIP
into an administrator-controlled folder. Keep the controller and both agents together with
`wu-fu-sha256sums.txt` and `wu-fu-sha256sums.txt.sig`. Start with a lab computer.

```powershell
# Open the dashboard with the configured startup action
.\wu-fu.exe
# Always review first, even if automatic scanning is configured
.\wu-fu.exe --review
# One-shot local scan
.\wu-fu.exe --scan --no-config
# Inspect a remote host before enrollment
.\wu-fu.exe --host srv01.example.test --inspect
# Install the service if absent, pair it, and scan
.\wu-fu.exe --host srv01.example.test --deploy --scan
# Scan enrolled hosts plus this machine without changing older agents
.\wu-fu.exe --scan --local --no-upgrade
```

Copy `wu-fu.conf.SAMPLE` to `wu-fu.conf` beside `wu-fu.exe`. Uncomment only the inventory sections you need. Replace all example names before use.
Scans and deployments automatically load that file from the executable directory,
regardless of your working directory. The sample itself is never loaded automatically.
Use `--no-config` to ignore the default file or `--config FILE` to replace it.
Explicit `--host` targets limit the operation to the named computers, even with
`--config`. Both automatic and explicit inventories supply host definitions and
global settings for scans, enrollment, inspection, repair and reset.
Groups organize the inventory.
To manage a [custom host](active-directory.md#custom-hosts-and-agent-only-management), open the full tree without a `--host` filter. Use **F2** or press **Insert** to add a host and **Delete** to remove one. **C** assigns a Windows or SSH credential. Agent-only hosts use certificates. For [Linux hosts](ssh.md), choose SSH and verify the host key when prompted during the first assessment. Use **Shift+F9** to keep changes.
Scans share a global concurrency limit (default 4, range 1–32).
Repeat `--host` for several tokens or domain DNS names. Remote selection
excludes the local machine unless `--local` is specified.
Use `--port` to override the inventory's port.

## Discover this computer's domain

With no config, start `wu-fu.exe` and press **D** in review. You can also use
`wu-fu.exe --no-config --review` to ignore an existing inventory. Without
a `[domain:...]` section, the AD module looks up the PC's joined domain
and reads it with the current Windows identity. Until you press **D**, the
controller stays local or shows the configured static hosts. Discovery keeps
those entries. It does not write the config, assess hosts, install agents
or start scans. **Esc** cancels the lookup. If the machine is outside AD or
the lookup fails, the current inventory stays in place.

With configured domains, **D** refreshes those scopes and uses their existing
credential settings. It respects each `dn` and any explicit `--host` selection.
With `--host` and no domain section, discovery is unavailable to keep the
explicit target list fixed. **P** requests deployment for the marked hosts
in review or the current computer in host management.

## First session

Press **F1** in the host tree, update review or queue to see the shortcuts for
that screen. **Tab** or **Left/Right** changes the help page. **Esc** returns
to the same selection. Workers continue while help is open.

Press **F2** to list actions available for the current selection in the host
tree, update review, host management or F7 queue. Use the arrows, Home/End
or PgUp/PgDn to choose a command. **Enter** uses the same confirmation
steps as its shortcut. **Esc** or **F2** closes the list.
Mark and select with the keyboard. Reports and settings are under **F9**.
**F10** quits from the tree or update review.

The footer shows a message, movement and selection hints, then ten numbered function keys. Dim labels indicate unavailable commands. Hold **Shift** to see **5 Job+R**, **6 Hold+R** and **9 Save**. The **+R** means the job has reboot permission under the configured restart policy.

To find out why a command is missing, open **F9** in the tree, update review
or host management. Highlight a grey command to read the reason in the footer.
For example, marking a host enables a scan. Installing from that scan becomes
available when it returns eligible updates. A full worker pool still accepts
new jobs for idle hosts.

1. In the tree, mark a test computer with **Space**. The cursor moves down.
   The check mark shows which host receives the next action.
2. Press **A** to assess it. If the agent needs deployment, press **P** and
   check the targets before confirming with **Y**.
3. Press **S** to scan. Move back to the scanned host and press **Enter**
   to review updates. Mark specific revisions with **Space**.
4. To practise without starting an install, press **F6** and then **F7**.
   Check the host, update list and reboot permission. **Delete** removes a
   HOLD entry. **Esc** returns. Leaving entries in HOLD starts no work.

## Reading the queue

The host tree, update review and F7 show the same live summary.

```text
 QUEUE   RUNNING   Workers 2/4   JOB 5   HOLD 3   Waiting for reboot 2
```

In this example five hosts still have work. Two are waiting for reboot and
already count toward those five. Three other hosts are parked in HOLD.
Workers shows occupied host slots. A reboot uses a separate serial queue,
so zero busy workers can be normal during a restart. Finished and removed
hosts leave the JOB count, even if their rows are still visible.

| State | What you can do |
|---|---|
| IDLE | Mark hosts for a new task. If HOLD has entries, use **F7 → F2** to start all or marked HOLD hosts. |
| RUNNING | Add idle hosts, even if every slot is busy. **F7** edits waiting work. **F8** pauses new dispatch. |
| PAUSED | Current steps can finish. Edit waiting work or add more. **F8** resumes JOB and pending restarts. HOLD stays parked. |
| SAVED | You deferred queue restoration. Press **F7**, then **R** to restore paused and review before **F8**. |

## Which selection does the shortcut use?

| Key | Host tree | Update review | F7 queue |
|---|---|---|---|
| **F3 / I** | Show host details | Show revision details | Show host or update details |
| **F2** | Available host actions | Available update actions | Includes start actions for all or marked HOLD hosts when JOB is idle |
| **F5 / F6** | Fresh scan and eligible offers for marked hosts | Exact marked revisions or the highlighted revision | **Esc** returns to the screen where you add work |
| **S** | Scan marked hosts or the highlighted computer | Rescan this host | Save marked HOLD hosts as a named plan |
| **U** | Uninstall agents on marked hosts or the highlighted computer | Uninstall this host's agent | Use **Delete** to cancel a waiting task |
| **R** | See **J** for interrupted work | Release a reoffered revision for retry | Toggle reboot permission before an installation starts |
| **+ / -** | Mark all or clear | Mark eligible offers or clear | Move an entry up or down |

In the tree and update review, **Shift** adds reboot permission to **F5** or **F6**. In the queue use **R** on a host row. Check the confirmation
screen for the effective restart policy.

## Filtering hosts

Press **/** in the tree or choose **Filter hosts** from **F2**. Choose **Hostname or IP address** to match a host name, alias or inventory address without a DNS lookup. Matching ignores case. Plain text such as `srv01` matches anywhere. A wildcard pattern matches the entire name or address. Use `*` for any number of characters and `?` for one. For example, `DTSRV01*` matches names starting with DTSRV01 and `192.168.1.*` matches that address prefix. Clear the field with **Ctrl+U** and press **Enter** to show all hosts.

Alternatively, narrow the tree to hosts ready for scanning or deployment, outdated agents, pending updates, pending reboots, failures or hosts awaiting assessment. **Esc** clears the filter. Filtering preserves OU folds and removes branches without matches.

The header shows matching hosts and hidden marks. Tree commands use only matching marks, including matches inside folded branches. **+**, **−** and **\*** affect just the matches. Clearing the filter brings back the hidden marks. Jobs already queued keep running.

For example, assess a group, filter for **RDA upgrade required**, press **+**, then **P**. Review the deployment count before confirming. Paired 0.2+ agents accept [signed upgrades](active-directory.md#signed-agent-upgrades) directly.

## Navigating the directory tree

Each domain starts expanded. OUs and containers such as `CN Computers`
start folded. Only branches with returned computer objects are shown.

To reuse a set of computers, mark them and choose **F2 → Save selection...**.
Enter a name. WU-FU asks before replacing an existing selection. It saves the
individual computers, including those in folded branches, in
`%LOCALAPPDATA%\wu-fu\selections.dat`, protected by your Windows account.

After discovery, choose **F2 → Load selection...** and press **Enter** on a name.
This replaces the marks with computers whose names and addresses still match.
New OU members stay unmarked. WU-FU shows the matched count and keeps your
current marks if none match. Loading a selection leaves the queue unchanged.

In the **Load selection...** list, highlight a name and press **F2** to rename
it or **Delete** then **Y** to remove it. **Esc** cancels the edit. Renaming
or deleting a saved selection leaves your current marks and queued jobs alone.

| Key | Action in review |
| --- | --- |
| **F1** | Show the workflow and shortcuts for this screen. |
| **F2** | List available actions for the current screen and selection. |
| **Up / Down** | Move the highlight one row. The list scrolls when the highlight reaches an edge. |
| **PgUp / PgDn** | Scroll one visible page while keeping the highlight on the same screen row. |
| **Right** | Expand a group or move into its first child. |
| **Left** | Collapse a group or move to the parent. |
| **Enter** | Toggle a group, review a completed scan, or manage an unscanned remote host. **Esc** returns to the same tree row. |
| **F4** | Manage a remote host, including after a scan. |
| **F9** | Open the classic menu bar. Left/Right or Tab switches between Hosts, Updates, Plans, History and Options. Up/Down selects and Enter runs or edits. Esc returns. |
| **F9 → Options → Controller options** | [Manage saved agent pairings](active-directory.md#manage-controller-pairings). Insert adds a verified pin, Space marks rows and Delete forgets the marked or highlighted pairing. |
| **F7** | Open the unified queue editor. JOB appears above HOLD. |
| **F8** | Pause or resume dispatch of new work and restarts. |
| **Home / End** | Move to the first or last item in the tree, update list or menu. |
| **J** | Review or discard an interrupted update plan. |
| **Insert** | Add a custom host. In a credential picker, add an account of the matching type. In the saved selections or named plans list, save marked computers or marked HOLD entries. |
| **Shift+F9** | Review and save the current configuration. A yellow **\*** beside the version means there are unsaved changes. |
| **Space** | Mark or clear a host, branch, update or HOLD entry, then move to the next visible row. Branches include hidden descendants. |
| **+** | Select all hosts or all eligible updates in review. Move the highlighted queue entry up. |
| **-** | Clear host or update marks. Move the highlighted queue entry down. |
| **\*** | Invert host or update marks. Held updates stay unmarked. |
| **F5** / **Shift+F5** | Submit to JOB without / with reboot permission. **Y** confirms. |
| **F6** / **Shift+F6** | Add to HOLD without / with reboot permission. No work starts. |
| **Delete** | Remove the highlighted waiting host or exact update. In the saved plan picker, remove a plan after confirmation. |
| **/** | Filter the host tree. **Esc** clears the filter. |
| **f** | In update review, force the marked selection once, or the highlighted **MANUAL** update when nothing is marked. |
| **Shift+F** | Force the same selection and use the **Shift+F5** restart policy. |
| **F10** | Quit from the host tree or update review. |
| **B** | Reboot only computers reporting a pending Windows Update restart. No install. |
| **A** / **S** | Assess / scan visible marked hosts. With no visible marks the highlighted computer is the target. |
| **P** | Deploy or upgrade agents on marked remote computers. **Y** confirms, **Esc** cancels. No scan. |
| **1** / **2** | Replace marks with agents to deploy or upgrade / computers ready to scan. |
| **F3 / I** | View the focused computer's full assessment details. Use arrows to scroll and **Esc** to close. |

In the OU tree and update review, **+**, **-** and **\*** work on both the
main keyboard and the numeric keypad. On a US keyboard, use **Shift** with
**=** for **+**, and **Shift** with **8** for **\***.
These shortcuts keep the cursor in place and include collapsed branches.
Each computer counts once even if it belongs to several groups. With no visible marks,
assessment, deployment, scanning, queue actions, reboot and Save selection use
the highlighted computer. Mark a group with **Space** to include its members. Use
**+** to mark all hosts matching the current filter. In a single computer's update review,
**A** and **S** still target that computer.

A partial group shows `[-]`. The numbers show marked and total membership.
Folding keeps selections. Refresh retains marks for hosts still present and
keeps the fold state of existing branches. A host in both a static group
and an OU has one shared selection and runs once.

## Queue and menus

Press **F9** in the tree or update review. Use the arrow keys to navigate,
**Enter** to choose an action and **Esc** to close the menu.

* **Hosts** groups discovery, assessment, deployment and host administration.
  **Uninstall RDA** (**U**) acts on visible marked hosts or the highlighted computer
  when none are marked. Check the batch summary and press **Y** to confirm.
  The update review and Manage Host screens target one computer.
  [Linux removal and redeployment](ssh.md#uninstall-or-redeploy-a-linux-rda) uses SSH with root access.
* **Updates** offers scan, JOB submission with or without reboot permission, and pending reboots.
  The update review starts on this menu. A scan there targets just that host.
* **Plans** offers a queue, named plans, resume and discard. Resume and discard require
  separate confirmation. Discarding a saved file cannot stop remote work.
* **History** opens saved update reports and email delivery.
* **Options** keeps startup, recovery file, credentials and saving on the top level.
  **Installation settings…** covers update source, proxy, parallelism, restore
  points, licenses, automatic passes and RDA removal. **Restart settings…** covers retries,
  failure limits, DC checks and replication. **RDA settings…** covers the port,
  upgrades, deployment and [certificate renewal](configuration.md#certificate-renewal).
  **Controller options…** shows certificate expiry, pending agents and
  rotation progress. **Email settings…** covers reporting and SMTP.
  Press **Enter** or **Right** to open a submenu. **Esc** or **Left** goes back.
