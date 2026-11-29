"""Live check of saving an opened server file back over real SFTP (tests/vnc bench: tester / Vnc-Test-2026).

docker run --rm --network host -v "$PWD:/src" -w /src/linux sshm-linux-dev python3 -B ../tests/linux-ui/remote_edit_check.py
"""
import os
import stat
import sys
import threading

import paramiko

sys.path.insert(0, ".")
from ssh_manager.open_files import Edits  # noqa: E402
from ssh_manager.transfer import Copies, absent  # noqa: E402

failures = 0


def check(label, ok):
    global failures
    print(("ok    " if ok else "FAIL  ") + label)
    failures += 0 if ok else 1


transport = paramiko.Transport(("127.0.0.1", int(os.environ.get("PORT", "2224"))))
transport.connect(username="tester", password="Vnc-Test-2026")
client = paramiko.SFTPClient.from_transport(transport)
path = "/home/tester/правка-linux.txt"
with client.open(path, "w") as handle:
    handle.write("Исходный текст\n".encode())
client.chmod(path, 0o640)

events = []
edits = Edits()


def upload(edit):
    current = absent(client.stat, edit.remote_path)
    if current is not None and edit.changed_on_server(current):
        events.append("conflict")
        edits.complete(edit, False, True, current)
    else:
        Copies(client, threading.Event(), None, lambda *_: None).put(edit.local_path, edit.remote_path)
        events.append("saved")
        edits.complete(edit, True, False, client.stat(edit.remote_path))
    return True


edits.upload = upload
edit = edits.prepare(path, "правка-linux.txt")
with open(edit.local_path, "wb") as output, client.open(path, "rb") as source:
    output.write(source.read())
edits.start(edit, client.stat(path))


def write(text):
    info = edit.local_path.stat()
    edit.local_path.write_text(text, encoding="utf-8")
    os.utime(edit.local_path, ns=(info.st_atime_ns, info.st_mtime_ns + 1_000_000_000))


def server_text():
    with client.open(path, "rb") as source:
        return source.read().decode()


write("Правка в редакторе\n")
edits.check(10)
edits.check(11.5)
check("saved copy goes to the server", events == ["saved"] and server_text() == "Правка в редакторе\n")
check("permissions are kept", stat.S_IMODE(client.stat(path).st_mode) == 0o640)
check("no temporary files left", not [name for name in client.listdir("/home/tester") if name.startswith(".ssh-manager-")])

current = client.stat(path)
with client.open(path, "a") as handle:
    handle.write("с сервера\n".encode())
client.utime(path, (current.st_atime, current.st_mtime + 5))
write("Вторая правка\n")
edits.check(20)
edits.check(21.5)
check("server change is a conflict and stays", events == ["saved", "conflict"] and server_text().endswith("с сервера\n"))
write("Третья правка\n")
edits.check(30)
edits.check(31.5)
check("next save compares with the new server state", events[-1] == "saved" and server_text() == "Третья правка\n")

client.remove(path)
transport.close()
print(f"failures: {failures}")
sys.exit(1 if failures else 0)
