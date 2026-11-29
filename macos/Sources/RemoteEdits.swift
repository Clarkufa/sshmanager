import AppKit
import UniformTypeIdentifiers

/// A server file opened in a local program: its temporary copy and the server state it was last synced with.
final class RemoteEdit {
    let remotePath: String
    let name: String
    let localURL: URL
    var remoteSize: UInt64?
    var remoteDate: Date?
    var localSize: UInt64?
    var localDate: Date?
    var changedAt = Date.distantPast
    var changed = false, failed = false, busy = false

    init(remotePath: String, name: String, localURL: URL) {
        self.remotePath = remotePath
        self.name = name
        self.localURL = localURL
    }

    /// Saved changes not on the server yet (waiting, uploading or failed).
    var pending: Bool { changed || failed || busy }

    func changedOnServer(_ row: FileRow?) -> Bool {
        guard let row else { return true }
        return row.size != remoteSize || row.date != remoteDate
    }

    func synced(_ row: FileRow?) {
        guard let row else { return }
        remoteSize = row.size
        remoteDate = row.date
    }
}

/// Checks the temporary copies once a second; a copy that changed and then stayed the same for a second goes to
/// `upload`, which returns false while the panel is busy (asked again on the next check). docs/ui-spec.md §10.
final class RemoteEdits {
    static let settle: TimeInterval = 1
    static let largeFile: UInt64 = 50 * 1024 * 1024
    private(set) var items: [RemoteEdit] = []
    var upload: ((RemoteEdit) -> Bool)?
    private var timer: Timer?

    static var root: URL {
        FileManager.default.temporaryDirectory.appendingPathComponent("SSH Manager", isDirectory: true)
            .appendingPathComponent("Открытые", isDirectory: true)
    }

    init() {
        timer = Timer.scheduledTimer(withTimeInterval: 1, repeats: true) { [weak self] _ in self?.check(Date()) }
    }

    deinit { timer?.invalidate() }

    func stop() {
        timer?.invalidate()
        timer = nil
        upload = nil
    }

    var pending: [RemoteEdit] { items.filter(\.pending) }

    func find(_ remotePath: String) -> RemoteEdit? { items.first { $0.remotePath == remotePath } }

    static func prepare(_ remotePath: String, name: String) throws -> RemoteEdit {
        let folder = root.appendingPathComponent(UUID().uuidString, isDirectory: true)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
        return RemoteEdit(remotePath: remotePath, name: name, localURL: folder.appendingPathComponent(name))
    }

    func start(_ edit: RemoteEdit, remote: FileRow?) {
        edit.synced(remote)
        (edit.localSize, edit.localDate) = Self.stamp(edit.localURL)
        items.append(edit)
    }

    /// Saved or left alone («Нет»): synced with `remote`; failed: tried again after the next local change.
    func complete(_ edit: RemoteEdit, saved: Bool, skipped: Bool, remote: FileRow?) {
        edit.busy = false
        if saved || skipped { edit.synced(remote) }
        edit.failed = !saved && !skipped
    }

    func check(_ now: Date) {
        for edit in items where !edit.busy {
            let (size, date) = Self.stamp(edit.localURL)
            guard let size, let date else { continue }
            if size != edit.localSize || date != edit.localDate {
                edit.localSize = size
                edit.localDate = date
                edit.changedAt = now
                edit.changed = true
                edit.failed = false
            } else if edit.changed, now.timeIntervalSince(edit.changedAt) >= Self.settle, let upload {
                edit.busy = true
                edit.changed = false
                if !upload(edit) { edit.busy = false; edit.changed = true }
            }
        }
    }

    private static func stamp(_ url: URL) -> (UInt64?, Date?) {
        guard let info = try? FileManager.default.attributesOfItem(atPath: url.path) else { return (nil, nil) }
        return ((info[.size] as? NSNumber)?.uint64Value, info[.modificationDate] as? Date)
    }

    /// The program macOS associates with the file; with `choose` or without one, a choice of application with
    /// «Всегда открывать в этой программе», which makes it the system default for the file type.
    static func open(_ url: URL, choose: Bool, done: @escaping (Error?) -> Void) {
        let finish: (NSRunningApplication?, Error?) -> Void = { _, error in DispatchQueue.main.async { done(error) } }
        if !choose, let app = NSWorkspace.shared.urlForApplication(toOpen: url) {
            NSWorkspace.shared.open([url], withApplicationAt: app, configuration: NSWorkspace.OpenConfiguration(), completionHandler: finish)
            return
        }
        let panel = NSOpenPanel()
        panel.title = "Открыть с помощью"
        panel.message = "Выберите программу для «\(url.lastPathComponent)»."
        panel.prompt = "Открыть"
        panel.directoryURL = URL(fileURLWithPath: "/Applications", isDirectory: true)
        panel.allowedContentTypes = [.application]
        panel.canChooseDirectories = false
        panel.allowsMultipleSelection = false
        let always = NSButton(checkboxWithTitle: "Всегда открывать в этой программе", target: nil, action: nil)
        panel.accessoryView = always
        panel.isAccessoryViewDisclosed = true
        guard panel.runModal() == .OK, let app = panel.url else { return }
        if always.state == .on, let type = UTType(filenameExtension: url.pathExtension) {
            NSWorkspace.shared.setDefaultApplication(at: app, toOpen: type) { error in
                if let error { DispatchQueue.main.async { done(error) } }
            }
        }
        NSWorkspace.shared.open([url], withApplicationAt: app, configuration: NSWorkspace.OpenConfiguration(), completionHandler: finish)
    }

    /// Removes copies older than three days left by earlier runs; an editor may still hold newer ones.
    static func cleanupOld() {
        let manager = FileManager.default
        guard let folders = try? manager.contentsOfDirectory(at: root, includingPropertiesForKeys: [.contentModificationDateKey]) else { return }
        let limit = Date().addingTimeInterval(-3 * 86400)
        for folder in folders {
            let children = (try? manager.contentsOfDirectory(at: folder, includingPropertiesForKeys: [.contentModificationDateKey])) ?? []
            let dates = ([folder] + children).compactMap { try? $0.resourceValues(forKeys: [.contentModificationDateKey]).contentModificationDate }
            if let latest = dates.max(), latest < limit { try? manager.removeItem(at: folder) }
        }
    }
}
