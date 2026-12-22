using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Nodecraft.Runtime.Tests;

/// <summary>
/// Small in-process mail servers (SMTP, POP3, IMAP) for the email plugin's tests: plain TCP on a free local port, no TLS,
/// speaking just enough of each protocol for MailKit's client. Not general-purpose.
/// </summary>
internal abstract class FakeMailServer : IAsyncDisposable
{
    // Latin-1 maps bytes 1:1, so message bodies pass through unchanged.
    protected static readonly Encoding Wire = Encoding.Latin1;

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _accepting;

    protected FakeMailServer()
    {
        _listener.Start();
        _accepting = AcceptAsync();
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>Every command line clients sent, in order.</summary>
    public ConcurrentQueue<string> Commands { get; } = new();

    public string Username { get; init; } = "bot@example.com";

    public string Password { get; init; } = "secret";

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        try
        {
            await _accepting;
        }
        catch (Exception)
        {
            // Stopping.
        }
    }

    protected abstract Task ServeAsync(Session session, CancellationToken cancellationToken);

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (Exception)
            {
                return;
            }

            _ = Task.Run(async () =>
            {
                using (client)
                {
                    try
                    {
                        await ServeAsync(new Session(client.GetStream(), Commands), _stop.Token);
                    }
                    catch (Exception)
                    {
                        // The client went away.
                    }
                }
            });
        }
    }

    protected sealed class Session(NetworkStream stream, ConcurrentQueue<string> log)
    {
        private readonly byte[] _buffer = new byte[64 * 1024];
        private int _start;
        private int _end;

        public async Task<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            var line = await ReadRawLineAsync(cancellationToken);
            if (line is not null)
            {
                log.Enqueue(line);
            }

            return line;
        }

        public async Task<string?> ReadRawLineAsync(CancellationToken cancellationToken)
        {
            var bytes = new List<byte>();
            while (true)
            {
                if (_start == _end)
                {
                    _start = 0;
                    _end = await stream.ReadAsync(_buffer, cancellationToken);
                    if (_end == 0)
                    {
                        return bytes.Count == 0 ? null : Wire.GetString(bytes.ToArray());
                    }
                }

                var b = _buffer[_start++];
                if (b == '\n')
                {
                    if (bytes.Count > 0 && bytes[^1] == '\r')
                    {
                        bytes.RemoveAt(bytes.Count - 1);
                    }

                    return Wire.GetString(bytes.ToArray());
                }

                bytes.Add(b);
            }
        }

        public async Task<byte[]> ReadBytesAsync(int count, CancellationToken cancellationToken)
        {
            var result = new byte[count];
            var filled = 0;
            while (filled < count)
            {
                if (_start == _end)
                {
                    _start = 0;
                    _end = await stream.ReadAsync(_buffer, cancellationToken);
                    if (_end == 0)
                    {
                        throw new EndOfStreamException();
                    }
                }

                var n = Math.Min(count - filled, _end - _start);
                Array.Copy(_buffer, _start, result, filled, n);
                _start += n;
                filled += n;
            }

            return result;
        }

        public Task WriteLineAsync(string line, CancellationToken cancellationToken) => WriteAsync(line + "\r\n", cancellationToken);

        public async Task WriteAsync(string text, CancellationToken cancellationToken)
        {
            await stream.WriteAsync(Wire.GetBytes(text), cancellationToken);
            await stream.FlushAsync(cancellationToken);
        }
    }

    /// <summary>Lines of a message, dot-stuffed and ended with "." as SMTP DATA and POP3 RETR send them.</summary>
    protected static string DotStuffed(string message)
    {
        var builder = new StringBuilder();
        foreach (var line in message.ReplaceLineEndings("\n").Split('\n'))
        {
            builder.Append(line.StartsWith('.') ? "." + line : line).Append("\r\n");
        }

        return builder.Append(".\r\n").ToString();
    }

    protected static string Decode64(string value) => Wire.GetString(Convert.FromBase64String(value.Trim()));
}

/// <summary>An SMTP server that accepts every message (AUTH PLAIN or LOGIN) and keeps it.</summary>
internal sealed class FakeSmtpServer : FakeMailServer
{
    public ConcurrentQueue<ReceivedMail> Received { get; } = new();

