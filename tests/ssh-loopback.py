"""Optional SSH integration check. Run after building Tests.csproj, with Paramiko installed."""
import logging
import socket
import subprocess
import threading
import time
from pathlib import Path

import paramiko


class Fixture(paramiko.ServerInterface):
    apt_installs = 0
    rpm_installs = 0
    reboots = 0
    audits = 0
    repairs = 0
    image_repairs = 0

    def __init__(self):
        self.user = ""
        self.logins = []

    def get_allowed_auths(self, username):
        return "publickey,password"

    def check_auth_password(self, username, password):
        self.logins.append(username)
        self.user = username
        if username == "lab" and password == "lab-password":
            return paramiko.AUTH_SUCCESSFUL
        return paramiko.AUTH_FAILED

    def check_auth_publickey(self, username, key):
        self.logins.append(username)
        self.user = username
        if username == "key-user" and key.get_name() in ("ecdsa-sha2-nistp256", "ssh-ed25519"):
            return paramiko.AUTH_SUCCESSFUL
        return paramiko.AUTH_FAILED

    def check_channel_request(self, kind, chanid):
        return paramiko.OPEN_SUCCEEDED if kind == "session" else paramiko.OPEN_FAILED_ADMINISTRATIVELY_PROHIBITED

    def check_channel_exec_request(self, channel, command):
        # Simulate known assessment and scan responses only. Never execute client commands.
        def respond():
            time.sleep(0.03)
            success = False
            if command.startswith(b"export LC_ALL=C\nuname -s"):
                if self.user == "key-user":
                    channel.sendall(b"Linux\nRocky Linux 9.8 (Blue Onyx)\n5.14\nx86_64\n1\n1000\n dnf\nrocky\n9.8\n-\n")
                else:
                    channel.sendall(b"Linux\nDebian 13\n6.1\nx86_64\n3661\n1000\n apt-get\ndebian\n13\n13.1\n")
                success = True
            elif command == b"cat /proc/sys/kernel/random/boot_id":
                channel.sendall(f"11111111-2222-3333-4444-55555555555{Fixture.reboots}\n".encode())
                success = True
            elif command.startswith(b"export LC_ALL=C\nfound=no") and b"list --upgradable" in command:
                assert b"--simulate" in command and b"--with-new-pkgs --no-remove upgrade" in command
                if Fixture.apt_installs:
                    channel.sendall((b"" if Fixture.reboots else b"#reboot\n") + b"#offers\nListing...\n#end\n")
                else:
                    channel.sendall(b"#offers\nListing...\ncurl/stable-security 8.0 amd64 [upgradable from: 7.0]\n#kept curl removal obsolete-lib:amd64\n#end\n")
                success = True
            elif b"/usr/sbin/update-grub" in command:
                assert command.startswith(b"sudo -S -p '' -- /bin/sh -c ") and b"/usr/sbin/update-initramfs" in command
                assert b"--configure" not in command and b"shutdown" not in command and Fixture.repairs == 1
                with channel.makefile("rb") as stream:
                    success = stream.readline(128) == b"lab-password\n"
                Fixture.image_repairs += 1
                channel.sendall(b"update-initramfs: Generating /boot/initrd.img-6.1.0-61-amd64\nwu-fu-initrd: refresh\n")
            elif b"audit=$(/usr/bin/dpkg --audit 2>&1)" in command:
                assert b"/boot/initrd.img-" in command and b"--configure" not in command
                if command.startswith(b"export LC_ALL=C\n"):
                    success = True
                else:
                    sudo = command.startswith(b"sudo -S -p '' -- /bin/sh -c ")
                    assert sudo or command.startswith(b"su - root -c ")
                    with channel.makefile("rb") as stream:
                        success = stream.readline(128) == (b"lab-password\n" if sudo else b"root-test\n")
                if Fixture.apt_installs:
                    Fixture.audits += 1
                if Fixture.audits >= 3 and not Fixture.repairs:
                    channel.sendall(b"#audit\n#pending initramfs-tools\n#missing 6.1.0-61-amd64\n")
                elif Fixture.repairs and not Fixture.image_repairs:
                    channel.sendall(b"#missing 6.1.0-61-amd64\n#broken /initrd.img\n")
                channel.sendall(b"#end\n")
            elif b"exec /usr/bin/dpkg --force-confold --configure -a </dev/null" in command:
                assert command.startswith(b"sudo -S -p '' -- /bin/sh -c ") and b"DEBIAN_FRONTEND=noninteractive" in command
                with channel.makefile("rb") as stream:
                    success = stream.readline(128) == b"lab-password\n"
                Fixture.repairs += 1
                channel.sendall(b"update-initramfs: Generating /boot/initrd.img-6.1.0-61-amd64\n")
            elif command.startswith(b"export LC_ALL=C\ndpkg-query") and Fixture.apt_installs:
                channel.sendall(b"curl|amd64|8.0|installed\n#end\n")
                success = True
            elif command.startswith(b"export LC_ALL=C\nrpm -qa") and b"|installed" in command and Fixture.rpm_installs:
                channel.sendall(b"openssl|x86_64|0:3.0-2|installed\n#end\n")
                success = True
            elif command == b"sudo -n -- /usr/bin/env LC_ALL=C PYTHONUNBUFFERED=1 /usr/bin/dnf -y --setopt=obsoletes=0 upgrade openssl-3.0-2.x86_64":
                Fixture.rpm_installs += 1
                channel.sendall(b"Running transaction\n  Upgrading   : openssl-3.0-2.x86_64     1/2\r\n")
                channel.sendall_stderr(b"private-output\n")
                time.sleep(0.8)
                channel.sendall(b"  Cleanup  : openssl-3.0-1.x86_64   2/2")
                success = True
            elif command.startswith(b"export LC_ALL=C\nrpm -qa") and b"\ndnf -q --refresh" in command and b"repoquery --upgrades" in command:
                # The RPM inventory usually exceeds the small SSH assessment response limit.
                for start in range(0, 1000, 200):
                    channel.sendall(b"".join(f"pkg{i}|noarch|0:1.0-1\n".encode() for i in range(start, start + 200)))
                if Fixture.rpm_installs:
                    channel.sendall(b"openssl|x86_64|0:3.0-2\n#offers\n#current\n#end\n")
                else:
                    channel.sendall(b"openssl|x86_64|0:3.0-1\n#offers\nopenssl|x86_64|3.0-2|baseos|12345\n#end\n")
                success = True
            elif b"WUFU-REMOVED" in command:
                assert command.startswith(b"sudo -S -p '' -- /bin/sh -c ") and b"lab-password" not in command
                assert b"--uninstall" in command and b"--show-pin" in command and b"B" * 64 in command
                with channel.makefile("rb") as stream:
                    assert stream.readline() == b"lab-password\n"
                channel.sendall(b"owner\n" if b"C" * 64 in command else b"WUFU-REMOVED\n")
                success = True
            elif b"WUFU-READY" in command:
                assert command.startswith(b"sudo -S -p '' -- /bin/sh -c ") and b"lab-password" not in command
                assert b"systemctl enable wu-fu-rda.service" in command and b"head -c 262144" in command
                with channel.makefile("rb") as stream:
                    assert stream.readline() == b"lab-password\n"
                    channel.sendall(b"WUFU-READY\n")
                    assert stream.read(262144) == bytes(range(256)) * 1024
                if b"54322 24 192.0.2.11" in command:
                    channel.sendall_stderr(b"private-output\n")
                    channel.send_exit_status(35)
                    channel.close()
                    return
                suffix = b" SOURCE-FILTER" if b"54322 24 192.0.2.10" in command else b""
                channel.sendall(b"B" * 64 + suffix + b"\n")
                success = True
            elif command == b"sudo -S -p '' -- /usr/bin/env LC_ALL=C /usr/bin/apt-get --simulate -q --only-upgrade -o Dpkg::Options::=--force-confold install curl:amd64=8.0":
                with channel.makefile("rb") as stream:
                    success = stream.readline(128) == b"lab-password\n"
                channel.sendall(b"Remv obsolete-lib:amd64 [1.2]\nInst curl [7.0] (8.0 stable)\n")
            elif command == b"sudo -n -- /usr/bin/id -u":
                success = self.user == "key-user"
            elif command in (b"sudo -S -p '' -- /usr/bin/id -u", b"su - root -c '/usr/bin/id -u'",
                              b"sudo -S -p '' -- /usr/sbin/shutdown -r +1",
                              b"sudo -S -p '' -- /bin/sh -c 'export LC_ALL=C DEBIAN_FRONTEND=noninteractive NEEDRESTART_MODE=a\nexec /usr/bin/apt-get \"$@\" 3>&2 </dev/null' wu-fu -y -q -o APT::Status-Fd=3 -o Dpkg::Use-Pty=0 --no-remove --only-upgrade -o Dpkg::Options::=--force-confold install curl:amd64=8.0",
                              b"sudo -S -p '' -- /usr/bin/apt-get -qq -o APT::Update::Error-Mode=any update",
                              b"su - root -c '/usr/bin/apt-get -qq -o APT::Update::Error-Mode=any update'"):
                with channel.makefile("rb") as stream:
                    success = stream.readline(128) == (b"lab-password\n" if command.startswith(b"sudo ") else b"root-test\n")
                if success and b"install curl:" in command:
                    Fixture.apt_installs += 1
                    channel.sendall(b"private-output\n")
                    channel.sendall_stderr(b"dlstatus:1:50.0:Retrieving file 1 of 1\npmstatus:curl:20.0:Unpacking curl\npmsta")
                    time.sleep(0.8)
                    channel.sendall_stderr(b"tus:curl:75.0:Configuring curl")
                if success and b"/shutdown" in command:
                    Fixture.reboots += 1
            if success and b"/usr/bin/id" in command:
                channel.sendall(b"0\n")
            channel.send_exit_status(0 if success else 1)
            channel.close()
        threading.Thread(target=respond, daemon=True).start()
        return True


