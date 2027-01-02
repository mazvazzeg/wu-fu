# Configuration and startup

[WU-FU](../README.md) · [Configuration sample](../wu-fu.conf.SAMPLE) · [Security](../SECURITY.md)

- [Startup action](#startup-action)
- [Linux hosts, SSH login and agent setup](ssh.md#first-connection)
- [Linux installation settings](ssh.md#linux-installation-settings)
- [Certificate renewal](#certificate-renewal)
- [Saving settings](#saving-settings)

## Startup action

The default is **idle**. The dashboard reads the plan and displays the available
hosts, groups, port, parallelism and agent upgrade policy. Use the arrow keys
to highlight a host or group and press **Space** to toggle selection. A group
shows `[x]` when fully selected and `[-]` when partially selected. Pressing Space
on a partial group selects its remaining hosts. Hosts in multiple groups share
one selection and are scanned once.

Press **S** to scan marked computers in the current view. With no visible
marks, **S** scans the highlighted computer. Mark a group explicitly to scan
its members. Use **+** to select all listed computers. The header shows
the current scope and count. Press **F10** to leave. Idle review loads configured
directory inventories but never probes or changes listed hosts. With redirected I/O,
idle mode prints the plan and exits successfully.

```ini
[global]
default_action=none
```

Set `default_action=scan` to start scanning on launch. This uses the normal
agent upgrade policy. Use `--no-upgrade` to skip outdated agents. Use
`default_action=assess` to check readiness at startup without a scan.
An explicit `--review` forces idle mode. Explicit
`--scan`, `--deploy`, `--inspect`, `--repair` and `--reset-agent` commands run
immediately. Scheduled scans should pass `--scan` explicitly.

Move with the arrow or page keys. Enter opens the selected host's updates,
F3 shows failure details, Esc returns and F10 exits. `--scan` or redirected I/O produces
plain output. Exit codes are 0 for success, 1 for skipped, failed or partial
results, 2 for usage or startup errors, 3 for scheduled reporting errors
and 130 for cancellation. Leaving an
active scan can leave the remote search running. After interrupted deployment
inspect the service before repeating the action.

## Certificate renewal

Open **F9 → Options → Controller options** and press **L** to set the
lifetime of newly issued controller and RDA certificates. Choose 1 to 120
calendar months. Existing certificates keep their original expiration dates.
Change the rotation mode and renewal window in **Options → RDA settings**.
Use **Options → Save settings** to keep your choices in `wu-fu.conf`.

```ini
[global]
certificate_rotation=gradual
certificate_lifetime_months=24
certificate_renewal_days=90
```

**Gradual** lets offline hosts switch controller keys on their next contact.
**Strict** checks all paired agents before starting a controller rotation.
The window applies to both controller and RDA certificates and accepts
1 to 365 days. It must be shorter than the shortest calendar span for the
chosen lifetime. For a one-month lifetime, reduce the renewal window first,
for example to 14 days. WU-FU checks after remote work finishes. Review-only startup
does not start renewal. See [rotation and recovery](active-directory.md#rotate-the-controller-certificate).

## Saving settings

Open **F9 → Options** in the tree, update review or host menu. Enter toggles
choices or edits a value. Type to replace, Ctrl+U to clear, Enter to apply,
or Esc to cancel the edit. Source and proxy changes affect subsequent scans.
A yellow `*` beside the version indicates unsaved changes. On exit, **S** reviews
the changes for saving, **D** discards them and **Esc** resumes the session.
Credentials created in Windows Credential Manager are saved immediately.
Press **Shift+F9** or select **Save settings** to preview the destination, [custom host edits](active-directory.md#custom-hosts-and-agent-only-management) and current global settings.
**Y** saves the active configuration or creates `wu-fu.conf` beside the executable.
The settings include the module, startup action, source, proxy, parallelism, port,
`state_file`, `restart_policy`, `auto_rescan`, `max_passes`, restart and retry settings,
`force_replication`, `auto_upgrade` and `deploy_missing`. This includes overrides such as `--online`,
`--port`, `--proxy` and `--no-upgrade`. Set `auto_upgrade=yes` to restore automatic
agent upgrades.

Saving writes edited host definitions and credential names. Removing a custom host also removes its group references. Comments, directory scopes and unrelated hosts are preserved.
It does not store passwords, runtime discovery results, marks, temporary host filters
or scan results. A file edited since loading or ignored with `--no-config` will
not be overwritten. Reload the file before saving again.