    public string? Authenticated { get; private set; }

    protected override async Task ServeAsync(Session s, CancellationToken ct)
    {
        await s.WriteLineAsync("220 fake.local ESMTP ready", ct);
        string? from = null;
        var to = new List<string>();
        while (await s.ReadLineAsync(ct) is { } line)
        {
            var verb = line.Split(' ', 2)[0].ToUpperInvariant();
            switch (verb)
            {
                case "EHLO":
                    await s.WriteAsync("250-fake.local\r\n250-AUTH PLAIN LOGIN\r\n250-8BITMIME\r\n250 SIZE 10000000\r\n", ct);
                    break;
                case "HELO":
                    await s.WriteLineAsync("250 fake.local", ct);
                    break;
                case "AUTH":
                    await AuthenticateAsync(s, line, ct);
                    break;
                case "MAIL":
                    from = Address(line);
                    to.Clear();
                    await s.WriteLineAsync("250 2.1.0 OK", ct);
                    break;
                case "RCPT":
                    to.Add(Address(line));
                    await s.WriteLineAsync("250 2.1.5 OK", ct);
                    break;
                case "DATA":
                    await s.WriteLineAsync("354 End data with <CR><LF>.<CR><LF>", ct);
                    var data = new StringBuilder();
                    while (await s.ReadRawLineAsync(ct) is { } dataLine && dataLine != ".")
                    {
                        data.Append(dataLine.StartsWith("..", StringComparison.Ordinal) ? dataLine[1..] : dataLine).Append("\r\n");
                    }

                    Received.Enqueue(new ReceivedMail(from ?? "", [.. to], data.ToString()));
                    await s.WriteLineAsync($"250 2.0.0 OK queued as Q{Received.Count}", ct);
                    break;
                case "RSET" or "NOOP":
                    await s.WriteLineAsync("250 OK", ct);
                    break;
                case "QUIT":
                    await s.WriteLineAsync("221 Bye", ct);
                    return;
                default:
                    await s.WriteLineAsync("502 Not implemented", ct);
                    break;
            }
        }
    }

    private async Task AuthenticateAsync(Session s, string line, CancellationToken ct)
    {
        var parts = line.Split(' ');
        string user, password;
        if (parts[1].Equals("PLAIN", StringComparison.OrdinalIgnoreCase))
        {
            var initial = parts.Length > 2 ? parts[2] : null;
            if (initial is null)
            {
                await s.WriteLineAsync("334 ", ct);
                initial = await s.ReadRawLineAsync(ct);
            }

            var fields = Decode64(initial!).Split('\0');
            (user, password) = (fields[1], fields[2]);
        }
        else
        {
            await s.WriteLineAsync("334 VXNlcm5hbWU6", ct);
            user = Decode64((await s.ReadRawLineAsync(ct))!);
            await s.WriteLineAsync("334 UGFzc3dvcmQ6", ct);
            password = Decode64((await s.ReadRawLineAsync(ct))!);
        }

        if (user == Username && password == Password)
        {
            Authenticated = user;
            await s.WriteLineAsync("235 2.7.0 Authentication successful", ct);
        }
        else
        {
            await s.WriteLineAsync("535 5.7.8 Authentication credentials invalid", ct);
        }
    }

    private static string Address(string line)
    {
        var start = line.IndexOf('<');
        var end = line.IndexOf('>');
        return start >= 0 && end > start ? line[(start + 1)..end] : "";
    }

    public sealed record ReceivedMail(string From, IReadOnlyList<string> To, string Data);
}

/// <summary>A POP3 mailbox holding some messages, each with a UIDL.</summary>
internal sealed class FakePop3Server : FakeMailServer
{
    public List<(string Uidl, string Raw)> Messages { get; } = [];

