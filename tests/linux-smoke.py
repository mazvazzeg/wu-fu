"""CI only. Use a private systemd network and empty, temporary /var/lib."""
import hashlib
import json
import os
import socket
import ssl
import struct
import subprocess
import sys
import tempfile
import time
from pathlib import Path


def main(exe):
    state = Path("/var/lib/wu-fu-rda")
    if not Path("/var/lib").is_mount() or state.exists() or socket.if_nameindex() != [(1, "lo")]:
        raise RuntimeError("Run only inside the isolated CI unit")
    state.mkdir(mode=0o700)
    with tempfile.TemporaryDirectory() as folder:
        key, crt = (str(Path(folder) / name) for name in ("test.key", "test.crt"))
        subprocess.run(["openssl", "req", "-newkey", "rsa:2048", "-nodes", "-x509",
                        "-subj", "/CN=fixture", "-addext", "extendedKeyUsage=clientAuth",
                        "-days", "1", "-keyout", key, "-out", crt], check=True)
        owner = hashlib.sha256(ssl.PEM_cert_to_DER_cert(Path(crt).read_text())).hexdigest().upper()
        enrollment = [exe, "--enroll", owner, "54322", "24"]
        pin = subprocess.check_output(enrollment, text=True).strip()
        assert len(pin) == 64 and subprocess.run(enrollment).returncode != 0
        assert subprocess.check_output([exe, "--show-pin"], text=True).strip() == pin
        assert (state / "identity.json").stat().st_mode & 0o077 == 0
        context = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
        context.check_hostname = False
        context.verify_mode = ssl.CERT_NONE  # Compare the exact DER fingerprint before sending any request.
        context.load_cert_chain(crt, key)
        ready = socket.socket(socket.AF_UNIX, socket.SOCK_DGRAM)
        notify = str(Path(folder) / "notify")
        ready.bind(notify)
        ready.settimeout(15)
        with ready, subprocess.Popen([exe, "--serve"], env=dict(os.environ, NOTIFY_SOCKET=notify)) as service:
            try:
                assert ready.recv(128) == b"READY=1"
                for _ in range(50):
                    try:
                        connection = socket.create_connection(("127.0.0.1", 54322), timeout=5)
                        break
                    except ConnectionRefusedError:
                        if service.poll() is not None:
                            raise RuntimeError("Agent failed to start")
                        time.sleep(0.1)
                else:
                    raise TimeoutError("Agent did not start")
                def call(expected, action, sock=None, **fields):
                    sock = sock or socket.create_connection(("127.0.0.1", 54322), timeout=15)
                    with context.wrap_socket(sock, server_hostname="localhost") as channel:
                        assert hashlib.sha256(channel.getpeercert(binary_form=True)).hexdigest().upper() == expected
                        request = json.dumps(dict(Action=action, **fields)).encode()
                        channel.sendall(struct.pack(">I", len(request)) + request)
                        with channel.makefile("rb") as stream:
                            size, = struct.unpack(">I", stream.read(4))
                            assert 0 < size < 65536
                            reply = json.loads(stream.read(size))
                        assert not reply["Error"], reply["Error"]
                        return reply

                reply = call(pin, "hello", connection)
                assert reply["Inventory"]["Architecture"] == "x86_64"
                assert reply["Inventory"]["Systemd"] and "apt-get" in reply["Inventory"]["Packages"]
                proposed = call(pin, "prepare-rda", Pin=pin, Months=18)["Pin"]
                assert proposed != pin and len(proposed) == 64
                assert call(pin, "activate-rda", Pin=proposed)["Pin"] == proposed
                assert call(proposed, "hello")["Boot"] == reply["Boot"]
                assert subprocess.check_output([exe, "--show-pin"], text=True).strip() == proposed
                print("PASS Linux enrollment, mutual TLS, systemd inventory and renewal")
            finally:
                service.terminate()


if __name__ == "__main__":
    main(sys.argv[1])
