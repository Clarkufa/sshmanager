import os
import stat
import tempfile
import threading
import time
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest import mock

from ssh_manager import open_files
from ssh_manager.open_files import Edits, cleanup_old

try:
    from ssh_manager.transfer import Copies
except ModuleNotFoundError:  # paramiko is installed with the package, not on every CI runner
    Copies = None


class FolderSftp:
    """The paramiko SFTPClient calls Copies uses, on a local folder."""

    def __init__(self, root):
        self.root = Path(root)

    def path(self, name):
        return self.root / name.lstrip("/")

    def lstat(self, name):
        return os.lstat(self.path(name))

    stat = lstat

    def open(self, name, mode):
        handle = open(self.path(name), {"wx": "xb", "rb": "rb"}[mode])
        handle.set_pipelined = lambda value: None
        return handle

    def chmod(self, name, mode):
        os.chmod(self.path(name), mode)

    def posix_rename(self, source, destination):
        os.replace(self.path(source), self.path(destination))

    def rename(self, source, destination):
        os.rename(self.path(source), self.path(destination))

    def remove(self, name):
        os.remove(self.path(name))


def attrs(size, mtime):
    return SimpleNamespace(st_size=size, st_mtime=mtime)


class EditsTest(unittest.TestCase):
    def setUp(self):
        self.folder = tempfile.TemporaryDirectory()
        self.root = Path(self.folder.name)
        patcher = mock.patch.object(open_files, "root", lambda: self.root / "open")
        patcher.start()
        self.addCleanup(patcher.stop)
        self.addCleanup(self.folder.cleanup)
        self.uploads = []
        self.busy = False
        self.edits = Edits(self.upload)

    def upload(self, edit):
        if self.busy:
            return False
        self.uploads.append(edit.local_path.read_text(encoding="utf-8"))
        return True

    def opened(self, text="Исходный текст\n"):
        edit = self.edits.prepare("/srv/правка.txt", "правка.txt")
        edit.local_path.write_text(text, encoding="utf-8")
        self.edits.start(edit, attrs(10, 100))
        return edit

    def write(self, edit, text):
        info = edit.local_path.stat()
        edit.local_path.write_text(text, encoding="utf-8")
        os.utime(edit.local_path, ns=(info.st_atime_ns, info.st_mtime_ns + 1_000_000_000))

    def test_copy_keeps_name_in_private_folder(self):
        edit = self.opened()
        self.assertEqual(edit.local_path.name, "правка.txt")
        self.assertEqual(stat.S_IMODE(edit.local_path.parent.stat().st_mode), 0o700)
        self.assertIs(self.edits.find("/srv/правка.txt"), edit)

    def test_saved_copy_is_uploaded_after_it_settles(self):
        edit = self.opened()
        self.edits.check(0)
        self.assertEqual(self.uploads, [])
        self.write(edit, "Правка\n")
        self.edits.check(10)
        self.assertEqual(self.uploads, [])
        self.assertEqual(self.edits.pending, [edit])
        self.edits.check(10.5)
        self.assertEqual(self.uploads, [])
        self.edits.check(11)
        self.assertEqual(self.uploads, ["Правка\n"])
        self.assertTrue(edit.busy)
        self.edits.complete(edit, True, False, attrs(13, 200))
        self.assertEqual(self.edits.pending, [])
        self.assertFalse(edit.changed_on_server(attrs(13, 200)))
        self.edits.check(20)
        self.assertEqual(len(self.uploads), 1)

    def test_busy_window_retries_on_next_check(self):
        edit = self.opened()
        self.write(edit, "Правка\n")
        self.edits.check(1)
        self.busy = True
        self.edits.check(3)
        self.assertEqual(self.uploads, [])
        self.assertTrue(edit.changed)
        self.busy = False
        self.edits.check(4)
        self.assertEqual(self.uploads, ["Правка\n"])

    def test_server_change_and_failures(self):
        edit = self.opened()
        self.assertTrue(edit.changed_on_server(attrs(11, 100)))
        self.assertTrue(edit.changed_on_server(None))
        self.write(edit, "Правка\n")
        self.edits.check(1)
        self.edits.check(3)
        self.edits.complete(edit, False, True, attrs(11, 150))  # «Нет»: the server keeps its version
        self.assertFalse(edit.changed_on_server(attrs(11, 150)))
        self.assertEqual(self.edits.pending, [])
        self.write(edit, "Вторая правка\n")
        self.edits.check(5)
        self.edits.check(7)
        self.edits.complete(edit, False, False, None)  # failed: pending until the next change
        self.assertEqual(self.edits.pending, [edit])
        self.edits.check(9)
        self.assertEqual(len(self.uploads), 2)

    def test_cleanup_removes_only_old_folders(self):
        old, recent = self.opened(), self.edits.prepare("/srv/b.txt", "b.txt")
        recent.local_path.write_text("b", encoding="utf-8")
        past = time.time() - 4 * 86400
        os.utime(old.local_path, (past, past))
        os.utime(old.local_path.parent, (past, past))
        cleanup_old()
        self.assertFalse(old.local_path.parent.exists())
        self.assertTrue(recent.local_path.exists())


@unittest.skipIf(Copies is None, "paramiko is not installed")
class PutTest(unittest.TestCase):
    def test_put_replaces_and_keeps_permissions(self):
        with tempfile.TemporaryDirectory() as folder:
            server = Path(folder) / "server"
            server.mkdir()
            (server / "правка.txt").write_text("старое", encoding="utf-8")
            os.chmod(server / "правка.txt", 0o640)
            local = Path(folder) / "copy.txt"
            local.write_text("новое ✓", encoding="utf-8")
            Copies(FolderSftp(server), threading.Event(), None, lambda *_: None).put(local, "/правка.txt")
            self.assertEqual((server / "правка.txt").read_text(encoding="utf-8"), "новое ✓")
            self.assertEqual(stat.S_IMODE((server / "правка.txt").stat().st_mode), 0o640)
            self.assertEqual(sorted(path.name for path in server.iterdir()), ["правка.txt"])

    def test_put_creates_missing_file_and_refuses_folders(self):
        with tempfile.TemporaryDirectory() as folder:
            server = Path(folder) / "server"
            (server / "папка").mkdir(parents=True)
            local = Path(folder) / "copy.txt"
            local.write_text("текст", encoding="utf-8")
            copies = Copies(FolderSftp(server), threading.Event(), None, lambda *_: None)
            copies.put(local, "/новый.txt")
            self.assertEqual((server / "новый.txt").read_text(encoding="utf-8"), "текст")
            with self.assertRaises(OSError):
                copies.put(local, "/папка")


if __name__ == "__main__":
    unittest.main()