    protected override async Task ServeAsync(Session s, CancellationToken ct)
    {
        await s.WriteLineAsync("+OK fake POP3 ready", ct);
        var user = "";
        var deleted = new HashSet<int>();
        while (await s.ReadLineAsync(ct) is { } line)
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var arg = parts.Length > 1 && int.TryParse(parts[1], out var n) ? n : 0;
            List<(string Uidl, string Raw)> list;
            lock (Messages)
            {
                list = [.. Messages];
            }

            switch (parts[0].ToUpperInvariant())
            {
                case "CAPA":
                    await s.WriteAsync("+OK\r\nUSER\r\nUIDL\r\nTOP\r\n.\r\n", ct);
                    break;
                case "USER":
                    user = parts.Length > 1 ? parts[1] : "";
                    await s.WriteLineAsync("+OK", ct);
                    break;
                case "PASS":
                    await s.WriteLineAsync(user == Username && line[5..] == Password ? "+OK logged in" : "-ERR [AUTH] invalid login", ct);
                    break;
                case "STAT":
                    await s.WriteLineAsync($"+OK {list.Count} {list.Sum(m => m.Raw.Length)}", ct);
                    break;
                case "LIST":
                    await s.WriteAsync("+OK\r\n" + string.Concat(list.Select((m, i) => $"{i + 1} {m.Raw.Length}\r\n")) + ".\r\n", ct);
                    break;
                case "UIDL" when arg > 0:
                    await s.WriteLineAsync($"+OK {arg} {list[arg - 1].Uidl}", ct);
                    break;
                case "UIDL":
                    await s.WriteAsync("+OK\r\n" + string.Concat(list.Select((m, i) => $"{i + 1} {m.Uidl}\r\n")) + ".\r\n", ct);
                    break;
                case "RETR":
                    await s.WriteAsync("+OK\r\n" + DotStuffed(list[arg - 1].Raw), ct);
                    break;
                case "TOP":
                    var raw = list[arg - 1].Raw.ReplaceLineEndings("\r\n");
                    var headers = raw[..(raw.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 2)];
                    await s.WriteAsync("+OK\r\n" + DotStuffed(headers), ct);
                    break;
                case "DELE":
                    deleted.Add(arg - 1);
                    await s.WriteLineAsync("+OK deleted", ct);
                    break;
                case "NOOP" or "RSET":
                    await s.WriteLineAsync("+OK", ct);
                    break;
                case "QUIT":
                    lock (Messages)
                    {
                        foreach (var index in deleted.OrderDescending())
                        {
                            Messages.RemoveAt(index);
                        }
                    }

                    await s.WriteLineAsync("+OK bye", ct);
                    return;
                default:
                    await s.WriteLineAsync("-ERR unknown command", ct);
                    break;
            }
        }
    }
}

/// <summary>An IMAP server with an INBOX (and any other folders added), UIDs, \Seen and \Deleted flags and UID SEARCH.</summary>
internal sealed class FakeImapServer : FakeMailServer
{
    private const string Capabilities = "IMAP4rev1 UIDPLUS";
    private readonly object _gate = new();
    private uint _nextUid = 1;

    public uint UidValidity { get; set; } = 1000;

    public Dictionary<string, List<ImapMessage>> Folders { get; } = new(StringComparer.Ordinal) { ["INBOX"] = [] };

    public ImapMessage Add(string raw, bool seen = false, string folder = "INBOX")
    {
        lock (_gate)
        {
            var message = new ImapMessage(_nextUid++, raw.ReplaceLineEndings("\r\n"));
            if (seen)
            {
                message.Flags.Add(@"\Seen");
            }

            Folders[folder].Add(message);
            return message;
        }
    }

    public List<ImapMessage> Messages(string folder = "INBOX")
    {
        lock (_gate)
        {
            return [.. Folders[folder]];
        }
    }

