using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace TYPouch.Core.Lan.ThirdParty;

// Business XML is separate from ENet acknowledgements and encrypted envelope framing.
public sealed class NwtXmlPacket
{
    public const int MaximumXmlBytes = NwtEncryptedEnvelope.MaximumEnvelopeBytes - 8;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly IReadOnlyDictionary<uint, string> Roots = new Dictionary<uint, string>
    {
        [0x3e8] = "X_HANDSHARK",
        [0x3e9] = "X_CHANGE_STATUS",
        [0x3eb] = "X_CHANGE_INFO",
        [0x3ec] = "X_SEND_MSG",
        [0x3ed] = "X_SEND_MSG_ACK",
        [0x3ee] = "X_SEND_RECEIPT",
        [0x3f0] = "X_SEND_WRITTING",
        [0x3f1] = "X_SEND_FILE",
        [0x3f2] = "X_OPERATE_SEND_FILE",
        [0x3f3] = "X_OPERATE_RECV_FILE",
        [0x3f4] = "X_PROGRESS_RECV_FILE",
        [0x3f8] = "X_HEARTBEAT",
        [0x3fa] = "X_READY"
    };
    private readonly XElement _root;
    public uint Operation { get; }
    public string RootName => _root.Name.LocalName;

    private NwtXmlPacket(uint operation, XElement root)
    {
        Operation = operation;
        _root = root;
    }