def run():
    logging.getLogger("paramiko").setLevel(logging.CRITICAL)
    server_key = paramiko.ECDSAKey.generate()
    sessions = []
    with socket.socket() as listener:
        listener.bind(("127.0.0.1", 0))
        listener.listen()
        listener.settimeout(1)
        path = Path(__file__).parent / "bin/Release/net10.0-windows/win-x64/WuFu.Tests.exe"
        with subprocess.Popen([str(path), "--test-ssh", str(listener.getsockname()[1]), server_key.fingerprint]) as test:
            deadline = time.monotonic() + 90
            while test.poll() is None:
                if time.monotonic() > deadline:
                    test.kill()
                    raise TimeoutError("Test did not finish")
                try:
                    sock, _ = listener.accept()
                except TimeoutError:
                    continue
                fixture = Fixture()
                sessions.append(fixture)
                with paramiko.Transport(sock) as transport:
                    transport.add_server_key(server_key)
                    channels = []
                    try:
                        transport.start_server(server=fixture)
                        while transport.is_active() and time.monotonic() < deadline:
                            channel = transport.accept(0.1)
                            if channel:
                                channels.append(channel)
                    except (EOFError, OSError, paramiko.SSHException):
                        pass
            if test.returncode:
                raise RuntimeError("SSH check failed")
    assert len(sessions) >= 5 and not any(s.logins for s in sessions[:4]) and sessions[4].logins
    assert (Fixture.apt_installs, Fixture.rpm_installs, Fixture.reboots, Fixture.repairs) == (1, 1, 1, 1)
    assert Fixture.image_repairs == 1
    print("PASS  authentication starts only on the pinned reconnect after explicit approval")


if __name__ == "__main__":
    run()
