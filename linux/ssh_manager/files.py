import datetime
import posixpath
import threading
import time
from pathlib import Path

from gi.repository import Gdk, Gio, GLib, Gtk

from . import open_files
from .transfer import Cancelled, Copies, Remote, absent, local_items, remote_items
from .theme import mark
from .widgets import action_button, chooser, confirm, menu_at, message, prompt, themed  # noqa: F401


class Pane(Gtk.Box):
    def __init__(self, title, browse, extra, open_file=None):
        super().__init__(orientation=Gtk.Orientation.VERTICAL, spacing=8)
        self.open_file = open_file
        name = Gtk.Label(label=title, xalign=0, ellipsize=3)
        mark(name, "sshm-emphasis")
        self.path = ""
        self.entry = Gtk.Entry(placeholder_text="Путь к папке")
        self.entry.connect("activate", lambda widget: browse(widget.get_text()))
        self.pack_start(name, False, False, 0)
        self.pack_start(self.entry, False, False, 0)
        head = Gtk.Box(spacing=4)
        head.pack_start(action_button("Вверх", lambda: browse(".."), "quiet", icon="move_left", width=82), False, False, 0)
        head.pack_start(action_button("Обновить", lambda: browse(self.path), "quiet", icon="refresh", width=104), False, False, 0)
        head.pack_start(extra, False, False, 0)
        self.pack_start(head, False, False, 0)
        self.model = Gtk.ListStore(str, str, str, str, object)
        self.view = Gtk.TreeView(model=self.model, enable_search=True, search_column=1)
        self.view.get_selection().set_mode(Gtk.SelectionMode.MULTIPLE)
        name_cell = Gtk.CellRendererText(ellipsize=3)
        icon = Gtk.CellRendererPixbuf()
        column = Gtk.TreeViewColumn("Имя")
        column.pack_start(icon, False)
        column.add_attribute(icon, "icon-name", 0)
        column.pack_start(name_cell, True)
        column.add_attribute(name_cell, "text", 1)
        column.set_expand(True)
        column.set_min_width(115)
        self.view.append_column(column)
        self.view.append_column(Gtk.TreeViewColumn("Размер", Gtk.CellRendererText(xalign=1), text=2))
        self.view.append_column(Gtk.TreeViewColumn("Изменён", Gtk.CellRendererText(), text=3))
        self.view.connect("row-activated", lambda view, index, column: self.open(index, browse))
        scroll = Gtk.ScrolledWindow()
        scroll.add(self.view)
        mark(scroll, "sshm-frame")
        self.pack_start(scroll, True, True, 0)

    def open(self, index, browse):
        item = self.model[index][4]
        if item.directory or item.kind == "link":
            browse(item.name)
        elif item.kind == "file" and self.open_file:
            self.open_file(item)

    def display(self, path, items):
        self.path = str(path)
        self.entry.set_text(self.path)
        self.model.clear()
        icons = {"folder": "folder-symbolic", "link": "emblem-symbolic-link-symbolic",
                 "file": "text-x-generic-symbolic", "other": "dialog-information-symbolic"}
        for item in sorted(items, key=lambda entry: (not entry.directory, entry.name.casefold())):
            date = ""
            if item.modified:
                try:
                    date = datetime.datetime.fromtimestamp(item.modified).strftime("%d.%m.%y %H:%M")
                except (ValueError, OverflowError, OSError):
                    pass
            self.model.append((icons[item.kind], item.name, GLib.format_size(item.size) if item.kind == "file" else "—",
                               date, item))

    def selected(self):
        _, paths = self.view.get_selection().get_selected_rows()
        return [self.model[path][4] for path in paths]