    public static NwtXmlPacket Parse(uint operation, byte[] payload)
    {
        if (payload is null || payload.Length is < 1 or > MaximumXmlBytes || !Roots.TryGetValue(operation, out var name))
            throw new InvalidDataException("Invalid NWT XML payload length or operation.");
        try
        {
            var text = NormalizeXmlEntities(Utf8.GetString(payload));
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MaximumXmlBytes,
                IgnoreComments = true
            };
            using var input = new StringReader(text);
            using var reader = XmlReader.Create(input, settings);
            // Bound depth before constructing the XML tree.
            var elements = 0;
            while (reader.Read())
            {
                if (reader.Depth > 16 || reader.NodeType == XmlNodeType.ProcessingInstruction ||
                    (reader.NodeType == XmlNodeType.Element && (++elements > 4096 || reader.AttributeCount > 16)))
                    throw new InvalidDataException("NWT XML structure exceeds its limits.");
            }
            using var documentInput = new StringReader(text);
            using var documentReader = XmlReader.Create(documentInput, settings);
            var root = XDocument.Load(documentReader, LoadOptions.PreserveWhitespace).Root;
            if (root is null || root.Name != name || (string?)root.Attribute("docver") != "1")
                throw new InvalidDataException("NWT XML root, operation or document version mismatch.");
            foreach (var element in root.DescendantsAndSelf())
            {
                if (element.Name.NamespaceName.Length != 0 ||
                    element.Attributes().Any(attribute => attribute.IsNamespaceDeclaration || attribute.Name.NamespaceName.Length != 0) ||
                    element.Elements().GroupBy(child => child.Name).Any(group => group.Count() > 1))
                    throw new InvalidDataException("Ambiguous NWT XML names or duplicate fields.");
            }
            return new(operation, root);
        }
        catch (Exception ex) when (ex is XmlException or DecoderFallbackException)
        {
            throw new InvalidDataException("Malformed NWT XML payload.", ex);
        }
    }

    public static NwtXmlPacket FromElement(uint operation, XElement root)
    {
        if (root is null) throw new InvalidDataException("Missing NWT XML root.");
        try { return Parse(operation, Utf8.GetBytes(root.ToString(SaveOptions.DisableFormatting))); }
        catch (EncoderFallbackException ex) { throw new InvalidDataException("Invalid NWT XML text.", ex); }
    }

    public byte[] Encode()
    {
        var payload = Utf8.GetBytes(_root.ToString(SaveOptions.DisableFormatting));
        if (payload.Length > MaximumXmlBytes)
            throw new InvalidDataException("Encoded NWT XML exceeds its size limit.");
        return payload;
    }

    public string GetText(params string[] path)
    {
        if (path is null || path.Length == 0 || path.Any(string.IsNullOrEmpty))
            throw new InvalidDataException("Missing NWT XML field path.");
        var element = _root;
        foreach (var name in path)
        {
            // Field paths never interpret namespaces, XPath or user-supplied markup.
            element = element.Elements().SingleOrDefault(child => child.Name.LocalName == name) ??
                throw new InvalidDataException("Missing NWT XML field.");
        }
        if (element.HasElements) throw new InvalidDataException("Expected a scalar NWT XML field.");
        return element.Value;
    }

    public ulong GetUInt64(params string[] path)
    {
        if (!ulong.TryParse(GetText(path), NumberStyles.None, CultureInfo.InvariantCulture, out var value))
            throw new InvalidDataException("Invalid unsigned NWT XML field.");
        return value;
    }

    public ushort GetNetworkPort(params string[] path)
    {
        var value = GetUInt64(path);
        if (value > ushort.MaxValue) throw new InvalidDataException("Invalid NWT network-order port.");
        return BinaryPrimitives.ReverseEndianness((ushort)value);
    }

    public string ReadPlainText()
    {
        if (Operation != 0x3ec) throw new InvalidDataException("NWT packet is not a message.");
        try
        {
            var json = NormalizeJsonWhitespace(GetText("MSG"));
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 });
            ValidateJsonNames(document.RootElement);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("app", out var app) || app.ValueKind != JsonValueKind.String || app.GetString() != "shiyeline" ||
                !root.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String || type.GetString() != "0" ||
                !root.TryGetProperty("dt", out var parts) || parts.ValueKind != JsonValueKind.Array)
                throw new NotSupportedException("Unsupported NWT message format.");
            var result = new StringBuilder();
            foreach (var part in parts.EnumerateArray())
            {
                if (part.ValueKind != JsonValueKind.Object || part.EnumerateObject().Count() != 1 ||
                    !part.TryGetProperty("txt", out var text) || text.ValueKind != JsonValueKind.Object ||
                    !text.TryGetProperty("t", out var kind) || kind.ValueKind != JsonValueKind.String || kind.GetString() != "normal" ||
                    !text.TryGetProperty("v", out var content) || content.ValueKind != JsonValueKind.String)
                    throw new NotSupportedException("Unsupported rich NWT message content.");
                result.Append(content.GetString());
            }
            return result.ToString();
        }
        catch (JsonException ex) { throw new InvalidDataException("Malformed NWT message JSON.", ex); }
    }

    private static void ValidateJsonNames(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new InvalidDataException("Duplicate NWT JSON property.");
                ValidateJsonNames(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray()) ValidateJsonNames(item);
    }

    private static string NormalizeJsonWhitespace(string json)
    {
        var chars = json.ToCharArray();
        var quoted = false;
        var escaped = false;
        for (var i = 0; i < chars.Length; i++)
        {
            var character = chars[i];
            if (quoted)
            {
                if (escaped) escaped = false;
                else if (character == '\\') escaped = true;
                else if (character == '"') quoted = false;
            }
            else if (character == '"') quoted = true;
            else if (character == '\u00a0') chars[i] = ' ';
        }
        return new(chars);
    }

    private static string NormalizeXmlEntities(string text)
    {
        var output = new StringBuilder(text.Length);
        for (var cursor = 0; cursor < text.Length;)
        {
            // CDATA and comments contain literal text, not XML entity references.
            var remaining = text.AsSpan(cursor);
            var terminator = remaining.StartsWith("<![CDATA[") ? "]]>" : remaining.StartsWith("<!--") ? "-->" : null;
            if (terminator is not null)
            {
                var end = text.IndexOf(terminator, cursor, StringComparison.Ordinal);
                if (end < 0) throw new InvalidDataException("Unterminated NWT XML literal.");
                var length = end + terminator.Length - cursor;
                output.Append(text, cursor, length);
                cursor += length;
            }
            else if (remaining.StartsWith("&nbsp;"))
            {
                output.Append("&#160;");
                cursor += 6;
            }
            else output.Append(text[cursor++]);
        }
        return output.ToString();
    }
}
