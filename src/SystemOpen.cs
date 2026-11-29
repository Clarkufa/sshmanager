using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace SshManager
{
    /// <summary>Opens local files with the program Windows associates with them, or lets Windows ask which one.</summary>
    internal static class SystemOpen
    {
        private const int NoAssociation = 1155;
        private const int Cancelled = unchecked((int)0x800704C7);
        private const int AllowRegistration = 0x1, Execute = 0x4;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct OpenAsInfo
        {
            public string File;
            public string Class;
            public int Flags;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SHOpenWithDialog(IntPtr owner, ref OpenAsInfo info);

        /// <summary>The associated program; without one, the Windows «Open with» window.</summary>
        public static void Open(string path, IWin32Window owner)
        {
            try { using (Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })) { } }
            catch (Win32Exception error) when (error.NativeErrorCode == NoAssociation) { OpenWith(path, owner); }
        }

        /// <summary>The Windows «How do you want to open this file?» window; its «Always» check box is kept by Windows.</summary>
        public static void OpenWith(string path, IWin32Window owner)
        {
            var info = new OpenAsInfo { File = path, Flags = AllowRegistration | Execute };
            int result = SHOpenWithDialog(owner?.Handle ?? IntPtr.Zero, ref info);
            if (result < 0 && result != Cancelled)
                throw new Win32Exception((result & unchecked((int)0xFFFF0000)) == unchecked((int)0x80070000) ? result & 0xFFFF : result);
        }
    }
}
