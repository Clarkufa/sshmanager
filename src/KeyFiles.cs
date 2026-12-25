using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SshManager
{
    internal static class KeyFiles
    {
        public static IEnumerable<string> Find(string directory)
        {
            if (!Directory.Exists(directory)) return new string[0];
            return BackupPaths.LocalFiles(directory).Where(IsPrivateKey).Select(path => ConfigPath(directory, path))
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
        }

        public static string ConfigPath(string directory, string file)
        {
            string relative = BackupPaths.RelativeTo(directory, file);
            string path = relative == null ? file.Replace('\\', '/') : "~/.ssh/" + relative;
            return path.Replace("%", "%%");
        }

        /// <summary>
        /// Files of the keys the app itself imported into <paramref name="folder"/> of .ssh (their names are GUIDs) that a
        /// deleted connection used and <paramref name="next"/> does not mention. Other keys belong to the user.
        /// </summary>
        public static string[] Orphaned(string directory, string folder, IEnumerable<Identity> removed, ConfigDocument next)
        {
            string prefix = "~/.ssh/" + folder + "/", config = next.ToString();
            return removed.Where(key => key.Value.StartsWith(prefix, StringComparison.Ordinal))
                .Select(key => key.Value.Substring(prefix.Length))
                .Where(id => Guid.TryParseExact(id, "N", out _) && config.IndexOf(id, StringComparison.OrdinalIgnoreCase) < 0)
                .Distinct().Select(id => Path.Combine(directory, folder, id)).ToArray();
        }

        internal static bool IsPrivateKey(string path)
        {
            return IsPrivateHeader(ReadHeader(path));
        }

        internal static bool IsKey(string path)
        {
            var header = ReadHeader(path);
            return IsPrivateHeader(header) || System.Text.RegularExpressions.Regex.IsMatch(header,
                @"\A(?:ssh-|ecdsa-sha2-|sk-)[^ \t]+[ \t]+[A-Za-z0-9+/]{16,}");
        }

        private static bool IsPrivateHeader(string header)
        {
            return header.StartsWith("-----BEGIN ", StringComparison.Ordinal) && header.EndsWith("PRIVATE KEY-----", StringComparison.Ordinal);
        }

        private static string ReadHeader(string path)
        {
            try
            {
                using (var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    var buffer = new byte[160];
                    int count = stream.Read(buffer, 0, buffer.Length);
                    var content = System.Text.Encoding.ASCII.GetString(buffer, 0, count);
                    int end = content.IndexOfAny(new[] { '\r', '\n' });
                    return end < 0 ? content : content.Substring(0, end);
                }
            }
            catch (Exception ex) when (Theme.IsFileError(ex)) { return ""; }
        }
    }
}
