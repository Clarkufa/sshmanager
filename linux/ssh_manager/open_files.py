"""Server files opened in local programs: temporary copies and saving them back (docs/ui-spec.md §10)."""

import shutil
import tempfile
import time
import uuid
from pathlib import Path

SETTLE = 1.0
LARGE_FILE = 50 * 1024 * 1024
KEEP_DAYS = 3


def root():
    return Path(tempfile.gettempdir()) / "SSH Manager" / "Открытые"


class Edit:
    """A temporary copy and the server state it was last synced with."""

    def __init__(self, remote_path, name, local_path):
        self.remote_path, self.name, self.local_path = remote_path, name, Path(local_path)
        self.remote_size = self.remote_modified = None
        self.local_stamp = None
        self.changed_at = 0.0
        self.changed = self.failed = self.busy = False

    @property
    def pending(self):
        """Saved changes not on the server yet (waiting, uploading or failed)."""
        return self.changed or self.failed or self.busy

    def changed_on_server(self, attrs):
        return attrs is None or attrs.st_size != self.remote_size or attrs.st_mtime != self.remote_modified

    def synced(self, attrs):
        if attrs is not None:
            self.remote_size, self.remote_modified = attrs.st_size, attrs.st_mtime


def stamp(path):
    info = path.stat()
    return info.st_size, info.st_mtime_ns


class Edits:
    """Checks the copies once a second; a copy that changed and then stayed the same for a second goes to `upload`,
    which returns False while the window is busy (asked again on the next check)."""

    def __init__(self, upload=None):
        self.items = []
        self.upload = upload

    @property
    def pending(self):
        return [item for item in self.items if item.pending]

    def find(self, remote_path):
        return next((item for item in self.items if item.remote_path == remote_path), None)

    @staticmethod
    def prepare(remote_path, name):
        folder = root() / uuid.uuid4().hex
        folder.mkdir(parents=True, mode=0o700)
        return Edit(remote_path, name, folder / name)

    def start(self, edit, attrs):
        edit.synced(attrs)
        edit.local_stamp = stamp(edit.local_path)
        self.items.append(edit)

    def complete(self, edit, saved, skipped, attrs):
        """Saved or left alone («Нет»): synced with `attrs`; failed: tried again after the next local change."""
        edit.busy = False
        if saved or skipped:
            edit.synced(attrs)
        edit.failed = not saved and not skipped

    def check(self, now=None):
        now = time.monotonic() if now is None else now
        for edit in list(self.items):
            if edit.busy:
                continue
            try:
                current = stamp(edit.local_path)
            except OSError:
                continue
            if current != edit.local_stamp:
                edit.local_stamp = current
                edit.changed_at = now
                edit.changed, edit.failed = True, False
            elif edit.changed and now - edit.changed_at >= SETTLE and self.upload:
                edit.busy, edit.changed = True, False
                if not self.upload(edit):
                    edit.busy, edit.changed = False, True


def cleanup_old(now=None):
    """Removes copies older than three days left by earlier runs; an editor may still hold newer ones."""
    now = time.time() if now is None else now
    try:
        folders = list(root().iterdir())
    except OSError:
        return
    for folder in folders:
        try:
            latest = max([child.stat().st_mtime for child in folder.iterdir()] + [folder.stat().st_mtime])
            if latest < now - KEEP_DAYS * 86400:
                shutil.rmtree(folder, ignore_errors=True)
        except OSError:
            pass
