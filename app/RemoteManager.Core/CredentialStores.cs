using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace SshManager
{
    /// <summary>The system password store of this computer, compatible with what Remote Manager 1.x saved there.</summary>
    internal static class CredentialStores
    {
        public static ICredentialStore ForThisSystem()
        {
            if (OperatingSystem.IsWindows()) return new WindowsCredentialStore();
            if (OperatingSystem.IsMacOS())
            {
                SshPasswords.TargetName = MacKeychainStore.SshAccount;
                return new MacKeychainStore();
            }
            return new SecretServiceStore();
        }

        internal static string Sha256Upper(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }

    /// <summary>
    /// Linux: Secret Service through `secret-tool`, with the attributes of Remote Manager 1.x for Linux
    /// (linux/ssh_manager/auth.py): application = io.github.clarkufa.SSHManager, account = the 1.x key. The SSH key
    /// is the same SHA-256 the shared names carry; RDP and VNC are SHA-256 of "rdp\n"/"vnc\n" + profile id.
    /// The secret travels through standard input, never the command line.
    /// </summary>
    internal sealed class SecretServiceStore : ICredentialStore
    {
        public const string Application = "io.github.clarkufa.SSHManager";
        private const string Ssh = "SSH Manager/", Rdp = "SSH Manager/RDP/", Vnc = "SSH Manager/VNC/";

        internal static string Account(string name)
        {
            if (name.StartsWith(Rdp, StringComparison.Ordinal)) return CredentialStores.Sha256Upper("rdp\n" + name.Substring(Rdp.Length));
            if (name.StartsWith(Vnc, StringComparison.Ordinal)) return CredentialStores.Sha256Upper("vnc\n" + name.Substring(Vnc.Length));
            if (name.StartsWith(Ssh, StringComparison.Ordinal)) return name.Substring(Ssh.Length).ToUpperInvariant();
            return CredentialStores.Sha256Upper(name);
        }

        public byte[] Read(string name)
        {
            if (!Available(out var tool)) return null;
            var (code, output, _) = Run(tool, null, "lookup", "application", Application, "account", Account(name));
            if (code != 0 || output.Length == 0) return null;
            int length = output.Length;
            if (output[length - 1] == (byte)'\n') length--; // added when stdout is a terminal
            var secret = output.AsSpan(0, length).ToArray();
            Array.Clear(output);
            return secret;
        }

        public void Write(string name, string user, byte[] secret)
        {
            if (!Available(out var tool)) throw Unavailable();
            var (code, _, error) = Run(tool, secret, "store", "--label", "Remote Manager · " + (string.IsNullOrEmpty(user) ? name : user),
                "application", Application, "account", Account(name));
            if (code != 0) throw new IOException(error.Length > 0 ? error : "Не удалось сохранить пароль в Secret Service.");
        }

        public void Delete(string name)
        {
            if (!Available(out var tool)) return;
            var (code, _, error) = Run(tool, null, "clear", "application", Application, "account", Account(name));
            // 1 without a message: nothing was stored.
            if (code != 0 && !(code == 1 && error.Length == 0)) throw new IOException(error);
        }

        private static bool Available(out string tool)
        {
            tool = new[] { "/usr/bin/secret-tool", "/usr/local/bin/secret-tool", "/bin/secret-tool" }.FirstOrDefaultExisting();
            return tool != null && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS"));
        }

        private static IOException Unavailable() =>
            new IOException("Хранилище Secret Service недоступно в этом сеансе рабочего стола. Установите пакет libsecret-tools.");

        private static (int Code, byte[] Output, string Error) Run(string tool, byte[] input, params string[] arguments)
        {
            var start = new ProcessStartInfo(tool) { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            using var process = Process.Start(start) ?? throw new IOException("Не удалось запустить secret-tool.");
            var error = process.StandardError.ReadToEndAsync();
            using (var stdin = process.StandardInput.BaseStream)
                if (input != null) stdin.Write(input, 0, input.Length);
            using var output = new MemoryStream();
            process.StandardOutput.BaseStream.CopyTo(output);
            if (!process.WaitForExit(15000)) { process.Kill(); throw new IOException("Secret Service не ответил за 15 секунд."); }
            return (process.ExitCode, output.ToArray(), error.Result.Trim());
        }
    }

    internal static class PathExtensions
    {
        public static string FirstOrDefaultExisting(this string[] paths)
        {
            foreach (var path in paths) if (File.Exists(path)) return path;
            return null;
        }
    }

    /// <summary>
    /// macOS: the login Keychain through Security.framework, with the service and accounts of Remote Manager 1.x for
    /// macOS (macos/Sources/Profiles.swift): service com.clarkufa.sshmanager.openssh; SSH «alias\nhost\nuser\nport»,
    /// RDP «rdp\n&lt;id&gt;», VNC «vnc\n&lt;id&gt;».
    /// </summary>
    internal sealed class MacKeychainStore : ICredentialStore
    {
        public static string Service = "com.clarkufa.sshmanager.openssh";
        private const string Rdp = "SSH Manager/RDP/", Vnc = "SSH Manager/VNC/";
        private const int NotFound = -25300, Duplicate = -25299;

        public static string SshAccount(PasswordTarget target) => target.Alias + "\n" + target.Host + "\n" + target.User + "\n" + target.Port;

        internal static string Account(string name)
        {
            if (name.StartsWith(Rdp, StringComparison.Ordinal)) return "rdp\n" + name.Substring(Rdp.Length);
            if (name.StartsWith(Vnc, StringComparison.Ordinal)) return "vnc\n" + name.Substring(Vnc.Length);
            return name;
        }

        public byte[] Read(string name)
        {
            using var query = Query(name);
            query.Add(Native.Constant("kSecReturnData"), Native.Constant("kCFBooleanTrue"));
            query.Add(Native.Constant("kSecMatchLimit"), Native.Constant("kSecMatchLimitOne"));
            int status = Native.SecItemCopyMatching(query.Create(), out IntPtr data);
            if (status == NotFound) return null;
            Check(status, "прочитать");
            try { return Native.Bytes(data); }
            finally { Native.CFRelease(data); }
        }

        public void Write(string name, string user, byte[] secret)
        {
            using (var query = Query(name))
            using (var update = new Dictionary())
            {
                update.Add(Native.Constant("kSecValueData"), update.Own(Native.Data(secret)));
                int status = Native.SecItemUpdate(query.Create(), update.Create());
                if (status != NotFound) { Check(status, "сохранить"); return; }
            }
            using var add = Query(name);
            add.Add(Native.Constant("kSecValueData"), add.Own(Native.Data(secret)));
            int added = Native.SecItemAdd(add.Create(), IntPtr.Zero);
            if (added != Duplicate) Check(added, "сохранить");
        }

        public void Delete(string name)
        {
            using var query = Query(name);
            int status = Native.SecItemDelete(query.Create());
            if (status != NotFound) Check(status, "удалить");
        }

        private static Dictionary Query(string name)
        {
            var query = new Dictionary();
            query.Add(Native.Constant("kSecClass"), Native.Constant("kSecClassGenericPassword"));
            query.Add(Native.Constant("kSecAttrService"), query.Own(Native.String(Service)));
            query.Add(Native.Constant("kSecAttrAccount"), query.Own(Native.String(Account(name))));
            return query;
        }

        private static void Check(int status, string action)
        {
            if (status != 0) throw new IOException("Не удалось " + action + " пароль в Связке ключей macOS (код " + status + ").");
        }

        /// <summary>A CFDictionary under construction; owns the CF objects it created.</summary>
        private sealed class Dictionary : IDisposable
        {
            private readonly System.Collections.Generic.List<IntPtr> keys = new(), values = new(), owned = new();
            private IntPtr created;

            public void Add(IntPtr key, IntPtr value) { keys.Add(key); values.Add(value); }
            public IntPtr Own(IntPtr value) { owned.Add(value); return value; }

            public IntPtr Create()
            {
                if (created != IntPtr.Zero) Native.CFRelease(created);
                created = Native.CFDictionaryCreate(IntPtr.Zero, keys.ToArray(), values.ToArray(), keys.Count,
                    Native.Symbol("kCFTypeDictionaryKeyCallBacks"), Native.Symbol("kCFTypeDictionaryValueCallBacks"));
                return created;
            }

            public void Dispose()
            {
                if (created != IntPtr.Zero) Native.CFRelease(created);
                foreach (var value in owned) Native.CFRelease(value);
            }
        }

        private static class Native
        {
            private const string Security = "/System/Library/Frameworks/Security.framework/Security";
            private const string Foundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
            private static readonly IntPtr SecurityLibrary = NativeLibrary.Load(Security), FoundationLibrary = NativeLibrary.Load(Foundation);

            /// <summary>The address of an exported symbol (a callbacks struct).</summary>
            public static IntPtr Symbol(string name) =>
                NativeLibrary.TryGetExport(SecurityLibrary, name, out var address) ? address : NativeLibrary.GetExport(FoundationLibrary, name);

            /// <summary>The value of an exported CF constant (kSecClass, kCFBooleanTrue…).</summary>
            public static IntPtr Constant(string name) => Marshal.ReadIntPtr(Symbol(name));

            public static IntPtr String(string value)
            {
                var bytes = Encoding.UTF8.GetBytes(value + "\0");
                return CFStringCreateWithCString(IntPtr.Zero, bytes, 0x08000100); // kCFStringEncodingUTF8
            }

            public static IntPtr Data(byte[] bytes) => CFDataCreate(IntPtr.Zero, bytes, bytes.Length);

            public static byte[] Bytes(IntPtr data)
            {
                var result = new byte[(int)CFDataGetLength(data)];
                Marshal.Copy(CFDataGetBytePtr(data), result, 0, result.Length);
                return result;
            }

            [DllImport(Foundation)] public static extern IntPtr CFDictionaryCreate(IntPtr allocator, IntPtr[] keys, IntPtr[] values, nint count, IntPtr keyCallbacks, IntPtr valueCallbacks);
            [DllImport(Foundation)] public static extern IntPtr CFStringCreateWithCString(IntPtr allocator, byte[] value, uint encoding);
            [DllImport(Foundation)] public static extern IntPtr CFDataCreate(IntPtr allocator, byte[] bytes, nint length);
            [DllImport(Foundation)] public static extern nint CFDataGetLength(IntPtr data);
            [DllImport(Foundation)] public static extern IntPtr CFDataGetBytePtr(IntPtr data);
            [DllImport(Foundation)] public static extern void CFRelease(IntPtr value);
            [DllImport(Security)] public static extern int SecItemCopyMatching(IntPtr query, out IntPtr result);
            [DllImport(Security)] public static extern int SecItemAdd(IntPtr attributes, IntPtr result);
            [DllImport(Security)] public static extern int SecItemUpdate(IntPtr query, IntPtr attributes);
            [DllImport(Security)] public static extern int SecItemDelete(IntPtr query);
        }
    }
}