class FilesPanel(Gtk.Box):
    """«Файлы · сервер» in the workspace of the main window (docs/ui-spec.md §3.2.1, §4.8)."""

    def __init__(self, owner, profile, config, vault, on_close):
        super().__init__(orientation=Gtk.Orientation.VERTICAL, spacing=10, margin_bottom=8)
        self.owner, self.on_close = owner, on_close
        self.on_change = None
        self.transport = "Файлы"
        self.profile, self.config, self.vault = profile, config, vault
        self.remote = None
        self.operation = None
        self.destroyed = False
        self.connect("destroy", self.closed)

        outer = self
        head = Gtk.Box(spacing=8)
        heading = Gtk.Label(label=f"Файлы · {profile.alias}", xalign=0, ellipsize=3)
        mark(heading, "sshm-emphasis")
        head.pack_start(heading, True, True, 0)
        head.pack_end(action_button("Закрыть", self.request_close, "quiet", danger=True, width=81), False, False, 0)
        self.reconnect = action_button("Переподключить", self.connect_server, icon="refresh", width=156)
        head.pack_end(self.reconnect, False, False, 0)
        outer.pack_start(head, False, False, 0)
        self.new_folder = action_button("Новая папка", self.mkdir, "quiet", icon="plus", width=122)
        self.left = Pane("Компьютер", self.browse_local,
                         action_button("Выбрать папку…", self.choose_local, "quiet", icon="browse", width=142))
        self.right = Pane(profile.address, self.browse_remote, self.new_folder, lambda item: self.open_remote(item, False))
        self.edits = open_files.Edits(self.start_save)
        GLib.timeout_add_seconds(1, self.watch_edits)
        panels = Gtk.Paned.new(Gtk.Orientation.HORIZONTAL)
        panels.pack1(self.left, True, False)
        panels.pack2(self.right, True, False)
        panels.set_position(500)
        outer.pack_start(panels, True, True, 0)
        actions = Gtk.Box(spacing=7)
        self.upload = action_button("На сервер", self.upload_selected, "primary", icon="move", width=140)
        self.download = action_button("На компьютер", self.download_selected, icon="move_left", width=151)
        self.cancel = action_button("Отменить", self.cancel_transfer, width=106)
        for widget in (self.upload, self.download, self.cancel):
            actions.pack_start(widget, False, False, 0)
        outer.pack_start(actions, False, False, 0)
        self.progress = Gtk.ProgressBar(show_text=True, no_show_all=True)
        self.status = Gtk.Label(xalign=0, ellipsize=3)
        outer.pack_start(self.progress, False, False, 0)
        outer.pack_start(self.status, False, False, 0)
        for pane in (self.left, self.right):
            pane.view.get_selection().connect("changed", lambda *_: self.update_actions())
        self.right.view.connect("button-press-event", self.remote_menu)
        self.right.view.drag_dest_set(Gtk.DestDefaults.ALL,
                                      [Gtk.TargetEntry.new("text/uri-list", 0, 0)], Gdk.DragAction.COPY)
        self.right.view.connect("drag-data-received", self.dropped)
        self.show_all()
        self.browse_local(str(Path.home()))
        self.connect_server()

    def request_close(self):
        if self.operation is not None and not confirm(self.owner, "Прервать операцию и закрыть файлы?"):
            return
        pending = ", ".join(f"«{edit.name}»" for edit in self.edits.pending)
        if pending and not confirm(self.owner, f"Изменения в {pending} ещё не сохранены на сервере. Закрыть окно?"):
            return
        self.on_close(self)

    def closed(self, *_):
        self.destroyed = True
        if self.operation:
            self.operation.set()
        if self.remote:
            remote, self.remote = self.remote, None
            threading.Thread(target=remote.close, daemon=True).start()

    def update_actions(self):
        available = self.operation is None
        ready = available and self.remote is not None and bool(self.right.path)
        self.left.set_sensitive(available)
        self.right.set_sensitive(ready)
        self.upload.set_sensitive(ready and bool(self.left.selected()))
        self.download.set_sensitive(ready and bool(self.right.selected()) and bool(self.left.path))
        self.cancel.set_sensitive(not available and not self.operation.is_set())
        self.new_folder.set_sensitive(ready)
        self.reconnect.set_sensitive(available)

    def run(self, caption, work, complete, transferring=False):
        if self.operation is not None:
            return
        cancelled = threading.Event()
        self.operation = cancelled
        self.status.set_text(caption)
        if transferring:
            self.progress.set_fraction(0)
            self.progress.set_text("")
            self.progress.show()
        self.update_actions()

        def worker():
            try:
                result = work(cancelled)
            except Exception as exc:
                GLib.idle_add(finished, None, exc)
            else:
                GLib.idle_add(finished, result, None)

        def finished(result, error):
            if self.destroyed:
                return False
            self.operation = None
            self.progress.hide()
            if cancelled.is_set() or isinstance(error, Cancelled):
                self.status.set_text("Операция отменена.")
            elif error:
                self.status.set_text(str(error))
                message(self.owner, error, Gtk.MessageType.ERROR)
            else:
                complete(result)
            self.update_actions()
            return False

        threading.Thread(target=worker, daemon=True).start()

    def connect_server(self):
        previous, self.remote = self.remote, None
        self.right.display("", [])

        def connect(cancelled):
            if previous:
                previous.close()
            session = Remote(self.profile, self.config, self.vault)
            try:
                if cancelled.is_set():
                    raise Cancelled()
                self.remote = session
                path = session.open()
                data = remote_items(session.client, path)
                if cancelled.is_set():
                    raise Cancelled()
                return path, data
            except BaseException:
                self.remote = None
                session.close()
                raise

        self.run("Подключение SFTP…", connect, self.show_remote)

    def cancel_transfer(self):
        if not self.operation:
            return
        active = self.operation
        active.set()
        self.status.set_text("Отмена…")
        self.update_actions()

        def interrupt():
            if self.operation is active and self.remote and not self.destroyed:
                remote, self.remote = self.remote, None
                self.right.display("", [])
                threading.Thread(target=remote.close, daemon=True).start()
            return False

        GLib.timeout_add(1500, interrupt)

    def choose_local(self):
        path = chooser(self.owner, "Локальная папка", Gtk.FileChooserAction.SELECT_FOLDER, directory=self.left.path)
        if path:
            self.browse_local(path)

    def browse_local(self, value):
        if not value:
            return
        path = Path(value).expanduser()
        if not path.is_absolute():
            path = Path(self.left.path) / path
        try:
            path = path.resolve(strict=True)
            self.left.display(path, local_items(path))
        except OSError as error:
            message(self.owner, error, Gtk.MessageType.ERROR)
            self.left.entry.set_text(self.left.path)
        self.update_actions()

    def show_remote(self, result):
        path, data = result
        self.right.display(path, data)
        self.status.set_text("SFTP подключён · " + self.profile.alias)
        if self.transport != "Файлы · SFTP":
            self.transport = "Файлы · SFTP"
            if self.on_change:
                self.on_change()

    def browse_remote(self, value):
        if self.remote is None or not value or self.operation:
            return
        path = value if value.startswith("/") else posixpath.join(self.right.path, value)
        client = self.remote.client

        def load(cancelled):
            target = client.normalize(path)
            return target, remote_items(client, target)

        self.run("Чтение папки…", load, self.show_remote)

    def remote_menu(self, view, event):
        if event.button != 3 or self.operation:
            return False
        position = view.get_path_at_pos(int(event.x), int(event.y))
        if not position:
            return False
        selection = view.get_selection()
        if not selection.path_is_selected(position[0]):
            selection.unselect_all()
            selection.select_path(position[0])
        selected = self.right.selected()
        opening = [("Открыть", lambda: self.open_remote(selected[0], False)),
                   ("Открыть с помощью…", lambda: self.open_remote(selected[0], True)), None] \
            if len(selected) == 1 and selected[0].kind == "file" else []
        return menu_at(view, event, opening + [
            ("Скачать", self.download_selected), ("Переименовать", self.rename if len(self.right.selected()) == 1 else None),
            ("Удалить", self.remove),
        ])

    @staticmethod
    def check_name(name):
        if not name or name in (".", "..") or "/" in name or "\0" in name:
            raise ValueError("Укажите имя без разделителя пути.")

    def modify(self, action):
        if not self.remote or self.operation:
            return
        client, path = self.remote.client, self.right.path

        def work(cancelled):
            action(client, path)
            return path, remote_items(client, path)

        self.run("Обновление папки…", work, self.show_remote)

    def mkdir(self):
        name = prompt(self.owner, "Новая папка на сервере")
        if name is not None:
            def create(client, path):
                self.check_name(name)
                client.mkdir(posixpath.join(path, name))
            self.modify(create)

    def rename(self):
        [selected] = self.right.selected()
        name = prompt(self.owner, "Переименовать на сервере", selected.name)
        if name is not None and selected.name != name:
            def move(client, path):
                self.check_name(name)
                client.rename(posixpath.join(path, selected.name), posixpath.join(path, name))
            self.modify(move)

    def remove(self):
        selected = self.right.selected()
        if not selected or not confirm(self.owner, f"Удалить выбранные элементы ({len(selected)})?\n"
                                             f"{self.profile.alias} · {self.right.path}"):
            return

        def remove_items(client, path):
            for selected_item in selected:
                full = posixpath.join(path, selected_item.name)
                if selected_item.directory:
                    client.rmdir(full)
                else:
                    client.remove(full)

        self.modify(remove_items)

    def dropped(self, widget, context, x, y, selection, info, when):
        files = [Gio.File.new_for_uri(uri).get_path() for uri in (selection.get_uris() or [])]
        paths = [path for path in files if path]
        if paths and self.remote and not self.operation:
            self.transfer(paths, True)
            Gtk.drag_finish(context, True, False, when)
        else:
            Gtk.drag_finish(context, False, False, when)

    def upload_selected(self):
        self.transfer([str(Path(self.left.path) / item.name) for item in self.left.selected()], True)

    def download_selected(self):
        self.transfer([item.name for item in self.right.selected()], False)

    def transfer(self, names, upload):
        if not names or not self.remote or self.operation or not self.right.path:
            return
        client, directory, destination = self.remote.client, self.right.path, self.left.path
        last = 0.0

        def work(cancelled):
            def progress(name, done, size):
                nonlocal last
                now = time.monotonic()
                if now - last > .09 or done == size:
                    last = now
                    GLib.idle_add(self.progress_at, cancelled, name, done, size)

            copies = Copies(client, cancelled, lambda path, replace: self.choose_conflict(cancelled, path, replace), progress)
            for name in names:
                if upload:
                    copies.upload(name, directory)
                else:
                    copies.download(directory, name, destination)
            return copies.completed, copies.skipped, remote_items(client, directory) if upload else local_items(destination)

        def complete(result):
            count, skipped, items = result
            (self.right if upload else self.left).display(directory if upload else destination, items)
            self.status.set_text(f"Передано файлов: {count}" + (f" · пропущено: {skipped}" if skipped else ""))

        self.run("Загрузка на сервер…" if upload else "Скачивание на компьютер…", work, complete, True)

    def progress_at(self, active, name, done, size):
        if self.operation is active and not active.is_set() and not self.destroyed:
            if size:
                self.progress.set_fraction(min(1, done / size))
            else:
                self.progress.pulse()
            self.progress.set_text(f"{name} · {GLib.format_size(done)}")
        return False

    def watch_edits(self):
        if self.destroyed:
            return False
        self.edits.check()
        return True

    def ready(self):
        return self.operation is None and self.remote is not None and bool(self.right.path) and not self.destroyed

    def open_remote(self, item, choose):
        """Downloads a server file to a temporary copy and opens it in a local program; saved changes go back to the
        server (`start_save`). A file that is open already is shown again from its copy."""
        if not self.ready() or item.kind != "file":
            return
        path = posixpath.join(self.right.path, item.name)
        known = self.edits.find(path)
        if known:
            self.launch(known, choose)
            return
        if item.size > open_files.LARGE_FILE and not confirm(
                self.owner, f"Файл «{item.name}» занимает {GLib.format_size(item.size)}. Скачать и открыть?"):
            return
        try:
            edit = self.edits.prepare(path, item.name)
        except OSError as error:
            message(self.owner, error, Gtk.MessageType.ERROR)
            return
        client = self.remote.client
        last = 0.0

        def work(cancelled):
            def progress(name, done, size):
                nonlocal last
                now = time.monotonic()
                if now - last > .09 or done == size:
                    last = now
                    GLib.idle_add(self.progress_at, cancelled, name, done, size)

            attrs = client.stat(path)
            with open(edit.local_path, "wb") as output, client.open(path, "rb") as source:
                Copies(client, cancelled, None, progress).copy_remote(source, output, item.name, attrs.st_size or 0)
            return attrs

        def complete(attrs):
            self.edits.start(edit, attrs)
            self.launch(edit, choose)

        self.run(f"Открытие «{item.name}»…", work, complete, True)

    def launch(self, edit, choose):
        target = Gio.File.new_for_path(str(edit.local_path))
        content_type = Gio.content_type_guess(edit.name, None)[0]
        app = None if choose else Gio.AppInfo.get_default_for_type(content_type, False)
        if app is None:
            dialog = themed(Gtk.AppChooserDialog.new(self.owner, Gtk.DialogFlags.MODAL, target))
            always = Gtk.CheckButton(label="Всегда открывать файлы этого типа этой программой", margin=8)
            dialog.get_content_area().pack_end(always, False, False, 0)
            always.show()
            if dialog.run() == Gtk.ResponseType.OK:
                app = dialog.get_app_info()
                if app and always.get_active():
                    try:
                        app.set_as_default_for_type(content_type)
                    except GLib.Error as error:
                        message(self.owner, error.message, Gtk.MessageType.ERROR)
            dialog.destroy()
            if app is None:
                return
        try:
            app.launch([target], None)
        except GLib.Error as error:
            self.status.set_text(error.message)
            message(self.owner, error.message, Gtk.MessageType.ERROR)
            return
        self.status.set_text(f"«{edit.name}» открыт. Сохранённые изменения загружаются на сервер.")

    def start_save(self, edit):
        """Called by `open_files.Edits` for a copy saved in its program; False while the window is busy."""
        if not self.ready():
            return False
        client, directory = self.remote.client, self.right.path
        state = {"saved": False, "skipped": False, "failure": None, "attrs": None}

        def work(cancelled):
            try:
                current = absent(client.stat, edit.remote_path)
                state["attrs"] = current
                if current is not None and edit.changed_on_server(current) and \
                        not self.ask_server_changed(cancelled, edit.name):
                    state["skipped"] = True
                else:
                    Copies(client, cancelled, None, lambda *_: None).put(edit.local_path, edit.remote_path)
                    state["attrs"] = client.stat(edit.remote_path)
                    state["saved"] = True
            except Exception as error:  # noqa: BLE001 - shown in the status line, tried again on the next change
                state["failure"] = str(error) or type(error).__name__
            finally:
                # Also after a cancel, when run() does not call finish().
                GLib.idle_add(lambda: self.edits.complete(edit, state["saved"], state["skipped"], state["attrs"]) and False)
            return directory, remote_items(client, directory)

        def finish(result):
            if result[0] == self.right.path:
                self.show_remote(result)
            name = edit.name
            self.status.set_text(f"Не удалось сохранить «{name}» на сервере: {state['failure']}" if state["failure"]
                                 else f"Сохранено на сервере: {name} · {time.strftime('%H:%M')}" if state["saved"]
                                 else f"«{name}» на сервере не изменён.")

        self.run(f"Сохранение «{edit.name}» на сервере…", work, finish)
        return True

    def ask_server_changed(self, cancelled, name):
        ready = threading.Event()
        decision = [False]

        def show():
            if not cancelled.is_set() and not self.destroyed:
                decision[0] = confirm(self.owner, f"Файл «{name}» на сервере изменился после открытия.",
                                      "Заменить его на сервере вашей версией?")
            ready.set()
            return False

        GLib.idle_add(show)
        while not ready.wait(.2):
            if cancelled.is_set():
                break
        return decision[0]

    def choose_conflict(self, cancelled, path, replace):
        ready = threading.Event()
        decision = ["cancel"]

        def show():
            if not cancelled.is_set() and not self.destroyed:
                dialog = themed(Gtk.MessageDialog(transient_for=self.owner, modal=True, message_type=Gtk.MessageType.QUESTION,
                                                  text="Элемент с таким именем уже есть:"))
                dialog.set_title("Файл уже существует")
                dialog.format_secondary_text(path)
                if replace:
                    dialog.add_button("Заменить", 3)
                dialog.add_button("Сохранить оба", 2)
                dialog.add_button("Пропустить", 1)
                dialog.add_button("Отмена", 0)
                dialog.set_default_response(2)
                answer = dialog.run()
                dialog.destroy()
                decision[0] = {1: "skip", 2: "both", 3: "replace"}.get(answer, "cancel")
            ready.set()
            return False

        GLib.idle_add(show)
        while not ready.wait(.2):
            if cancelled.is_set():
                break
        return decision[0]
