# Scheduled runs, history and email

[WU-FU](../README.md) · [Configuration sample](../wu-fu.conf.SAMPLE) · [Security](../SECURITY.md)

- [Scheduled installation and email](#scheduled-installation-and-email)
- [Update history and email](#update-history-and-email)

## Scheduled installation and email

Save a named plan with **S** in **F7**. In Windows Task Scheduler, choose
`C:\utils\wu-fu.exe` as the program. Use the same Windows account and profile
that saved the plan, enrolled the agents and stored the credentials. Use the
permissions needed for the plan, including elevation for local installation.
Set the trigger and choose one of these argument lists.

```text
--run-plan "Patch Tuesday"
--run-plan "Patch Tuesday" --restart
```

The first command installs without requesting restarts. The second authorizes
the configured restart policy, including required intermediate restarts.
For scheduled runs this command-line switch controls reboot permission for
the whole run. The editor restores individual permissions for interactive use.
Both run immediately without a prompt, even from a console. Scheduled runs
honor the saved mode per host and the plan's **Remove completed** option.
Use automatic plans with **Remove completed** off for recurring tasks. Held updates,
restart checks, the failure threshold and pass limits still apply.

Configure the same inventory used to save the plan. Include `--local` when
the controller is part of a mixed inventory. Hosts discovered only by pressing
**D** need a corresponding domain or host definition in the scheduled config.
Missing or changed hosts, an unfinished recovery file or another scheduled run
under the same profile prevent startup. Review any unfinished plan in the TUI.

In **F9 → Options → Email settings… → Email scheduled runs**, enable delivery and save settings,
or set `auto_email_report=yes` under `[global]`. Configure SMTP below and
store the credential in advance. WU-FU sends one report when the unattended
plan finishes, including warnings and failures. Preflight errors, interrupted
processes, standalone scans and interactive runs do not trigger email. If a
local reboot is scheduled, the email describes that state before the controller
restarts. A later sign-in continuation updates History without a second email.
On delivery failure inspect History and resend from there instead of rerunning
the plan. Automatic delivery is off by default.

## Update history and email

Open **F9 → History → Update reports**. Select a run with the arrows and press
**Enter**. Use **Page Up/Down** to scroll, **R** to refresh and **Esc** to go
back. Each confirmed install or reboot-only run gets one report, including
named plans and any hosts skipped at confirmation. Discovery, assessment,
standalone scans and unconfirmed drafts do not create reports.

Reports include the original scope, run and host times, Windows builds,
installed revisions, failures, holds, skipped hosts and the number of hosts
that succeeded. A mixed outcome gives a warning. A run with all hosts failed
is marked failed. Unconfirmed package outcomes remain visible. The controller
stores each report under `%LOCALAPPDATA%\wu-fu\History` with Windows user
protection, independently of `state_file`. History starts with this build.
Resuming a saved run updates the same report. Refresh to see the latest saved
checkpoint of an incomplete run. Reports remain until their files are removed.

Downtime is an estimate based on remote boot probes. It starts at the first
failed connection and ends at the next RDA response. The total adds these
intervals across hosts. A restart with no complete observed outage shows
unknown, including a restart of the controller itself. A local restart that
has only been scheduled stays unverified unless sign-in continuation reports
back. The measured interval excludes time spent waiting for DC health after
the agent responds.

Set the following fields in **F9 → Options → Email settings…** or in `wu-fu.conf`.
Press **Enter** or **Right** to open the submenu. **Esc** cancels a field edit.
From the submenu, **Esc** or **Left** returns to Options.

```ini
[global]
smtp_server=mail.example.com
smtp_port=587
smtp_tls=yes
smtp_credential=mailer
smtp_from=updates@example.com
smtp_to=admin@example.com,operations@example.com
smtp_format=html
auto_email_report=no
```

Open **F9 → Options → Email settings → SMTP credential**. The list shows
only SMTP entries. Press **Insert** or **F2** to create one, then **Enter** to
assign the highlighted name. **Esc** keeps the previous assignment. Choose
**Clear credential** for anonymous delivery. **Shift+F9** reviews and saves
the configuration. You can also set up the optional credential with
`wu-fu.exe --set-smtp-credential mailer` or enter it when prompted on first send.
SMTP uses the exact username entered. Only Windows credentials interpret
`DOMAIN\user` as a domain and username.

Only the reference is saved in the configuration. Leave `smtp_credential`
blank for anonymous delivery. Authenticated delivery requires
[STARTTLS](https://learn.microsoft.com/en-us/dotnet/api/system.net.mail.smtpclient.enablessl?view=net-8.0).
Implicit TLS on port 465 is unsupported. Use `smtp_tls=no` only for an
anonymous relay where sending the inventory in clear text is acceptable.

In the report, **F** toggles the delivery format between `text` and `html`.
Press **E** to review the server, recipients, format and credential reference,
then **Y** to send or **Esc** to cancel. Scheduled plans can also send a report
automatically as described above. SMTP acceptance does not guarantee inbox delivery.