    protected override async Task ServeAsync(Session s, CancellationToken ct)
    {
        await s.WriteLineAsync($"* OK [CAPABILITY {Capabilities}] fake IMAP ready", ct);
        string? selected = null;
        while (await s.ReadLineAsync(ct) is { } first)
        {
            // A client literal ({n}) is followed by its bytes and the rest of the command.
            var line = first;
            while (line.EndsWith('}') && line.LastIndexOf('{') is var open and >= 0 && int.TryParse(line[(open + 1)..^1].TrimEnd('+'), out var size))
            {
                await s.WriteLineAsync("+ Ready", ct);
                var literal = Wire.GetString(await s.ReadBytesAsync(size, ct));
                line = line[..open] + Quote(literal) + await s.ReadRawLineAsync(ct);
            }

            var tokens = Tokenize(line);
            var tag = tokens[0];
            var command = tokens.Count > 1 ? tokens[1].ToUpperInvariant() : "";
            var args = tokens.Skip(2).ToList();
            if (command == "UID" && args.Count > 0)
            {
                command = "UID " + args[0].ToUpperInvariant();
                args = args.Skip(1).ToList();
            }

            switch (command)
            {
                case "CAPABILITY":
                    await s.WriteLineAsync($"* CAPABILITY {Capabilities}", ct);
                    await s.WriteLineAsync($"{tag} OK CAPABILITY completed", ct);
                    break;
                case "LOGIN":
                    await s.WriteLineAsync(args.Count >= 2 && args[0] == Username && args[1] == Password
                        ? $"{tag} OK [CAPABILITY {Capabilities}] LOGIN completed"
                        : $"{tag} NO [AUTHENTICATIONFAILED] Invalid credentials", ct);
                    break;
                case "LIST" or "LSUB":
                    await ListAsync(s, tag, command, args, ct);
                    break;
                case "SELECT" or "EXAMINE":
                    selected = await SelectAsync(s, tag, command, args[0], ct);
                    break;
                case "CREATE":
                    lock (_gate)
                    {
                        Folders.TryAdd(args[0], []);
                    }

                    await s.WriteLineAsync($"{tag} OK CREATE completed", ct);
                    break;
                case "UID SEARCH":
                    await s.WriteLineAsync("* SEARCH " + string.Join(' ', Search(selected!, args)), ct);
                    await s.WriteLineAsync($"{tag} OK SEARCH completed", ct);
                    break;
                case "UID FETCH":
                    await FetchAsync(s, selected!, args, ct);
                    await s.WriteLineAsync($"{tag} OK FETCH completed", ct);
                    break;
                case "UID STORE":
                    await StoreAsync(s, selected!, args, ct);
                    await s.WriteLineAsync($"{tag} OK STORE completed", ct);
                    break;
                case "UID COPY":
                    lock (_gate)
                    {
                        foreach (var m in Folders[selected!].Where(m => InSet(m.Uid, args[0], selected!)).ToList())
                        {
                            Folders[args[1]].Add(new ImapMessage(_nextUid++, m.Raw));
                        }
                    }

                    await s.WriteLineAsync($"{tag} OK COPY completed", ct);
                    break;
                case "UID EXPUNGE" or "EXPUNGE":
                    await ExpungeAsync(s, selected!, command == "EXPUNGE" ? null : args[0], ct);
                    await s.WriteLineAsync($"{tag} OK EXPUNGE completed", ct);
                    break;
                case "NOOP" or "CHECK":
                    await s.WriteLineAsync($"{tag} OK {command} completed", ct);
                    break;
                case "CLOSE" or "UNSELECT":
                    selected = null;
                    await s.WriteLineAsync($"{tag} OK {command} completed", ct);
                    break;
                case "LOGOUT":
                    await s.WriteLineAsync("* BYE logging out", ct);
                    await s.WriteLineAsync($"{tag} OK LOGOUT completed", ct);
                    return;
                default:
                    await s.WriteLineAsync($"{tag} BAD unknown command {command}", ct);
                    break;
            }
        }
    }

    private async Task ListAsync(Session s, string tag, string command, List<string> args, CancellationToken ct)
    {
        var pattern = args.Count > 1 ? args[^1] : "";
        if (pattern.Length == 0)
        {
            await s.WriteLineAsync($"* {command} (\\Noselect) \"/\" \"\"", ct);
        }
        else
        {
            List<string> names;
            lock (_gate)
            {
                names = [.. Folders.Keys];
            }

            foreach (var name in names.Where(n => Matches(pattern, n)))
            {
                await s.WriteLineAsync($"* {command} (\\HasNoChildren) \"/\" {Quote(name)}", ct);
            }
        }

        await s.WriteLineAsync($"{tag} OK {command} completed", ct);
    }

    private static bool Matches(string pattern, string name) =>
        pattern is "*" or "%" || string.Equals(pattern, name, StringComparison.OrdinalIgnoreCase);

