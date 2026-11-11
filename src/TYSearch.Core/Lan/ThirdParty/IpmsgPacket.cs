using System.Globalization;
using System.Text;

namespace TYSearch.Core.Lan.ThirdParty;

// IP Messenger v1 header and legacy GBK / UTF-8 payloads used by IPMSG clients.
public sealed record IpmsgPacket(string Version, long Number, string User, string Host, uint Command, string Body, string Extra = "")
{
    public const uint Entry = 1, Exit = 2, AnswerEntry = 3, Absence = 4;
    public const uint SendMessage = 0x20, ReceiveMessage = 0x21, ReadMessage = 0x30, AnswerRead = 0x32;
    public const uint GetFile = 0x60, ReleaseFiles = 0x61, GetDirectory = 0x62;
    public const uint SendCheck = 0x100, Secret = 0x200, ReadCheck = 0x100000;
    public const uint FileAttach = 0x200000, Encrypted = 0x400000, Utf8 = 0x800000, Utf8Capable = 0x1000000;
    public const int MaximumDatagramBytes = 60 * 1024;
    private static readonly Encoding Gbk = CreateGbk();
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);
    public uint Mode => Command & 0xff;

    // Official NeiWangTong discovery frames use this IPMSG v1 marker.
    private static bool IsSupportedVersion(string version) =>
        version is "1" or "1@shiyeline" || version.StartsWith("1_", StringComparison.Ordinal);

    private static Encoding CreateGbk()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
    }

    public static IpmsgPacket Parse(byte[] bytes)
    {
        if (bytes.Length is 0 or > MaximumDatagramBytes) throw new InvalidDataException("Invalid IPMSG packet size.");
        var separators = new int[5];
        var cursor = 0;
        for (var i = 0; i < separators.Length; i++)
        {
            separators[i] = Array.IndexOf(bytes, (byte)':', cursor);
            if (separators[i] < cursor) throw new InvalidDataException("Incomplete IPMSG header.");
            cursor = separators[i] + 1;
        }
        string Header(int start, int end) => Encoding.ASCII.GetString(bytes, start, end - start);
        var version = Header(0, separators[0]);
        if (!IsSupportedVersion(version)) throw new InvalidDataException("Unsupported IPMSG version.");
        if (!long.TryParse(Header(separators[0] + 1, separators[1]), NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number < 0 ||
            !uint.TryParse(Header(separators[3] + 1, separators[4]), NumberStyles.None, CultureInfo.InvariantCulture, out var command))
            throw new InvalidDataException("Invalid IPMSG packet number or command.");
        var encoding = (command & Utf8) != 0 ? StrictUtf8 : Gbk;
        try
        {
            var user = encoding.GetString(bytes, separators[1] + 1, separators[2] - separators[1] - 1);
            var host = encoding.GetString(bytes, separators[2] + 1, separators[3] - separators[2] - 1);
            if (user.Length is 0 or > 128 || host.Length is 0 or > 128 || user.Any(char.IsControl) || host.Any(char.IsControl))
                throw new InvalidDataException("Invalid IPMSG sender.");
            var end = Array.IndexOf(bytes, (byte)0, cursor);
            if (end < 0) end = bytes.Length;
            var body = encoding.GetString(bytes, cursor, end - cursor);
            var extraEnd = end + 1 < bytes.Length ? Array.IndexOf(bytes, (byte)0, end + 1) : end;
            if (extraEnd < 0) extraEnd = bytes.Length;
            var extra = end + 1 < bytes.Length ? encoding.GetString(bytes, end + 1, extraEnd - end - 1) : "";
            return new(version, number, user, host, command, body, extra);
        }
        catch (DecoderFallbackException ex) { throw new InvalidDataException("Invalid IPMSG text encoding.", ex); }
    }

    public byte[] Encode()
    {
        if (Number < 0 || !IsSupportedVersion(Version)) throw new InvalidDataException("Invalid IPMSG header.");
        foreach (var name in new[] { User, Host })
            if (name.Length is 0 or > 128 || name.Contains(':') || name.Any(char.IsControl)) throw new InvalidDataException("Invalid IPMSG sender.");
        if (Body.Contains('\0') || Extra.Contains('\0')) throw new InvalidDataException("Embedded IPMSG terminator.");
        var encoding = (Command & Utf8) != 0 ? StrictUtf8 : Gbk;
        try
        {
            var header = FormattableString.Invariant($"{Version}:{Number}:{User}:{Host}:{Command}:");
            var packet = encoding.GetBytes(header + Body + "\0" + Extra + (Extra.Length == 0 ? "" : "\0"));
            if (packet.Length > MaximumDatagramBytes) throw new InvalidDataException("IPMSG packet is too large.");
            return packet;
        }
        catch (EncoderFallbackException ex) { throw new InvalidDataException("Peer encoding cannot represent this text.", ex); }
    }
}
