using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SshManager
{
    /// <summary>A server file opened in a local program: its temporary copy and the server state it was last synced with.</summary>
    internal sealed class RemoteEdit
    {
        public readonly string RemotePath, Name, LocalPath;
        public long RemoteSize { get; private set; }
        public DateTime? RemoteModified { get; private set; }
        public uint? Permissions { get; private set; }
        internal long LocalSize;
        internal DateTime LocalWrite, ChangedAt;
        internal bool Changed, Failed, Busy;

        public RemoteEdit(string remotePath, string name, string localPath)
        {
            RemotePath = remotePath;
            Name = name;
            LocalPath = localPath;
        }

        /// <summary>Saved changes not on the server yet (waiting, uploading or failed).</summary>
        public bool Pending => Changed || Failed || Busy;

        /// <summary>The server file differs from the state at opening or at the last save.</summary>
        public bool ChangedOnServer(FileMetadata current) =>
            current == null || current.Size != RemoteSize || current.Modified != RemoteModified;

        internal void Synced(FileMetadata current)
        {
            if (current == null) return;
            RemoteSize = current.Size;
            RemoteModified = current.Modified;
            Permissions = current.Permissions;
        }
    }

    /// <summary>Watches temporary copies of server files once a second; a copy that changed and then stayed the same for a
    /// second is handed to <see cref="Upload"/>, which returns false when the window is busy (asked again next second).</summary>
    internal sealed class RemoteEdits : IDisposable
    {
        internal static readonly TimeSpan Settle = TimeSpan.FromSeconds(1);
        private readonly List<RemoteEdit> items = new List<RemoteEdit>();
#if NET
        // Remote Manager 2.0: a thread timer that hands each check to the UI thread it was created on.
        private readonly System.Threading.Timer timer;
        private readonly System.Threading.SynchronizationContext context = System.Threading.SynchronizationContext.Current;
#else
        private readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 1000 };
#endif
        public Func<RemoteEdit, bool> Upload;

        public static string Root => Path.Combine(Path.GetTempPath(), "SSH Manager", "Открытые");

        public RemoteEdits()
        {
#if NET
            timer = new System.Threading.Timer(_ =>
            {
                if (context == null) Check(DateTime.UtcNow);
                else context.Post(__ => Check(DateTime.UtcNow), null);
            }, null, 1000, 1000);
#else
            timer.Tick += (sender, args) => Check(DateTime.UtcNow);
            timer.Start();
#endif
        }

        public IEnumerable<RemoteEdit> Pending => items.Where(item => item.Pending);

        public RemoteEdit Find(string remotePath) => items.FirstOrDefault(item => item.RemotePath == remotePath);

        /// <summary>A new empty folder for the copy; the name keeps the extension, characters Windows forbids become «_».</summary>
        public static RemoteEdit Prepare(string remotePath, string name)
        {
            string folder = Path.Combine(Root, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            var invalid = Path.GetInvalidFileNameChars();
            string local = new string(name.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray()).TrimEnd(' ', '.');
            if (local.Length == 0) local = "file";
            return new RemoteEdit(remotePath, name, Path.Combine(folder, local));
        }

        /// <summary>Starts watching a downloaded copy.</summary>
        public void Start(RemoteEdit edit, FileMetadata remote)
        {
            edit.Synced(remote);
            var file = new FileInfo(edit.LocalPath);
            edit.LocalSize = file.Length;
            edit.LocalWrite = file.LastWriteTimeUtc;
            items.Add(edit);
        }

        /// <summary>After an upload attempt: saved (synced with <paramref name="remote"/>), left as is on the server
        /// («Не сохранять», synced too) or failed (tried again after the next local change).</summary>
        public void Complete(RemoteEdit edit, bool saved, bool skipped, FileMetadata remote)
        {
            edit.Busy = false;
            if (saved || skipped) edit.Synced(remote);
            edit.Failed = !saved && !skipped;
        }

        internal void Check(DateTime now)
        {
            foreach (var edit in items.ToArray())
            {
                if (edit.Busy) continue;
                FileInfo file;
                try
                {
                    file = new FileInfo(edit.LocalPath);
                    if (!file.Exists) continue;
                }
                catch (Exception ex) when (Theme.IsFileError(ex)) { continue; }
                if (file.Length != edit.LocalSize || file.LastWriteTimeUtc != edit.LocalWrite)
                {
                    edit.LocalSize = file.Length;
                    edit.LocalWrite = file.LastWriteTimeUtc;
                    edit.ChangedAt = now;
                    edit.Changed = true;
                    edit.Failed = false;
                }
                else if (edit.Changed && now - edit.ChangedAt >= Settle && Upload != null)
                {
                    edit.Busy = true;
                    edit.Changed = false;
                    if (!Upload(edit)) { edit.Busy = false; edit.Changed = true; }
                }
            }
        }

        /// <summary>Removes copies older than three days, left by earlier runs (an editor may still hold newer ones).</summary>
        public static void CleanupOld()
        {
            try
            {
                if (!Directory.Exists(Root)) return;
                foreach (var folder in new DirectoryInfo(Root).EnumerateDirectories())
                    if (folder.EnumerateFiles().Select(file => file.LastWriteTimeUtc).DefaultIfEmpty(folder.LastWriteTimeUtc).Max()
                        < DateTime.UtcNow.AddDays(-3))
                        try { folder.Delete(true); }
                        catch (Exception ex) when (Theme.IsFileError(ex)) { }
            }
            catch (Exception ex) when (Theme.IsFileError(ex)) { }
        }

        public void Dispose()
        {
            timer.Dispose();
            Upload = null;
        }
    }
}
