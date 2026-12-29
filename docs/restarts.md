# Restarts and domain controller health

[WU-FU](../README.md) · [Configuration sample](../wu-fu.conf.SAMPLE) · [Security](../SECURITY.md)

- [Restart and retry options](#restart-and-retry-options)
- [Domain controller checks](#domain-controller-checks)

## Restart and retry options

Use **F9 → Options** to change these settings and **Save settings** to keep them.

**Restart policy** controls the final reboot for **Shift+F5** and **Shift+F** after a successful install.
Set `restart_policy=required` in `[global]` (the default) to reboot only when
Windows Update reports that a restart is required. Otherwise the host finishes
with its post-install scan. Set `restart_policy=always` to reboot even when
optional. Both modes allow required intermediate reboots. **F5** stays install-only
and **B** stays pending reboot only. Named plans use the policy confirmed at
the start of each run. Recovery and local continuation retain that policy.

**On restart failure** and **Abort at failures** control the serial queue for
**Shift+F5**, **Shift+F**, **B** and named plans. The defaults in `[global]` are
`restart_failure_action=abort` and `restart_failure_threshold=1`. Set the
threshold to `2` to stop on the second failed restart, even if a host restarted
successfully in between. A newly confirmed run, including a resume, starts
at zero. Transient reconnect attempts do not count as separate failures.

With `restart_failure_action=continue`, the threshold is ignored. WU-FU logs
the failure count and decision and leaves the failed host flagged. **Continuing
can restart the next host while the previous host is still offline or a DC
is unhealthy.** This also applies below an abort threshold greater than one.
Stopping the queue does not cancel installs already running. Install failures
and incomplete update selections do not consume the restart failure allowance.

| Global setting | Default | Command line | Range |
| --- | ---: | --- | --- |
| `restart_timeout_minutes` | 45 | `--restart-timeout MIN` | 1–240 min |
| `health_timeout_minutes` | 30 | `--health-timeout MIN` | 1–240 min |
| `retry_interval_seconds` | 10 | `--retry-interval SEC` | 1–300 sec |

Wait limits apply separately to boot verification, reconnects and DC health.
The retry interval is the delay after an unsuccessful check. Activity and
the daily log show retry details. During recovery, temporary connection and
TLS handshake failures can be retried. A rejected certificate, changed pin or
role mismatch fails that host immediately. A retry never reissues an install or reboot.

## Domain controller checks

AD discovery uses the computer account flags for writable and read-only DCs.
The pinned agent also reports the Windows role, including for static hosts.
**AD DC** appears in the tree. Press **F3** or open the scanned computer with
**Enter** for its role, domain and health results.

**A** in the tree or host menu, `--assess` and `default_action=assess` take a
single read-only snapshot on each eligible DC. The controller checks a local DC
directly. Remote checks use the authenticated RDA (build 19 or later), including
before an upgrade. An unavailable check is labelled unverified. If an agent is
missing or too old, deploy or upgrade it with **P**, then assess again.

**F3** shows the timestamp and individual AD, DNS and replication results.
The latest assessment stays visible after scanning, separately from any
post-restart results. Reassessing replaces the snapshot. Each assessment also
gets its own entry in `%LOCALAPPDATA%\wu-fu\logs\updates-YYYYMMDD.log`.

An unhealthy assessment is flagged as an issue. Deployment, pairing and upgrade
actions stay available. Manual scans and installs remain possible, with a warning
on the install confirmation screen if the last DC check failed or was unverified.
Assessment itself never starts a scan, deployment, installation or restart.

After verifying a new boot, the controller allows another 30 minutes by default
for the remote agent to report all three checks together. It retries after
10 seconds by default. **F9 → Options → Restart settings → Force DC replication** controls
whether post-reboot checks request an inbound replication cycle. The default
is enabled. Use **Save settings** to keep changes or edit the global section.

```ini
[global]
force_replication=yes
```

Set `force_replication=no` to wait for ordinary replication. All three checks
and the health deadline still apply. The controller uses the current setting
when resuming a remote plan. A scheduled local continuation keeps the value
that was active when the restart was scheduled.

* **AD** requires a signed, sealed Kerberos LDAP connection to the target
  server, synchronized RootDSE, and SYSVOL and NETLOGON
  shares.
* **DNS** checks uncached LDAP SRV registration and an A or AAAA record
  matching a local interface. Read-only controllers use site registration.
  If Windows DNS Server is installed, its loopback listener must also respond.
* **Replication** checks that replication is enabled and reviews inbound neighbors across naming contexts for errors,
  consecutive failures and last success within 24 hours. Multi-DC domains
  require a successful inbound domain sync since boot. A sole DC with no peers
  is reported as N/A after checking the domain and forest inventory.

With forced sync enabled, the RDA waits until AD and DNS are ready and checks
that replication is enabled and inbound partners exist. It then runs
`repadmin /syncall <local-DC-FQDN> /A /d /e` once per agent instance.
This pulls all naming contexts across sites and may generate
inter-site traffic. [Microsoft's flag reference](https://learn.microsoft.com/en-us/previous-versions/windows/it-pro/windows-server-2012-r2-and-2012/cc835086%28v%3Dws.11%29)
distinguishes interactive pause (`/p`) and outbound push (`/P`). Both are omitted.
The RDA uses its own service identity and a fixed System32 executable. An
intermediate local DC continuation also requests this sync after verifying boot.

The queue waits for a new check after the command finishes. **F3** and the
update log show the result. Starting with RDA build 28, the controller also
logs repadmin stdout and stderr with the DC name and timestamp. Each stream
retains up to 131,072 characters, marking omitted middle text in long output.
The transcript can contain internal domain and partner names. If repadmin is
unavailable, times out after two minutes or returns an error, the agent
reports the failure and continues
checking for independent inbound replication evidence. All three checks must
pass within the health deadline or the restart counts as failed. Assessment remains read-only.

The checks do not verify application readiness or every outbound replication
path. If wu-fu itself runs on a DC and reboots it last, verify that computer
manually after it starts.
