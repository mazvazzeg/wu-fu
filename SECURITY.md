# Security

## Reporting a vulnerability

Please use GitHub's private vulnerability reporting option under **Security** if enabled. Otherwise, ask for a private contact channel in a public issue without posting technical details. Include the affected build, a minimal reproduction using synthetic hosts, and the expected and observed behavior in the private report.

Omit passwords, SSH keys, certificates, enrollment data, recovery files, domain inventories and identifiable logs. The maintainer should enable private reporting before opening the repository to the public.

## Operational boundaries

- Use WU-FU only on systems you administer. Start with one test host and a maintenance window. Keep administrative rights scoped to the intended computers.
- Protect the controller account and the folder containing its executables, configuration, logs and plans. Anyone who can replace those files may influence privileged operations.
- Automatic enrollment and legacy domain upgrades use authenticated Kerberos remoting. For [manual enrollment](docs/active-directory.md#install-the-rda-without-winrm), verify both fingerprints through a trusted channel. Restrict WinRM and RDA access to the controller. Agent requests use mutual TLS and pinned identities. Investigate an ownership or certificate mismatch before re-enrollment.
- The Windows agent runs as LocalSystem and the Linux agent runs as root. Protect the controller's private key, the Windows user profile holding its credentials and the Linux state directory at `/var/lib/wu-fu-rda/`. Configuration files contain credential references and can disclose sensitive inventory.
- Verify SSH fingerprints independently before accepting them. Use scoped root access for deployment and removal. Restrict the RDA port to the controller. Check [Linux file labels](docs/ssh.md#linux-rda-files-and-selinux) if systemd cannot start the agent.
- Treat [controller and agent logs](docs/operations.md#update-logs) as sensitive. They may identify hosts, package versions, update sources and replication partners. Review and redact excerpts before sharing them.
- Controller keys permit encrypted export. Anyone with a [controller backup](docs/active-directory.md#back-up-or-move-the-controller) and its passphrase can act as that controller. Restrict access to the Windows profile, keep the backup offline and store its passphrase separately. Never commit a backup or put the private key or passphrase in `wu-fu.conf`.
- [Certificate renewal](docs/active-directory.md#rotate-the-controller-certificate) runs after remote work. Each agent requires the current authenticated controller to nominate the next certificate and proof of possession of the new key. Pending agents still trust the previous controller. A mid-rotation backup contains both keys. Use independent administrative recovery if you suspect compromise.
- WU-FU stages a replacement RDA fingerprint through the existing pinned connection and verifies the new certificate before dropping the old pin. Reconnect offline agents before either certificate expires. Refresh the encrypted backup after every key change.
- WU-FU protects the whole `.wufubak` file with AES-256-GCM and a fresh salt and nonce. It derives the key using PBKDF2-HMAC-SHA256 with 600,000 iterations. Restore accepts only a verified backup and prompts for confirmation of the controller fingerprint.
- Treat reports and email recipients as sensitive. Review the [email settings](docs/automation.md) before enabling delivery.
- Use a trusted source for the initial download. The [signed checksums](README.md#verify-the-download) cover the controller and both agents. The ZIP checksum is unsigned. During [Windows](docs/active-directory.md#signed-agent-upgrades) and [Linux](docs/ssh.md#upgrade-a-paired-linux-rda) agent upgrades, the installed RDA independently checks the release signature and rejects altered packages, even over an authenticated controller connection. During initial Linux deployment, the controller checks the signed hash and verifies the transferred file over the pinned SSH connection.

See [agent administration](docs/active-directory.md#host-administration) and [recovery procedures](docs/queues.md#recovering-an-interrupted-plan) before changing an enrolled system.