    private async Task<string?> SelectAsync(Session s, string tag, string command, string name, CancellationToken ct)
    {
        var folder = Folders.Keys.FirstOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase));
        if (folder is null)
        {
            await s.WriteLineAsync($"{tag} NO [NONEXISTENT] No such folder", ct);
            return null;
        }

        List<ImapMessage> messages;
        uint next;
        lock (_gate)
        {
            messages = [.. Folders[folder]];
            next = _nextUid;
        }

        await s.WriteAsync(
            "* FLAGS (\\Seen \\Deleted \\Flagged \\Answered \\Draft)\r\n"
            + "* OK [PERMANENTFLAGS (\\Seen \\Deleted \\Flagged \\Answered \\Draft \\*)] Flags permitted\r\n"
            + $"* {messages.Count} EXISTS\r\n* 0 RECENT\r\n"
            + $"* OK [UIDVALIDITY {UidValidity}] UIDs valid\r\n* OK [UIDNEXT {next}] Predicted next UID\r\n"
            + $"{tag} OK [{(command == "SELECT" ? "READ-WRITE" : "READ-ONLY")}] {command} completed\r\n", ct);
        return folder;
    }

    private List<uint> Search(string folder, List<string> criteria)
    {
        List<ImapMessage> messages;
        lock (_gate)
        {
            messages = [.. Folders[folder]];
        }

        IEnumerable<ImapMessage> result = messages;
        for (var i = 0; i < criteria.Count; i++)
        {
            var key = criteria[i].ToUpperInvariant();
            switch (key)
            {
                case "ALL" or "(" or ")":
                    break;
                case "CHARSET":
                    i++;
                    break;
                case "UNSEEN":
                    result = result.Where(m => !m.Flags.Contains(@"\Seen"));
                    break;
                case "SEEN":
                    result = result.Where(m => m.Flags.Contains(@"\Seen"));
                    break;
                case "UID":
                    var set = criteria[++i];
                    result = result.Where(m => InSet(m.Uid, set, folder));
                    break;
                case "FROM":
                    var from = criteria[++i];
                    result = result.Where(m => Header(m.Raw, "From").Contains(from, StringComparison.OrdinalIgnoreCase));
                    break;
                case "SUBJECT":
                    var subject = criteria[++i];
                    result = result.Where(m => Header(m.Raw, "Subject").Contains(subject, StringComparison.OrdinalIgnoreCase));
                    break;
                case "HEADER":
                    var name = criteria[++i];
                    var value = criteria[++i];
                    result = result.Where(m => Header(m.Raw, name).Contains(value, StringComparison.OrdinalIgnoreCase));
                    break;
                case "SINCE" or "SENTSINCE" or "BEFORE" or "ON":
                    i++; // Dates aren't checked.
                    break;
                default:
                    throw new NotSupportedException("Fake IMAP can't search by " + key);
            }
        }

        return result.Select(m => m.Uid).ToList();
    }

    private async Task FetchAsync(Session s, string folder, List<string> args, CancellationToken ct)
    {
        var items = string.Join(' ', args.Skip(1)).ToUpperInvariant();
        List<ImapMessage> messages;
        lock (_gate)
        {
            messages = [.. Folders[folder]];
        }

        for (var i = 0; i < messages.Count; i++)
        {
            var m = messages[i];
            if (!InSet(m.Uid, args[0], folder))
            {
                continue;
            }

            var parts = new List<string> { $"UID {m.Uid}" };
            if (items.Contains("FLAGS"))
            {
                parts.Add($"FLAGS ({string.Join(' ', m.Flags)})");
            }

            if (items.Contains("RFC822.SIZE"))
            {
                parts.Add($"RFC822.SIZE {m.Raw.Length}");
            }

            if (items.Contains("INTERNALDATE"))
            {
                parts.Add("INTERNALDATE \"07-Dec-2026 10:00:00 +0000\"");
            }

            if (items.Contains("BODY.PEEK[]") || items.Contains("BODY[]") || items.Contains("RFC822)"))
            {
                parts.Add($"BODY[] {{{Wire.GetByteCount(m.Raw)}}}\r\n{m.Raw}");
            }

            await s.WriteAsync($"* {i + 1} FETCH ({string.Join(' ', parts)})\r\n", ct);
        }
    }

    private async Task StoreAsync(Session s, string folder, List<string> args, CancellationToken ct)
    {
        var mode = args[1].ToUpperInvariant();
        var flags = args.Skip(2).Select(f => f.Trim('(', ')')).Where(f => f.Length > 0).ToList();
        List<ImapMessage> messages;
        lock (_gate)
        {
            messages = [.. Folders[folder]];
            foreach (var m in messages.Where(m => InSet(m.Uid, args[0], folder)))
            {
                if (mode.StartsWith('+'))
                {
                    m.Flags.UnionWith(flags);
                }
                else if (mode.StartsWith('-'))
                {
                    m.Flags.ExceptWith(flags);
                }
                else
                {
                    m.Flags.Clear();
                    m.Flags.UnionWith(flags);
                }
            }
        }

        if (!mode.EndsWith(".SILENT"))
        {
            for (var i = 0; i < messages.Count; i++)
            {
                if (InSet(messages[i].Uid, args[0], folder))
                {
                    await s.WriteAsync($"* {i + 1} FETCH (UID {messages[i].Uid} FLAGS ({string.Join(' ', messages[i].Flags)}))\r\n", ct);
                }
            }
        }
    }

    private async Task ExpungeAsync(Session s, string folder, string? set, CancellationToken ct)
    {
        var gone = new List<int>();
        lock (_gate)
        {
            var messages = Folders[folder];
            for (var i = messages.Count - 1; i >= 0; i--)
            {
                if (messages[i].Flags.Contains(@"\Deleted") && (set is null || InSet(messages[i].Uid, set, folder)))
                {
                    messages.RemoveAt(i);
                    gone.Add(i + 1);
                }
            }
        }

        foreach (var sequence in gone)
        {
            await s.WriteLineAsync($"* {sequence} EXPUNGE", ct);
        }
    }

    // "1:3,7" or "5:*"; '*' is the highest UID in the folder.
    private bool InSet(uint uid, string set, string folder)
    {
        uint highest;
        lock (_gate)
        {
            highest = Folders[folder].Count == 0 ? 0 : Folders[folder].Max(m => m.Uid);
        }

        foreach (var range in set.Split(','))
        {
            var ends = range.Split(':');
            var a = ends[0] == "*" ? highest : uint.Parse(ends[0]);
            var b = ends.Length == 1 ? a : ends[1] == "*" ? highest : uint.Parse(ends[1]);
            if (uid >= Math.Min(a, b) && uid <= Math.Max(a, b))
            {
                return true;
            }
        }

        return false;
    }

    private static string Header(string raw, string name)
    {
        foreach (var line in raw.Split("\r\n"))
        {
            if (line.Length == 0)
            {
                break;
            }

            if (line.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase))
            {
                return line[(name.Length + 1)..].Trim();
            }
        }

        return "";
    }

    private static string Quote(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    // Atoms, "quoted strings" (unquoted) and parentheses as their own tokens; a (FLAGS list) stays one token per flag.
    private static List<string> Tokenize(string line)
    {
        var tokens = new List<string>();
        var i = 0;
        while (i < line.Length)
        {
            var c = line[i];
            if (c == ' ')
            {
                i++;
            }
            else if (c == '"')
            {
                var builder = new StringBuilder();
                i++;
                while (i < line.Length && line[i] != '"')
                {
                    if (line[i] == '\\' && i + 1 < line.Length)
                    {
                        i++;
                    }

                    builder.Append(line[i++]);
                }

                i++;
                tokens.Add(builder.ToString());
            }
            else if (c is '(' or ')')
            {
                tokens.Add(c.ToString());
                i++;
            }
            else
            {
                var start = i;
                var depth = 0;
                while (i < line.Length && (depth > 0 || line[i] is not (' ' or '(' or ')')))
                {
                    if (line[i] == '[')
                    {
                        depth++;
                    }
                    else if (line[i] == ']')
                    {
                        depth--;
                    }

                    i++;
                }

                tokens.Add(line[start..i]);
            }
        }

        return tokens;
    }

    public sealed class ImapMessage(uint uid, string raw)
    {
        public uint Uid { get; } = uid;

        public string Raw { get; } = raw;

        public HashSet<string> Flags { get; } = new(StringComparer.OrdinalIgnoreCase);
    }
}
