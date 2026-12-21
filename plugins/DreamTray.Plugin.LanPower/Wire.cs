using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DreamTray.Plugins.LanPower;

/// <summary>
/// The packet format. One UDP datagram per message:
/// <code>
///   "DTLP"  version(1)  HMAC-SHA256(key, json)(32)  json
/// </code>
/// Every message is signed with the network key, announcements included. A
/// signature that does not verify is not dropped: it means "a DreamTray PC with a
/// different key", which the UI shows as such so the user knows why it cannot be
/// controlled. Only signed messages can change anything — a power command, a
/// "going to sleep" notice, or the MAC addresses a wake is sent to.
/// </summary>
internal static class Wire
{
    public const int Port = 4749;
    private const byte Version = 1;
    private const int HeaderLength = 4 + 1 + 32;
    private static ReadOnlySpan<byte> Magic => "DTLP"u8;

    private static readonly JsonSerializerOptions Options = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
    };

    /// <summary>HMAC key for a user-facing network key ("ABCD-EFGH-…").</summary>
    public static byte[] DeriveKey(string networkKey) =>
        SHA256.HashData(Encoding.UTF8.GetBytes("dreamtray-lanpower/1:" + NetworkKey.Normalize(networkKey)));

    public static byte[] Seal(Message m, byte[] key)
    {
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(m, Options);
        var packet = new byte[HeaderLength + body.Length];
        Magic.CopyTo(packet);
        packet[4] = Version;
        HMACSHA256.HashData(key, body, packet.AsSpan(5, 32));
        body.CopyTo(packet, HeaderLength);
        return packet;
    }

    /// <summary>
    /// Null for anything that is not a well-formed packet of ours. Otherwise the
    /// message, with <paramref name="trusted"/> saying whether it was signed with
    /// <paramref name="key"/>.
    /// </summary>
    public static Message? Open(ReadOnlySpan<byte> packet, byte[] key, out bool trusted)
    {
        trusted = false;
        if (packet.Length <= HeaderLength || !packet[..4].SequenceEqual(Magic) || packet[4] != Version)
            return null;
        var body = packet[HeaderLength..];
        Span<byte> mac = stackalloc byte[32];
        HMACSHA256.HashData(key, body, mac);
        trusted = CryptographicOperations.FixedTimeEquals(mac, packet.Slice(5, 32));
        try
        {
            var m = JsonSerializer.Deserialize<Message>(body, Options);
            return m is { Type.Length: > 0, From.Length: > 0 } ? m : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>Message types (<see cref="Message.Type"/>).</summary>
internal static class Msg
{
    /// <summary>"I am here": identity, addresses, capabilities. <c>q</c> asks for one back.</summary>
    public const string Hello = "hello";
    /// <summary>"I am going away": sleeping, hibernating, shutting down or restarting.</summary>
    public const string Bye = "bye";
    /// <summary>A power command addressed to one machine.</summary>
    public const string Command = "cmd";
    /// <summary>The answer to a command.</summary>
    public const string Ack = "ack";
}

/// <summary>Power actions (<see cref="Message.Action"/>, and the state a bye reports).</summary>
internal static class PowerAction
{
    public const string Sleep = "sleep";
    public const string Hibernate = "hibernate";
    public const string Shutdown = "shutdown";
    public const string Restart = "restart";

    public static bool IsKnown(string? a) => a is Sleep or Hibernate or Shutdown or Restart;
}

internal sealed class Message
{
    [JsonPropertyName("t")] public string Type { get; set; } = "";
    /// <summary>Sender's machine id.</summary>
    [JsonPropertyName("id")] public string From { get; set; } = "";
    [JsonPropertyName("n")] public string? Name { get; set; }
    /// <summary>Sender's clock, Unix milliseconds (for a command: the target's clock, as the sender estimates it).</summary>
    [JsonPropertyName("ts")] public long Time { get; set; }
    /// <summary>Hello: please answer with a hello of your own.</summary>
    [JsonPropertyName("q")] public bool Query { get; set; }
    /// <summary>Command: the machine id it is for.</summary>
    [JsonPropertyName("to")] public string? To { get; set; }
    /// <summary>Command/ack: request id. Retries reuse it, so a command runs at most once.</summary>
    [JsonPropertyName("rid")] public uint Rid { get; set; }
    /// <summary>Command: what to do. Bye: what is happening.</summary>
    [JsonPropertyName("a")] public string? Action { get; set; }
    [JsonPropertyName("ok")] public bool Ok { get; set; }
    [JsonPropertyName("err")] public string? Error { get; set; }
    [JsonPropertyName("nics")] public List<NicInfo>? Nics { get; set; }
    /// <summary>Supported actions beyond shutdown/restart: "sleep", "hibernate".</summary>
    [JsonPropertyName("caps")] public List<string>? Caps { get; set; }
    /// <summary>Hello: this machine accepts power commands.</summary>
    [JsonPropertyName("rc")] public bool AcceptsCommands { get; set; }
    [JsonPropertyName("v")] public string? Version { get; set; }
}

/// <summary>One network adapter of a machine: what a Wake-on-LAN packet needs.</summary>
internal sealed class NicInfo
{
    /// <summary>MAC address, 12 upper-case hex digits.</summary>
    [JsonPropertyName("m")] public string Mac { get; set; } = "";
    [JsonPropertyName("ip")] public string? Ip { get; set; }
    [JsonPropertyName("p")] public int Prefix { get; set; }
    /// <summary>Wi-Fi adapter: Wake-on-LAN rarely works through one.</summary>
    [JsonPropertyName("w")] public bool Wireless { get; set; }

    public string MacDisplay =>
        Mac.Length == 12 ? string.Join("-", Enumerable.Range(0, 6).Select(i => Mac.Substring(i * 2, 2))) : Mac;
}

/// <summary>
/// The shared secret, in a form a person can read off one screen and type into
/// another: 16 characters from an alphabet without look-alikes (no 0/O, 1/I),
/// grouped in fours — 80 bits.
/// </summary>
internal static class NetworkKey
{
    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    public const int Length = 16;

    public static string Generate()
    {
        Span<byte> bytes = stackalloc byte[Length];
        RandomNumberGenerator.Fill(bytes);
        var chars = new char[Length];
        for (int i = 0; i < Length; i++) chars[i] = Alphabet[bytes[i] % Alphabet.Length];
        return Format(new string(chars));
    }

    /// <summary>Upper case, letters and digits only — dashes, spaces and case do not matter.</summary>
    public static string Normalize(string s) =>
        new(s.Where(char.IsAsciiLetterOrDigit).Select(char.ToUpperInvariant).ToArray());

    public static bool IsValid(string s) => Normalize(s).Length >= 8;

    public static string Format(string s)
    {
        string n = Normalize(s);
        var sb = new StringBuilder();
        for (int i = 0; i < n.Length; i++)
        {
            if (i > 0 && i % 4 == 0) sb.Append('-');
            sb.Append(n[i]);
        }
        return sb.ToString();
    }
}
