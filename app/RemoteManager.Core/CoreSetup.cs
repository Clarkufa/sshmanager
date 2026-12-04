using System.Text;

namespace SshManager
{
    /// <summary>Once at start-up of Remote Manager 2.0, before any core code runs.</summary>
    internal static class CoreSetup
    {
        private static bool done;

        public static void Initialize(System.Func<ICredentialStore> createStore = null)
        {
            if (done) return;
            done = true;
            // .NET has only UTF-8/UTF-16/Latin-1 built in; the VNC clipboard of servers without Extended Clipboard
            // speaks the Windows code page of the server (cp1251 for Russian), see VncClipboard.DecodeLegacy.
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            // Passwords live in this system's store, under the names Remote Manager 1.x used there.
            SshPasswords.Store = createStore == null ? CredentialStores.ForThisSystem() : createStore();
        }
    }
}
