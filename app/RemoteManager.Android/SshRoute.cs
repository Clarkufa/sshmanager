using System.Globalization;
using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;
using RemoteManager.Catalog;
using SshManager;
using SshClient = Renci.SshNet.SshClient;
using SftpClient = Renci.SshNet.SftpClient;

namespace RemoteManager.Mobile;

/// <summary>SSH and SFTP over direct routes or a chain of authenticated jump hosts.</summary>
internal sealed class SshRoute(
    string sshDirectory,
    IReadOnlyList<ServerItem> servers,
    Func<string, string, CancellationToken, Task<bool>> trust,
    Func<string, string, CancellationToken, Task<string>> prompt) : IDisposable
{
    private static readonly object TrustLock = new();
    private readonly List<IDisposable> resources = new();

    public async Task<SshClient> ConnectShell(ServerItem server, CancellationToken cancellation)
    {
        var route = await EstablishJumps(server.Ssh.Get("proxyjump"), cancellation);
        var client = await Connect(server, route, info => new SshClient(info), cancellation);
        foreach (var line in server.Ssh.Forwards)
        {
            cancellation.ThrowIfCancellationRequested();
            string[] parts = line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) throw new InvalidDataException("Проверьте правило проброса портов.");
            var (listenHost, listenPort) = ReadEndpoint(parts[1], "127.0.0.1", 0);
            if (listenPort == 0) throw new InvalidDataException("Проверьте порт в правиле «" + line + "».");
            if (parts[0] == "DynamicForward" && parts.Length == 2)
            {
                StartForward(client, new ForwardedPortDynamic(listenHost, listenPort));
                continue;
            }

            if (parts.Length != 3) throw new InvalidDataException("Проверьте правило проброса портов.");
            var (targetHost, targetPort) = ReadEndpoint(parts[2], null, 0);
            if (targetPort == 0 || targetHost == null) throw new InvalidDataException("Проверьте адрес в правиле «" + line + "».");
            ForwardedPort forward = parts[0] switch
            {
                "LocalForward" => new ForwardedPortLocal(listenHost, listenPort, targetHost, targetPort),
                "RemoteForward" => new ForwardedPortRemote(listenHost, listenPort, targetHost, targetPort),
                _ => throw new InvalidDataException("Неизвестный проброс портов.")
            };
            StartForward(client, forward);
        }
        return client;
    }

    public async Task<SftpClient> ConnectFiles(ServerItem server, CancellationToken cancellation)
    {
        var route = await EstablishJumps(server.Ssh.Get("proxyjump"), cancellation);
        return await Connect(server, route, info => new SftpClient(info), cancellation);
    }

    public async Task<uint> Tunnel(ServerItem jump, string host, uint port, CancellationToken cancellation)
    {
        var route = await EstablishJumps(jump.Ssh.Get("proxyjump"), cancellation);
        var client = await Connect(jump, route, info => new SshClient(info), cancellation);
        return Forward(client, host, port).BoundPort;
    }

    private async Task<SshClient> EstablishJumps(string text, CancellationToken cancellation)
    {
        SshClient previous = null;
        if (string.IsNullOrWhiteSpace(text) || text.Equals("none", StringComparison.OrdinalIgnoreCase)) return null;
        var jumps = text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string address in jumps)
        {
            var server = servers.FirstOrDefault(item => item.Kind == ServerKind.Ssh &&
                item.Name.Equals(address, StringComparison.OrdinalIgnoreCase));
            if (server == null)
            {
                var parts = address.Split('@', 2);
                var (host, port) = ReadEndpoint(parts[^1], parts[^1], 22);
                server = new ServerItem { Name = address, Host = host, Port = (int)port, User = parts.Length == 2 ? parts[0] : "" };
            }
            previous = await Connect(server, previous, info => new SshClient(info), cancellation);
        }
        return previous;
    }

    private async Task<T> Connect<T>(ServerItem server, SshClient upstream, Func<ConnectionInfo, T> create, CancellationToken cancellation)
        where T : BaseClient
    {
        cancellation.ThrowIfCancellationRequested();
        string user = server.User;
        if (string.IsNullOrEmpty(user))
        {
            user = await Prompt(server.Name, "Пользователь", cancellation);
            if (string.IsNullOrWhiteSpace(user)) throw new OperationCanceledException();
        }
        var keys = new List<IPrivateKeySource>();
        var missing = new List<string>();
        foreach (var identity in server.Ssh?.Keys ?? [])
        {
            if (identity.Value.Equals("none", StringComparison.OrdinalIgnoreCase)) continue;
            string file = KeyPath(identity.Value);
            if (file == null || !File.Exists(file)) { missing.Add(identity.Value); continue; }
            PrivateKeyFile key;
            try { key = new PrivateKeyFile(file); }
            catch (SshPassPhraseNullOrEmptyException)
            {
                string phrase = await Prompt(server.Name, "Пароль закрытого ключа", cancellation);
                if (phrase == null) throw new OperationCanceledException();
                key = new PrivateKeyFile(file, phrase);
            }
            resources.Add(key);
            keys.Add(key);
        }

        string secret;
        byte[] stored = SshPasswords.Read(PasswordTarget.From(server.Ssh));
        try { secret = stored == null ? null : Encoding.UTF8.GetString(stored); }
        finally { SshPasswords.Clear(stored); }

        var methods = new List<AuthenticationMethod>();
        if (keys.Count > 0) methods.Add(new PrivateKeyAuthenticationMethod(user, keys.ToArray()));
        if (secret == null && keys.Count == 0)
        {
            if (missing.Count > 0) throw new FileNotFoundException("Ключ SSH недоступен: " + missing[0]);
            secret = await Prompt(server.Name, "Пароль SSH", cancellation);
            if (secret == null) throw new OperationCanceledException();
        }
        if (secret != null) methods.Add(new PasswordAuthenticationMethod(user, secret));
        var interactive = new KeyboardInteractiveAuthenticationMethod(user);
        interactive.AuthenticationPrompt += (_, args) =>
        {
            foreach (var question in args.Prompts)
            {
                string answer = secret != null && !question.IsEchoed && question.Request.Contains("password", StringComparison.OrdinalIgnoreCase)
                    ? secret : Prompt(server.Name, question.Request, cancellation).GetAwaiter().GetResult();
                if (answer == null) throw new OperationCanceledException();
                question.Response = answer;
            }
        };
        methods.Add(interactive);
        foreach (var method in methods) resources.Add(method);

        string host = server.Host;
        int port = server.Port;
        if (upstream != null)
        {
            host = "127.0.0.1";
            port = (int)Forward(upstream, server.Host, (uint)server.Port).BoundPort;
        }
        var info = new ConnectionInfo(host, port, user, methods.ToArray()) { Timeout = TimeSpan.FromSeconds(15) };
        OrderHostKeys(info, server);
        var client = create(info);
        resources.Add(client);
        client.KeepAliveInterval = TimeSpan.FromSeconds(25);
        Exception refused = null;
        client.HostKeyReceived += (_, args) =>
        {
            args.CanTrust = false;
            try { args.CanTrust = AcceptKey(server, args, cancellation); }
            catch (Exception error) { refused = error; }
        };
        try { await client.ConnectAsync(cancellation); }
        catch (SshException) when (refused != null) { throw refused; }
        return client;
    }

    private Task<string> Prompt(string title, string message, CancellationToken cancellation) =>
        prompt(title, message, cancellation).WaitAsync(cancellation);

    private void OrderHostKeys(ConnectionInfo info, ServerItem server)
    {
        string host = KnownHostsFile.HostName(server.Host, server.Port);
        string[] saved;
        lock (TrustLock)
            saved = KnownHostsFile.Load(Path.Combine(sshDirectory, "known_hosts")).Entries
                .Where(entry => entry.Marker.Length == 0 && entry.IsFor(host)).Select(entry => entry.KeyType).ToArray();
        var algorithms = info.HostKeyAlgorithms;
        string[] order = KnownHostsFile.HostKeyOrder(algorithms.Keys, saved);
        foreach (string name in algorithms.Keys.Except(order).ToArray()) algorithms.Remove(name);
        for (int i = 0; i < order.Length; i++) algorithms.SetPosition(order[i], i);
    }

    private bool AcceptKey(ServerItem server, HostKeyEventArgs args, CancellationToken cancellation)
    {
        string host = KnownHostsFile.HostName(server.Host, server.Port);
        string file = Path.Combine(sshDirectory, "known_hosts");
        string key = Convert.ToBase64String(args.HostKey);
        bool? Check(KnownHostsFile known)
        {
            var existing = known.Entries.Where(entry => entry.IsFor(host)).ToArray();
            if (existing.Any(entry => entry.Marker == "@revoked" && entry.Key == key))
                throw new SshConnectionException("Ключ сервера отозван: " + host);
            var pins = existing.Where(entry => entry.Marker.Length == 0).ToArray();
            if (pins.Length == 0) return null;
            if (pins.Any(entry => entry.Key == key)) return true;
            throw new SshConnectionException("Ключ сервера изменился: " + host + "\nSHA256:" + args.FingerPrintSHA256);
        }

        lock (TrustLock)
        {
            if (Check(KnownHostsFile.Load(file)) == true) return true;
        }
        if (!trust(host, "SHA256:" + args.FingerPrintSHA256, cancellation).WaitAsync(cancellation).GetAwaiter().GetResult())
            return false;
        lock (TrustLock)
        {
            var known = KnownHostsFile.Load(file);
            if (Check(known) != true) known.Replace(host, [host + " " + args.HostKeyName + " " + key]);
        }
        return true;
    }

    private string KeyPath(string value)
    {
        const string prefix = "~/.ssh/";
        if (value.StartsWith(prefix, StringComparison.Ordinal)) value = value[prefix.Length..];
        else if (Path.IsPathRooted(value)) return null;
        string path = Path.GetFullPath(Path.Combine(sshDirectory, value));
        return path.StartsWith(sshDirectory + Path.DirectorySeparatorChar, StringComparison.Ordinal) ? path : null;
    }

    internal static void ForgetHost(string path, KnownHostEntry selected)
    {
        lock (TrustLock)
        {
            var known = KnownHostsFile.Load(path);
            known.Remove(known.Entries.Where(entry => entry.Hosts == selected.Hosts && entry.Key == selected.Key && entry.Marker == selected.Marker));
        }
    }

    private ForwardedPortLocal Forward(SshClient client, string host, uint port)
    {
        var forward = new ForwardedPortLocal("127.0.0.1", 0, host, port);
        StartForward(client, forward);
        return forward;
    }

    private void StartForward(SshClient client, ForwardedPort forward)
    {
        resources.Add(forward);
        client.AddForwardedPort(forward);
        forward.Start();
    }

    private static (string Host, uint Port) ReadEndpoint(string value, string fallback, uint port)
    {
        if (System.Net.IPAddress.TryParse(value, out var address) && address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
            return (value.Trim('[', ']'), port);
        int colon = value.LastIndexOf(':');
        if (colon >= 0 && uint.TryParse(value[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out uint parsed))
            return (value[..colon].Trim('[', ']'), parsed <= 65535 ? parsed : 0);
        if (uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out parsed))
            return (fallback, parsed <= 65535 ? parsed : 0);
        return (value.Trim('[', ']'), port);
    }

    public void Dispose()
    {
        for (int i = resources.Count - 1; i >= 0; i--) resources[i].Dispose();
        resources.Clear();
    }
}
