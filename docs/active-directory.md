# Active Directory and agents

[WU-FU](../README.md) · [Configuration sample](../wu-fu.conf.SAMPLE) · [Security](../SECURITY.md)

- [Set up a pilot OU](#set-up-a-pilot-ou)
- [Workstation GPO settings](#workstation-gpo-settings)
- [AD credentials and inventory](#ad-credentials-and-inventory)
- [Custom hosts and agent-only management](#custom-hosts-and-agent-only-management)
- [Assessment and deployment](#assessment-and-deployment)
- [Install the RDA without WinRM](#install-the-rda-without-winrm)
- [Upgrade or remove the RDA without WinRM](#upgrade-or-remove-the-rda-without-winrm)
- [Manage controller pairings](#manage-controller-pairings)
- [Rotate the controller certificate](#rotate-the-controller-certificate)
- [Back up or move the controller](#back-up-or-move-the-controller)
- [Host administration](#host-administration)
- [Remote trust and recovery](#remote-trust-and-recovery)

## Set up a pilot OU

`module=ad` selects the built-in Active Directory module. It is the default. Use a domain-joined controller with
working AD DNS. For automatic setup, allow PowerShell remoting with Kerberos
over TCP 5985 and use an account with administrative rights on the target.
The controller uses its current Windows identity unless you name a credential.
If remoting is disabled, [install the RDA on the target](#install-the-rda-without-winrm) before assessment.

```ini
[global]
module=ad
default_action=none
restart_policy=required
restart_failure_action=abort
restart_failure_threshold=1
auto_rescan=no
auto_uninstall_rda=no
max_passes=3
deploy_missing=no
parallel=4

[domain:example.test]
credential=example.test
dn="ou=workstations,dc=example,dc=test"
```

1. Run `wu-fu.exe --review`. If the named credential is missing, enter
   `DOMAIN\user` or `user@domain` and press **Enter**. The password field
   shows asterisks. Press **Enter** to save to Windows Credential Manager
   under `wu-fu/example.test` and continue automatically. **Esc** cancels.
   Omit `credential` at both domain and global level for the current Windows identity. The reference applies
   to LDAP and WinRM for discovered hosts. It never contains a password.
2. Windows locates a DC for each configured DNS
   domain. The controller reads the specified subtree using paged, signed
   and sealed Kerberos LDAP. Omit `dn` to query the entire domain, including
   servers and DCs. The search stays in the domain and does not follow referrals.
   A failed or empty search stops startup to avoid acting on a partial inventory.
3. Use **Space** to mark a pilot computer and **A** to assess it. After
   assessment, the tree stays open. **Enter** on a remote computer opens host
   management. In review, press **P** then **Y** to deploy or upgrade the marked agent.
   Use **S** separately to scan the marked computers.
   To assess one discovered computer from the CLI, use
   `wu-fu.exe --host pc01.example.test --assess` with its actual listed FQDN.

Each domain appears as a group. Disabled accounts, missing or out-of-domain
DNS names and the controller's computer account are listed with a skip reason.
Use `--local` for the controller. An explicit host mapped to the same FQDN
retains its token and credential override and shares selection across groups.
Use the FQDN or a defined token with `--host`. When a domain is configured,
an unlisted name is rejected. Use `--no-config` for an independent operation.
Use **D** in review to refresh directory membership.

## Workstation GPO settings

For automatic RDA deployment to Windows 10 and 11, use the included
[New-WuFuGPO.ps1](New-WuFuGPO.ps1) helper or configure the three settings manually.

### Create the GPO with PowerShell

On a domain management computer, open **Windows PowerShell 5.1** with an account
that can create and edit GPOs. Install the RSAT Group Policy Management and AD DS
tools if needed. The script uses the GroupPolicy, ActiveDirectory and NetSecurity modules.

From the extracted WU-FU folder, replace `192.168.1.10` with the controller's fixed
IPv4 address as seen by the workstations. Preview first, then create the policy.

```powershell
.\docs\New-WuFuGPO.ps1 -ControllerIP 192.168.1.10 -WhatIf
.\docs\New-WuFuGPO.ps1 -ControllerIP 192.168.1.10
```

The script creates **WU-FU - Workstation Management** in the signed-in user's
domain and leaves it **unlinked**. It refuses to overwrite an existing GPO.
Use `-Name 'WU-FU Pilot'` for another name and `-RdaPort 55110` if you changed
`port` in `wu-fu.conf` to 55110.

Review the GPO in **Group Policy Management** (`gpmc.msc`). It enables the IPv4
WinRM listener and adds Domain profile rules for WinRM (TCP 5985) and the RDA
executable (TCP 54322 by default), both scoped to the controller. Check for
other rules that already allow broader access. Link the GPO to a pilot workstation OU.

The helper sets WinRM startup to Automatic under **Computer Configuration →
Preferences → Windows Settings → Registry**. After policy applies, restart the
pilot workstation if WinRM is stopped. Unlinking the GPO does not reset this
startup preference. In WU-FU, mark the workstation and press **A** to assess it.

### Configure the GPO manually

1. **Start WinRM automatically**

   Computer Configuration → Policies → Windows Settings → Security Settings → System Services → Windows Remote Management (WS-Management)

   Select **Define this policy setting** and set the startup mode to **Automatic**.

2. **Enable the WinRM listener**

   Computer Configuration → Policies → Administrative Templates → Windows Components → Windows Remote Management (WinRM) → WinRM Service → Allow remote server management through WinRM

   Select **Enabled**, set **IPv4 filter** to `*` and leave **IPv6 filter** empty for IPv4-only access.
   These filters select the workstation's listening addresses. Set the controller's IP address in step 3.

3. **Allow WinRM from the WU-FU controller**

   Computer Configuration → Policies → Windows Settings → Security Settings → Windows Defender Firewall with Advanced Security → Inbound Rules → New Rule

   Create a **Custom** rule named `WU-FU - WinRM` for **TCP** local port **5985**.
   Under **Scope → Remote IP addresses**, select **These IP addresses** and add only the controller's IPv4 address.
   Choose **Allow the connection** and select only the **Domain** profile.

WU-FU creates the RDA firewall rule during deployment (TCP **54322** by default).
If domain policy ignores local firewall rules, allow that port from the controller in Group Policy too.

## AD credentials and inventory

Open **F9 → Options → Credential manager** to see a usage summary for the
highlighted entry. **U** opens the full list. Use the arrow keys, PgUp/PgDn
or Home/End to scroll, then Esc to return.

The manager checks the loaded inventory and the current configuration file,
including host definitions outside the active filter, the global AD default
and SMTP reporting. Discovered hosts show the domain they inherit a credential
from. A host with an override appears under its own credential. Excluded AD
objects are marked. Other configuration files are outside this check.

Run `wu-fu.exe --credentials` for a file-only check of the adjacent `wu-fu.conf`,
or `wu-fu.exe --credentials --config FILE` for another inventory. This works
without binding to AD. The standalone list omits hosts known only through
discovery. A missing or unreadable file produces a warning.

| Key | Action |
| --- | --- |
| **Insert** | Choose **1** Windows, **2** SMTP, **3** SSH password or **4** SSH private key. Enter a unique name, username and credential. |
| **Enter** | Confirm editing the selected entry. Press Enter to keep the username or type a replacement. Supply a new password or private key file. |
| **U** | Review the domains, hosts and settings that reference the selected name. |
| **Delete** | Review the usage warning and affected entries. **Esc** cancels. **Y** removes the vault entry and leaves configuration references in place. If usage changed during confirmation, review it again. |
| **R / Esc** | Refresh the list or return. |

Names use up to 64 ASCII letters, digits, dots, underscores or hyphens and
start with a letter or digit. The manager lists only WU-FU Generic Credentials
in the current Windows user's vault. Stored passwords and private keys
stay hidden. Use separate names for accounts with
different purposes. The configuration contains references only.

To run the controller under a standard Windows account, create a Windows
entry called `ad-reader` with the username `EXAMPLE\wu-reader` and
its password. Configure one or more domains under the same controller profile.

```ini
[global]
credential=ad-reader

[domain:example.test]
dn="OU=Servers,DC=example,DC=test"

[host:files]
address=files.example.test
credential=server-admin
```

The global reference supplies the default AD lookup identity, including **D**
discovery of the joined domain. A domain's `credential=NAME` overrides that
default.
Discovered hosts inherit the domain reference for remote administration.
A host reference overrides that inheritance for its own endpoint. Unrelated
static hosts and local operations do not inherit the global AD reference.
Without an applicable reference the current Windows identity is used.

The account used to start WU-FU owns the credential vault, controller
certificate, pins, plans and reports. The AD credential does not elevate
the local process or replace the controller certificate for RDA communication.
Grant only the directory access and remote administration rights needed.
Avoid saving a Domain Admin password in an everyday desktop account's vault.

For **SSH private key**, enter the SSH username and the full path of a local
file such as `C:\Users\admin\.ssh\id_ed25519`. Enter only the path. WU-FU
copies the original file bytes into the current user's Windows Credential
Manager. The source file stays in place. Protect it separately. Changing that
file later requires importing it again. The [vault size limit](https://learn.microsoft.com/en-us/windows/win32/api/wincred/ns-wincred-credentialw)
is **2,560 bytes** including headers and line endings. Larger keys are rejected.

The importer checks the file format and accepts a single OpenSSH private key
or a PEM key in EC, RSA or PKCS#8 format. Encrypted OpenSSH and encrypted
PKCS#8 files keep their encryption. For [Linux assessment over SSH](ssh.md),
use a separate SSH password reference for the passphrase.

A reference shared by domains and hosts is checked once per interactive
startup. The prompt appears only for missing entries. If a password changes,
use `wu-fu.exe --set-credential example.test` to replace it before lookup.
Explicit CLI actions such as `--assess` or `--scan` and redirected runs do
not prompt. Configure credentials under the same Windows account first.

Use DNS names for static domain hosts. A configured host credential takes
precedence over a domain reference for that same FQDN.

```ini
[host:FS01]
address=fs01.example.test
credential=servers

[group:Servers]
hosts=FS01,fs02.example.test
```

Every explicit host definition appears under **Custom hosts**, even if it
also belongs to a static group or OU. Duplicate views share marks and results.
Review all definitions before running an unfiltered command. Earlier releases
could omit hosts outside static groups.

The AD module uses domain DNS names and Kerberos over WinRM for remote setup. Select it with
`module=ad` in the global section.

## Custom hosts and agent-only management

For a workgroup PC or a server outside your trusted domain, use the built-in
module with a manually installed RDA. No domain membership, Kerberos, WinRM
or Windows password is required for agent-only operations.

1. In the full host tree, choose **F2 → Add host** or press **Insert**. Enter a
   stable name and an IPv4 address or DNS name. IPv4 selects **Agent only**.
   For DNS names choose **Agent only** or **Domain**.
2. For **Domain** hosts, use **F2 → Assign credential** (**C**) to
   select or clear a Windows credential. **Insert** or **F2** creates one
   in Windows Credential Manager. Press **Enter** on the highlighted name to
   assign it or **Esc** to leave the host unchanged. For **Agent only** hosts,
   **C** displays a reminder that the RDA uses certificates. Any existing
   credential reference remains unchanged and is ignored.
3. Use **Shift+F9** and confirm with **Y**. To remove
   a host, highlight it, press **Delete**, confirm and save. This also removes
   the token from static groups. The agent, saved pairing, credential and any
   AD computer object remain intact.

The equivalent configuration for an agent-only computer is

```ini
[host:SHOP01]
address=192.0.2.42
management=agent
```

In a file, IPv4 implies `management=agent`. DNS names default to
`management=kerberos`. Add `management=agent` explicitly for standalone DNS
hosts. Use `--host SHOP01` or `--host 192.0.2.42` to select this entry. With only agent-only tokens
selected, the controller skips configured directory lookups.

**Already paired?** Use the exact name from **Controller options**. The saved
fingerprint belongs to that name and survives address changes. If assessment
shows **Enroll first**, compare the name and fingerprint with the target,
then use **F4 → E** to [enroll](#install-the-rda-without-winrm). WU-FU never
falls back to WinRM for this mode. **A** checks the agent, **S** scans and
the usual install and restart commands use the same pinned connection.
Use **P** for a [signed upgrade](#signed-agent-upgrades) and **F4 → V** for agent status.
First installation, repair and removal require local administration.

## Assessment and deployment

The controller initiates each connection and pulls status and scan results.
There is no agent callback or registration listener on the controller.
In the tree, mark computers or OUs and press **A** to assess them.
The OU tree stays open and shows progress beside each computer. Group rows
summarize the number assessed and the numbers ready for deployment or
scanning, including folded descendants. During a check you can navigate,
fold OUs, use **F3** for details and change marks for the next action. The
current assessment keeps its original set of computers.

After assessment, **1** marks hosts ready for deployment or upgrade and **2** marks
all hosts ready to scan. These keys replace marks across the entire inventory
using the latest result for each computer, including earlier assessments
of other OUs. If there are no matches, marks stay unchanged. Neither key
starts work. Adjust marks with **Space** and review the count before **P** or **S**.
Pairing, skipped and failed states remain separate.

**P** deploys without a scan, even with `deploy_missing=no`. You can mark
individual computers or a whole OU without assessing first. With no marks,
**P** targets the highlighted computer. Local and ineligible targets are excluded. Review the
count and confirm with **Y**, or cancel with **Esc**. The confirmed list is
fixed while work runs under the configured parallel limit. The tree shows
progress and the resulting readiness. Select a host and press **F3** for details.

Deployment installs missing agents, pairs verified same-owner agents and
upgrades older compatible agents unless `--no-upgrade` was specified.
It verifies the saved identity and the expected version after an upgrade,
leaves current or newer releases in place, and skips conflicting owners or
broken secure channels. **S** remains a separate scan action.

## Install the RDA without WinRM

Use this route for a standalone or domain computer where you can run a program as a local
administrator but PowerShell remoting is unavailable. You need Windows
PowerShell 5.1 locally on the target and a network route from the controller
to the RDA. Use a matching release on both computers. Copy fingerprints
through a trusted channel, such as directly from each machine's console.
Each fingerprint is 64 hexadecimal characters. Private keys stay on their
own machines.

**1. On the controller**, run this as the Windows user who will manage updates.
It creates the controller certificate on first use and prints its SHA-256
fingerprint. Running it again shows the same fingerprint. The command reads
the lifetime from the adjacent `wu-fu.conf` without starting discovery or jobs.
Use `--config FILE` to select another file or `--no-config` for 24 months.

```powershell
.\wu-fu.exe --init-controller
```

**2. On the target**, copy `wu-fu-rda.exe`, `wu-fu-sha256sums.txt` and `wu-fu-sha256sums.txt.sig` from the
verified release into an administrator-controlled folder. Open PowerShell as
administrator there. Replace the quoted text with the controller fingerprint
and `192.0.2.10` with the **controller's source IPv4 address as seen by the target**.

```powershell
.\wu-fu-rda.exe --install --controller-pin "CONTROLLER_SHA256" --controller-ip 192.0.2.10
```

By default, the manual installer uses the current firewall profile of the
network adapter Windows would use to reach `--controller-ip`. This works with
multiple adapters, including a VPN. The installer prints the selected profile.
If Windows cannot identify a single profile, installation stops before making
changes. Specify a profile explicitly and retry.

| Append to the install command | When the rule applies |
| --- | --- |
| `--firewall-profile domain` | Domain-authenticated networks |
| `--firewall-profile private` | Private networks |
| `--firewall-profile public` | Public networks |
| `--firewall-profile domain,private` | Either listed profile. Any combination of the three names works. |
| `--firewall-profile all` | All profiles, including Public |

The rule always restricts access to the controller IPv4 address, RDA program
and TCP port. Automatic selection happens once during installation. A change
of network or an upgrade does not expand the rule. For laptops, select only
the profiles where the controller needs access. Automatic deployment through
Kerberos still creates a Domain-only rule.

For a custom initial RDA lifetime, append `--certificate-lifetime-months 36`
to the install command. The default is 24 months. Subsequent renewals use
the controller's current setting.

The installer checks the package, creates a certificate, installs and starts
the `wu-fu-rda` service and adds a firewall rule on the selected profile for that
controller address on TCP 54322. It prints the **RDA** fingerprint. Use
`.\wu-fu-rda.exe --show-pin` on the target to see it again. Installation
leaves any existing agent and its owner untouched.

**3. Back on the controller**, select the target in the tree, press **F4**,
then **E** and enter the RDA fingerprint. Alternatively, run the following
command with the target's full DNS name or the exact host token you normally
use in your inventory.

```powershell
.\wu-fu.exe --host pc01.example.test --enroll "RDA_SHA256"
```

WU-FU requests status over mutual TLS. It saves the pairing only after the
RDA proves its identity and accepts this controller. It won't overwrite a
different saved fingerprint. Enrollment starts no scan or update. Mark the
computer and press **A** to assess it, then **S** to scan.

For a custom port, use the same `--port N` on both installation and
enrollment commands and set `port=N` in `wu-fu.conf` for later sessions.
If the connection fails, check the target address, active firewall profile,
controller address, port and both fingerprints. You can repeat step 3.

Scans, installs and restarts use the paired agent directly. Use
`management=agent` to keep all operations on the agent channel.
Workgroup discovery is unavailable. Add each standalone host manually.

## Signed agent upgrades

For an existing **0.2 or newer** agent, keep the newer portable files together on
the controller. Mark a paired host, press **A** to assess, then **P** and **Y**
to upgrade without scanning. **S** can upgrade before a scan. Both honor
`auto_upgrade=no` or `--no-upgrade`. The RDA needs no internet connection,
Windows credentials or WinRM for this transfer. Only the RDA service restarts.

The controller verifies the package and sends the manifest and signature
over the pinned connection. The installed agent verifies them independently
against its embedded release keys before accepting any binary. It requires a
strictly newer version, a bounded length, the exact SHA-256 for the RDA and
matching executable version metadata. A rejected transfer stops the operation.
There is no fallback to another transport on signature or channel failure.

Agents that support the unified manifest receive the same signed file as the
portable release. Older agents receive the signed Windows-only entries during
upgrade. Both formats verify the same Windows RDA. No intermediate release or
manual changes to the checksum file are needed.

The installed agent stages the verified files under `%ProgramFiles%` and runs
its built-in maintenance procedure. Active jobs, outstanding restart tickets and
key changes block the upgrade. The service retains the settings, certificates,
firewall scope and receipt. The controller checks the original pin and exact
build after reconnecting. If startup fails, the installer attempts to restore
the previous binary and its matching manifest and signature. If confirmation
is lost, assess again before retrying. Check `%ProgramFiles%\wu-fu-stage-*\failure.txt`
on the target for a failed maintenance attempt.

**Coming from 0.1.x?** Those agents lack the signed transfer protocol. A domain
host can use its existing Kerberos upgrade once. On other hosts perform the
[local upgrade](#upgrade-in-place) once. A saved pairing remains valid.

## Upgrade or remove the RDA without WinRM

Finish any scans, installations, pending restarts and recovery work for the
host first. Keep it out of new jobs during maintenance. In particular, older
agents can't signal an active update to the local installer.

On the **target**, open PowerShell as administrator in a trusted, extracted
release folder. Use the portable copy of `wu-fu-rda.exe` outside
`%ProgramFiles%\wu-fu-rda` so Windows can replace or delete the service binary.
Both commands read the installed settings. Neither needs credentials, a
controller connection or new fingerprints.

### Upgrade in place

Copy the newer `wu-fu-rda.exe`, `wu-fu-sha256sums.txt` and `wu-fu-sha256sums.txt.sig` together.

```powershell
.\wu-fu-rda.exe --upgrade
```

WU-FU verifies the package and installed identity, replaces the executable
and starts the service. It keeps `agent.json`, the controller IP, port,
certificate, pairing and installation receipt. A matching build is a no-op.
Downgrades and conflicting same-version binaries are rejected. If startup
fails, WU-FU attempts to restore the previous executable. If it cannot verify
the restored file, it reports where it kept the backup.

Use **A** on the controller to check the new version. No re-enrollment is
needed. Use `--install` only for a fresh installation.

### Remove the agent

```powershell
.\wu-fu-rda.exe --uninstall
```

This immediately removes the local service, executable, settings, installation
receipts, matching firewall rule, certificate and private key. Other files
and installed Windows updates stay in place. Keep the command printed after
successful removal. The controller still remembers the old fingerprint.

On the **controller**, use the original Windows profile. Highlight the host,
press **F4**, then **Delete** and compare the fingerprint with the one printed
by the uninstaller. You can also use the [pairing list](#manage-controller-pairings)
or supply the original host token or DNS name and the old fingerprint on the command line.

```powershell
.\wu-fu.exe --host pc01.example.test --forget-agent "OLD_RDA_SHA256"
```

This clears only the matching saved fingerprint. It refuses to remove a
different pin or one associated with an unfinished plan in the active
recovery file. It leaves inventory, history and credentials intact. If you
install the agent again, [pair the new fingerprint](#install-the-rda-without-winrm).

## Manage controller pairings

Open **F9 → Options → Controller options** while workers are idle. The top
of the screen shows your controller's SHA-256 fingerprint. The list includes
every saved RDA pairing in this Windows profile, even for retired computers
outside the current inventory. Highlight a row to see its full fingerprint
and the configured address, if known.

| Key | Action |
| --- | --- |
| **Insert** | Enter a host token or DNS name and paste the target's RDA fingerprint. WU-FU verifies both certificates over mutual TLS before saving. |
| **Space** | Mark or unmark a pairing and move down. |
| **+ / - / \*** | Mark all, clear marks or invert marks. Both the main keyboard and keypad work. |
| **Delete** | Review all marked pairings, or the highlighted pairing if none are marked. Use **PgUp/PgDn** to review individual fingerprints. **Y** confirms the entire selection. **Esc** cancels. |
| **R** | Refresh the saved list and clear marks. |
| **C** | Rotate the controller certificate for all saved pairings or resume an interrupted rotation. |
| **L** | Set the lifetime in months for future controller and RDA certificates. Use Options → Save settings to keep it. |
| **B** | Back up the controller and all saved agent pairings, including unmarked hosts. |
| **V** | Verify a backup and inspect the controller fingerprint, expiry and pairing count without installing it. |
| **T** | Restore a backup after checking its fingerprint. |
| **Esc** | Return to the previous screen. |

With an inventory loaded, Insert uses its host names and addresses. Before
discovery you can pair by DNS name. Pairing is separate from adding a host to
the inventory. An existing fingerprint cannot be overwritten by Insert.

Forgetting a pairing removes the saved fingerprint from this controller
profile. The remote service stays installed. Verify the host and fingerprint
before forgetting an agent. If any selected pin has changed or any selected
host has unfinished work in the active recovery file, review that issue first.

## Rotate the controller certificate

Both certificates default to 24 months. **Controller options → L** sets
the [certificate lifetime](configuration.md#certificate-renewal) for future
issuance and renewal. Changing the setting leaves existing keys and expiry
dates intact. WU-FU checks the renewal window after
authenticated agent work, including scheduled runs. The default is **90 days**.
Set **F9 → Options → RDA settings → Renew certs (days)** and **Controller rotation**,
then use **Save settings** to keep your choices. Review-only startup makes no
connections to agents. An offline laptop must reconnect before either certificate
expires. Schedule regular assessments if patch cycles are infrequent.

**Before rotating**, remember that older backups cannot authenticate to
agents that have switched keys. Create and verify a fresh backup after
rotation. Automatic renewal logs the warning and continues unattended.

### Gradual rotation (default)

1. Upgrade older agents while the current keys still work. Finish any saved
   installation or recovery work. Open **F9 → Options → Controller options**.
2. Press **C** and confirm with **Y** to rotate manually. This tries every
   saved pairing regardless of marks. Automatic gradual rotation starts with
   the agents contacted in the batch. Other agents remain pending.
3. The new controller certificate becomes primary. For each pending host the
   controller uses its previous identity to propose the new fingerprint.
   The RDA verifies possession of the new key over a second mutual TLS
   connection before saving the change. The controller reconnects to check it.
4. Controller options shows the verified count, total and pending count.
   **ACTIVE** hosts can run jobs. A **PENDING** host retries the handoff on
   the next assessment, connection, deployment, scan or installation. Press
   **C** to retry the remaining hosts together. An offline, busy or untrusted
   host stays pending. Check the update log for the reason.
5. Press **B** to back up both controller keys, pairings and rotation progress,
   then **V** to verify. Make another backup after renewal finishes. The
   previous controller certificate remains in the Windows store. Agents that
   have switched reject it.

The controller initiates connections. There is no background polling. Resolve
pending agents before starting another rotation. Forget a retired host only
after checking the fingerprint. Forgetting a pairing leaves that agent installed.

### Upgrade an older RDA during rotation

If a pending agent predates certificate rotation, **A** shows **Upgrade**
after verifying its original pairing. Assessment leaves the agent installed
as it is. Keep both controller keys and the saved pairing.

1. Enable **Options → RDA settings → Auto-upgrade RDA**. Mark the affected
   hosts and press **P**, then **Y**. This upgrades the RDA without scanning.
   An upgrade-enabled scan also performs this step.
2. WU-FU authenticates with the previous controller certificate and checks
   the original RDA fingerprint. The usual Kerberos upgrade preserves that
   pairing. WU-FU verifies the new build and its fingerprint before handing
   off to the new controller key. A failed upgrade leaves the host pending.
3. Reassess with **A** to refresh readiness and domain controller health.
   Check **Controller options** for remaining hosts. Create and verify a
   fresh backup when rotation finishes.

If WinRM is unavailable, [upgrade locally](#upgrade-in-place), then reassess.
An expired key or mismatched fingerprint still requires separate recovery.
Retrying rotation with **C** alone never installs software.

### Strict rotation

Select **strict** to require all saved agents to be online, trusted, idle
and capable of rotating before the controller creates a new key. This
preflight includes hosts outside the current selection. If interrupted after
the preflight, press **C** to finish before further remote work. Changing
the preference only affects the next rotation.

Both modes support `wu-fu.exe --rotate-controller` with an optional
`--config FILE` or `--no-config`. WU-FU saves a protected journal in
`%LOCALAPPDATA%\wu-fu\controller-rotation.dat`. Keep the journal and both
keys until completion. If a reply was lost, WU-FU checks the new key first.

### Automatic RDA renewal

After workers finish, WU-FU checks the expiry of each contacted agent's TLS
certificate. Saved unfinished work defers renewal to preserve recovery pins.
The RDA creates a new non-exportable machine key. The controller records
its proposed fingerprint over the existing authenticated connection before
activation, then verifies a new connection. **RENEW RDA** marks an interrupted
handoff. On next contact WU-FU accepts only one of those two recorded
fingerprints and reconciles the result. Upgrade agents without renewal support.
If trust has already expired, see the recovery guidance below.

## Back up or move the controller

The controller proves its identity to each agent with a certificate and
private key. It uses saved agent fingerprints to verify the other end.
**A full backup preserves both sides of that pairing.** You can restore it
after reinstalling Windows or moving to a different domain PC.

Open **F9 → Options → Controller options** while the original PC is available.
Press **B** to save the controller certificate, its private key and every saved
Windows and Linux agent fingerprint in the current Windows profile. Linux
entries use the address and SSH port as their identifier. The backup includes
their associated SSH host fingerprints and pending certificate changes.
Standalone SSH trust records and login credentials stay outside the archive.
Create a new backup with 0.2.6 or newer to include Linux pairings. Verify it
before retiring the original PC.

### Moving to another Windows installation

1. Finish active jobs and recovery work. Record the controller fingerprint,
   source IPv4 address and agent port separately. Pause scheduled runs on the old PC.
2. Press **B**, enter a new path ending in `.wufubak` and set a unique
   passphrase of at least 12 characters. Backups never overwrite a file.
   Store the passphrase separately. It cannot be recovered by WU-FU.
3. Press **V** and open the backup. Confirm that it says **Full controller
   identity** and check the fingerprint, expiry and number of agents.
   Repeat the backup after adding or forgetting agents and after certificate
   changes. A backup during rotation includes both controller identities and
   the remaining hosts. Restore it into an empty controller profile.
4. On the new PC, sign in as the account that will run WU-FU. Start
   `.\wu-fu.exe --no-config --review` and press **F9 → Options → Controller
   options → T**. Restore **before** creating a controller or deploying
   agents. Compare the fingerprint with the original and confirm with **Y**.
   Restore adds missing pins. It refuses to overwrite a different controller
   or conflicting host fingerprints, and keeps additional same-controller pins.
5. Copy `wu-fu.conf` separately to preserve aliases, inventory and port.
   Recreate any Windows Credential Manager entries you need. The archive
   excludes configuration, passwords, queue state, saved plans, reports and logs.
6. Shut down the old controller before reusing its source IPv4 address.
   The installed RDA firewall rule is scoped to that address. If it changes,
   arrange an equivalent rule for the new source and review the address in the
   agent settings before remote maintenance. Restore does not edit the agents.
7. Assess one host with **A** and scan it with **S** before re-enabling
   scheduled jobs. Retire the old identity securely. A restored copy can
   manage the same computers while the original key remains valid.

The same operations are available on the command line. Each opens an
interactive passphrase prompt and skips inventory loading and startup actions.

```powershell
# On the old controller
.\wu-fu.exe --backup-controller "D:\Backups\patch-controller.wufubak"
.\wu-fu.exe --verify-controller-backup "D:\Backups\patch-controller.wufubak"

# On the replacement
.\wu-fu.exe --restore-controller "D:\Backups\patch-controller.wufubak"
```

Backups preserve the original expiry. Rotate before the certificate expires
and make a new backup after rotation.

## Host administration

Press **F4** on a remote computer in review to manage it.

| Key | Action |
| --- | --- |
| **A** | Assess deployment readiness for this host. |
| **K** | Save or replace the configured Windows credential. Confirm with **Y**, enter `DOMAIN\user` or `user@domain` and type the masked password. Esc cancels. |
| **V** | Inspect the service over WinRM or query the paired agent in agent-only mode. Compare the reported owner with the local controller fingerprint. |
| **E** | Enroll a manually installed agent using its SHA-256 fingerprint over mutual TLS. |
| **Delete** | Forget the saved agent pairing on this controller. Check the displayed host and full SHA-256 fingerprint before pressing **Y**. |
| **P** | Deploy or upgrade the agent without scanning. Confirm with **Y**. The service and controller retain their own private keys. |
| **C** | Verify a pinned connection. If the local pin is missing, recover it via authenticated WinRM only for an existing agent owned by this controller. |
| **R** | Confirm a same-owner repair with **Y**. A conflicting pin or owner blocks repair. |
| **U** | Uninstall this controller's paired agent from the managed host. Confirm with **Y** or cancel with **Esc**. |
| **Esc** | Return to the review screen with the original selections. |

On the main screen, **U** removes agents from the marked computers in the current
view, or the highlighted computer if none are marked. Confirm once for the batch.
Windows removal requires the pinned RDA to respond and Kerberos WinRM administration
to be available. WU-FU checks the active recovery file, agent status, enrolled
owner, agent pin, service path and firewall rule. It removes the service, matching
firewall rule, RDA certificate and key, executable and settings. Other files
are left in place. The controller forgets the pairing only after successful
removal. Inventory definitions and Windows Credential Manager entries remain.
Removal does not uninstall Windows updates. Inspect any reported partial failure
before attempting another deployment.

**F9 → Options → Installation settings → Auto-uninstall RDA** defaults to
`auto_uninstall_rda=no`. Enabling it authorizes the same verified removal
after each successful remote installation job, including scheduled runs,
hosts that were already up to date and agents deployed before the job.
The choice is saved with the job for recovery. Assessment, deployment,
scan-only and reboot-only commands leave the RDA installed.

WU-FU waits for the final pass and any required reboot checks. It keeps
the agent if work is unfinished, skipped, failed, awaiting reboot, or in
HOLD for that host. A removal failure appears as a warning in the log
and report. Installed updates keep their recorded outcomes. Deploy the RDA
again before the next scan or enable `deploy_missing=yes` for scans.

For a new host, use **K** if needed, **V** to confirm the service is absent,
then **P**. Check for the mutual TLS success message and verified fingerprint.
The host menu never starts an update scan. Return to review, select the desired
hosts with **Space** and press **S** to scan. Ownership reset remains a separate
explicit CLI action. No host action accepts a new pin from an unverified TLS peer.

You can also use **Control Panel → Credential Manager → Windows Credentials →
Add a generic credential** and enter `wu-fu/example.test` as the address. Run
wu-fu under the same Windows account. The WinRM client retrieves just that
[named credential](https://learn.microsoft.com/en-us/windows/win32/api/wincred/nf-wincred-credreadw)
on demand. A missing or unreadable named entry stops administration without
falling back to another account. Only use trusted configuration files.

## Remote trust and recovery

AD hosts use Kerberos WinRM over TCP 5985 for automatic enrollment, inspection,
repair, reset and legacy upgrades. Normal operations and [signed upgrades](#signed-agent-upgrades)
use pinned mutual TLS. Use `--no-upgrade` to skip older versions.
Obtain the initial package from a trusted source.

The persistent `wu-fu-rda` service runs as LocalSystem under
`%ProgramFiles%\wu-fu-rda`. Enrollment creates a Domain-profile firewall
rule for the agent executable and the controller's source IPv4 address
(TCP 54322 by default). The paired controller can request status, scans and
installation of specific updates by ID and revision with an optional restart
after a successful pass. Reboot-only requests require the current RDA instance
and a Windows Update reboot pending on the target. Protect the controller key.
For a network using a different firewall profile, arrange an equivalent
controller-scoped rule on the target before using the agent.
It runs the [Windows Update Agent search](https://learn.microsoft.com/en-us/windows/win32/api/wuapi/nf-wuapi-iupdatesearcher-search)
locally. A scan can take up to 30 minutes. No temporary deployment mode yet.

Both ends require TLS 1.2 or 1.3 and check the enrolled SHA-256 certificate
fingerprint, expiry and authentication role. The controller's
key belongs to the current Windows user, with certificate in CurrentUser\\My
and fingerprints under `%LOCALAPPDATA%\wu-fu`. The RDA generates its own
non-exportable key in LocalMachine\\My and records pins in `agent.json`.
Use the same controller machine and Windows profile unless you
[restore a full backup](#back-up-or-move-the-controller).
Check pending rotations regularly and reconnect offline hosts before expiry.

| Observation | Action |
| --- | --- |
| No local pin | Skip. Use `--inspect` and deploy only when absent. |
| Trusted, older compatible service | Use signed transfer for 0.2+ or Kerberos for legacy domain agents. Reconnect and verify the pin and version. `--no-upgrade` skips older agents. |
| Current or newer compatible service | Scan without changing it. Never downgrade. |
| Connection failure, changed certificate, unrecognized service, or unsupported protocol | Skip that host and continue. Inspect before taking action. |
| Same owner, stopped service, missing binary, lost local agent pin or expired agent certificate | Use `--repair` on one host. It checks owner, known pin, port and address. It reuses valid keys and replaces a lost or expired RDA key. |
| Different controller, changed agent pin or controller address | Leave untouched unless an administrator has independently verified the transfer and explicitly requests reset. |

```powershell
.\wu-fu.exe --host srv01.example.test --inspect
.\wu-fu.exe --host srv01.example.test --repair
# Only for an authorized transfer or reset. Supply the entire old Owner hash.
.\wu-fu.exe --host srv01.example.test --reset-agent <OLD_OWNER_SHA256>
```

Replace the placeholder before running the last command. Reset checks the
expected owner against the target over authenticated WinRM, replaces the enrollment
settings, generates a fresh agent key, and replaces the firewall scope.
It does not delete unrelated files or certificates. Retired certificates
remain in the store for administrator review. If the owner cannot be verified,
the service path is unexpected, or a newer binary is installed, automatic
replacement is refused. A missing or expired controller key requires recovery
of the original identity or explicit re-enrollment from a new Windows profile.
The installer attempts rollback on service startup failure. Verify connectivity
after changes. Remote deployment still needs validation in a Windows domain lab.
