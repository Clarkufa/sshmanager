using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace SshManager
{
    /// <summary>A VNC error with a message for the user.</summary>
    internal class RfbException : IOException
    {
        public RfbException(string message, Exception inner = null) : base(message, inner) { }
    }

    /// <summary>The server asks for a VNC password and none was given: ask the user and connect again.</summary>
    internal sealed class RfbPasswordRequired : RfbException
    {
        public RfbPasswordRequired() : base("Нужен пароль VNC.") { }
    }

    /// <summary>The server rejected the password.</summary>
    internal sealed class RfbAuthenticationFailed : RfbException
    {
        public RfbAuthenticationFailed(string reason) : base("Неверный пароль VNC." + (String.IsNullOrEmpty(reason) ? "" : " " + reason)) { }
    }

    /// <summary>The part of <see cref="VncClient"/> the 2.0 core shares: VNC Authentication (RFC 6143 §7.2.2).</summary>
    internal sealed partial class VncClient
    {
        internal static byte[] EncryptChallenge(byte[] challenge, string password)
        {
            var key = new byte[8];
            var bytes = Encoding.GetEncoding(28591).GetBytes(password ?? "");
            for (int i = 0; i < 8 && i < bytes.Length; i++)
            {
                int value = bytes[i], reversed = 0;
                for (int bit = 0; bit < 8; bit++) if ((value & (1 << bit)) != 0) reversed |= 0x80 >> bit;
                key[i] = (byte)reversed;
            }
            if (DES.IsWeakKey(key) || DES.IsSemiWeakKey(key)) throw new RfbException("Этот пароль VNC не поддерживается.");
            using (var des = DES.Create())
            {
                des.Mode = CipherMode.ECB;
                des.Padding = PaddingMode.None;
                des.Key = key;
                using (var encryptor = des.CreateEncryptor())
                    return encryptor.TransformFinalBlock(challenge, 0, challenge.Length);
            }
        }
    }
}
