using System.Security.Cryptography;
using System.Text;
using Android.Content;
using Android.Security.Keystore;
using Java.Security;
using Javax.Crypto;
using Javax.Crypto.Spec;
using CipherMode = Javax.Crypto.CipherMode;
using SshManager;

namespace RemoteManager.Mobile;

/// <summary>Protects the shared catalog's password entries with a key bound to this installation.</summary>
internal sealed class AndroidCredentialStore(Context context) : ICredentialStore
{
    private const string Provider = "AndroidKeyStore";
    private const string KeyName = "remote-manager-credentials";
    private const string Transformation = "AES/GCM/NoPadding";
    private const int NonceLength = 12;
    private const int TagLength = 16;
    private static readonly object Sync = new();
    private readonly string directory = Path.Combine(context.NoBackupFilesDir!.AbsolutePath, "credentials");

    public byte[] Read(string name)
    {
        lock (Sync)
        {
            string path = FilePath(name);
            if (!File.Exists(path)) return null;
            byte[] data = File.ReadAllBytes(path);
            if (data.Length <= NonceLength + TagLength) throw new InvalidDataException("Сохранённый пароль повреждён.");

            using var store = OpenStore();
            using var key = store.GetKey(KeyName, null)
                ?? throw new CryptographicException("Ключ хранилища паролей недоступен.");
            using var cipher = Cipher.GetInstance(Transformation)!;
            using var parameters = new GCMParameterSpec(TagLength * 8, data[..NonceLength]);
            cipher.Init(CipherMode.DecryptMode, key, parameters);
            cipher.UpdateAAD(Encoding.UTF8.GetBytes(name));
            return cipher.DoFinal(data, NonceLength, data.Length - NonceLength);
        }
    }

    public void Write(string name, string user, byte[] secret)
    {
        lock (Sync)
        {
            Directory.CreateDirectory(directory);
            using var store = OpenStore();
            using var key = store.GetKey(KeyName, null) ?? GenerateKey();
            using var cipher = Cipher.GetInstance(Transformation)!;
            cipher.Init(CipherMode.EncryptMode, key);
            cipher.UpdateAAD(Encoding.UTF8.GetBytes(name));
            byte[] nonce = cipher.GetIV()!;
            if (nonce.Length != NonceLength) throw new CryptographicException("Неверный размер одноразового значения AES-GCM.");
            byte[] encrypted = cipher.DoFinal(secret)!;

            string path = FilePath(name);
            string temporary = path + ".tmp";
            try
            {
                using (var file = File.Create(temporary))
                {
                    file.Write(nonce);
                    file.Write(encrypted);
                    file.Flush(true);
                }
                File.Move(temporary, path, overwrite: true);
            }
            finally { File.Delete(temporary); }
        }
    }

    public void Delete(string name)
    {
        lock (Sync)
        {
            if (Directory.Exists(directory)) File.Delete(FilePath(name));
        }
    }

    private string FilePath(string name) =>
        Path.Combine(directory, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name))));

    private static KeyStore OpenStore()
    {
        var store = KeyStore.GetInstance(Provider)!;
        try { store.Load(null); return store; }
        catch { store.Dispose(); throw; }
    }

    private static IKey GenerateKey()
    {
        using var generator = KeyGenerator.GetInstance(KeyProperties.KeyAlgorithmAes, Provider)!;
        using var builder = new KeyGenParameterSpec.Builder(KeyName, KeyStorePurpose.Encrypt | KeyStorePurpose.Decrypt);
        using var specification = builder.SetKeySize(256)
            .SetBlockModes(KeyProperties.BlockModeGcm)
            .SetEncryptionPaddings(KeyProperties.EncryptionPaddingNone)
            .Build();
        generator.Init(specification);
        return generator.GenerateKey()!;
    }
}
