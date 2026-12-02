using System.Text.Json;
using System.Text.Json.Serialization;
using CryptoScript.Model;
using CryptoScript.SecretSharing;
using CryptoScript.Variables;
using static CryptoScript.Serialization.Books.BookStorageLimits;

namespace CryptoScript.Serialization.Books;

internal static class BookGraphCodec
{
    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new BookStringConverter() }
    };

    private const int ShareChunk = 48 * 1024;
    private sealed record Node<T>(int ObjectId, string? Binding, string Identifier,
        string Representation, string? Declared, string? TypeId, string Format, T Payload);
    private sealed record StringData(string Value, string Gmac, SourceDto Source);
    private sealed record BoolData(bool Value, SourceDto Source);
    private sealed record KeyData(KeyMetadataDto Metadata, KeyPayloadDto Value);
    private sealed record ParamData(string Mechanism, string? OriginalExplicitPadding, ParameterPayloadDto Value);
    private sealed record SecretData(SecretDescriptorDto Descriptor, SecretKeyMetadataDto? Original,
        string ShareFormat, int[] Coordinates, SourceDto Source);

    private static T Read<T>(JsonElement element) =>
        element.Deserialize<T>(Json) ?? throw new InvalidDataException("Missing graph record.");

    // Reject oversized live metadata before cloning collections, computing KCVs or
    // passing long input to a JSON encoder. The fixed writer enforces the encoded size.
    private static void PreflightMetadata(VariableDeclaration value, int maximum)
    {
        long units = 0;
        void Field(string? text)
        {
            units += 1L + (text?.Length ?? 0);
            Check(units <= maximum, "Graph metadata exceeds record budget.");
        }
        Field(value.Id);
        Field(value.Text);
        Field(value.Type?.Text);
        Field(value.Type?.Id);
        Field(value.ValueFormat);
        Field(value.Value);
        switch (value)
        {
            case StringVariableDeclaration scalar:
                Field(scalar.GMAC);
                break;
            case ParameterVariableDeclaration parameter:
                Field(parameter.Mechanism);
                Field(parameter.OriginalExplicitPadding);
                foreach (var pair in parameter.SnapshotPairs()) { Field(pair.Key); Field(pair.Value); }
                foreach (string name in parameter.ExplicitParameterNames) Field(name);
                break;
            case KeyVariableDeclaration key:
                Field(key.DerivationMechanism);
                Field(key.KeySize);
                foreach (var attribute in key.SnapshotAttributes()) { Field(attribute.Id); Field(attribute.Data); }
                break;
            case SecretVariableDeclaration secret when secret.SecretSet.OriginalKeyMetadata is { } original:
                Field(original.DerivationMechanism);
                foreach (var attribute in original.Attributes) { Field(attribute.Id); Field(attribute.Data); }
                break;
        }
    }

    internal static void Write(Stream output, VariableDictionary store, BookStorageLimits limits,
        BookReservation reservation, CancellationToken token)
    {
        var roots = store.CaptureRoots(limits.Objects);
        var ids = new Dictionary<VariableDeclaration, int>(ReferenceEqualityComparer.Instance);
        void Add(VariableDeclaration value)
        {
            if (ids.ContainsKey(value)) return;
            Check(ids.Count < limits.Objects, "Graph object limit exceeded.");
            reservation.Charge(256);
            ids.Add(value, ids.Count + 1);
        }
        foreach (var root in roots) Add(root);
        foreach (var p in roots.OfType<ParameterVariableDeclaration>())
            if (p.HeaderReference != null) Add(p.HeaderReference);

        using var buffer = new BookRecordBuffer(output, limits.RecordBytes);
        using var writer = new Utf8JsonWriter(buffer);
        void FlushRecord()
        {
            writer.Flush();
            buffer.EndRecord();
            writer.Reset(buffer);
        }
        output.WriteByte((byte)'[');
        foreach (var (value, id) in ids)
        {
            token.ThrowIfCancellationRequested();
            PreflightMetadata(value, limits.RecordBytes);
            var source = SourceDto.Capture(value);
            var type = value.Type;
            Check(type == null || type.GetType() == CryptoType.Parse(type.Name).GetType(), "Unknown declared type.");
            void Emit<T>(string kind, T payload)
            {
                var node = new Node<T>(id, id <= roots.Length ? value.Id : null, value.Id,
                    kind, type?.Name, type?.Id, value.ValueFormat, payload);
                JsonSerializer.Serialize(writer, node, Json);
                FlushRecord();
            }
            switch (value)
            {
                case StringVariableDeclaration s when s.GetType() == typeof(StringVariableDeclaration):
                    Emit("string", new StringData(s.Value, s.GMAC, source));
                    break;
                case PathVariableDeclaration p when p.GetType() == typeof(PathVariableDeclaration):
                    Emit("path", new ScalarPayloadDto(p.Value, source));
                    break;
                case ValVariableDeclaration b:
                    Emit("boolean", new BoolData(b.Value == "true", source));
                    break;
                case KeyVariableDeclaration k when k.GetType() == typeof(KeyVariableDeclaration):
                    var (meta, payload) = KeySnapshotCodec.Encode(k);
                    Emit("key", new KeyData(meta, payload));
                    break;
                case ParameterVariableDeclaration p when p.GetType() == typeof(ParameterVariableDeclaration):
                    Emit("parameters", new ParamData(p.Mechanism, p.OriginalExplicitPadding,
                        ParameterSnapshotCodec.Encode(p, p.HeaderReference == null ? null :
                            ids[p.HeaderReference].ToString(System.Globalization.CultureInfo.InvariantCulture))));
                    break;
                case BlockHeaderVariableDeclaration h when h.GetType() == typeof(BlockHeaderVariableDeclaration):
                    Emit("header", HeaderSnapshotCodec.Encode(h));
                    break;
                case SecretVariableDeclaration s:
                    var set = s.SecretSet;
                    var d = set.Descriptor;
                    var m = set.OriginalKeyMetadata;
                    Emit("secret", new SecretData(new(d.Mechanism, d.Parts, d.MinParts, d.KeySizeBits, d.Profile),
                        m == null ? null : new(KeySnapshotCodec.WriteType(m.KeyType), KeySnapshotCodec.WriteUsage(m.Usage),
                            m.DerivationMechanism, m.Attributes.Select(a => new AttributeDto(a.Id, a.Length, a.Data)).ToList()),
                        set.PreferredShareFormat, set.Shares.Select(x => x.X).ToArray(), source));
                    foreach (var share in set.Shares)
                        for (int offset = 0; offset < share.Bytes.Length;)
                        {
                            token.ThrowIfCancellationRequested();
                            int length = Math.Min(ShareChunk, share.Bytes.Length - offset);
                            writer.WriteBase64StringValue(share.Bytes.Slice(offset, length));
                            FlushRecord();
                            offset += length;
                        }
                    break;
                default: throw new InvalidDataException("Unsupported graph representation.");
            }
        }
        output.WriteByte((byte)']');
    }

    internal static List<VariableDeclaration> Read(Stream input, BookStorageLimits limits,
        BookReservation reservation, CancellationToken token)
    {
        using var records = new GraphRecordReader(input, limits, token);
        var objects = new Dictionary<int, VariableDeclaration?>();
        var pending = new List<Node<ParamData>>();
        var roots = new Dictionary<string, int>(StringComparer.Ordinal);
        var dependencies = new HashSet<int>();
        var references = new HashSet<int>();
        while (true)
        {
            using var record = records.Next();
            if (record == null) break;
            Check(objects.Count < limits.Objects, "Graph object limit exceeded.");
            reservation.Charge(checked(1024L + 16L * records.LastLength));
            var n = Read<Node<JsonElement>>(record.RootElement);
            Check(n.ObjectId > 0 && objects.TryAdd(n.ObjectId, null), "Invalid graph object ID.");
            Check(n.Identifier.Length == 0 && n.Binding == null ||
                VariableSnapshotJsonSerializer.ValidIdentifier(n.Identifier), "Invalid binding identifier.");
            Check(n.Binding == null && n.Representation == "header" || n.Binding == n.Identifier,
                "Invalid root binding or private dependency.");
            Check(VariableSnapshotJsonSerializer.KnownFormat(n.Format), "Unknown value format.");
            bool validType = n.Representation switch
            {
                "string" => n.Declared is null or "VAR" or "PARAM",
                "path" => n.Declared is null or "VAR" or "PARAM" or "PATH",
                "boolean" => n.Declared == "VAL",
                "key" => n.Declared is null or "KEY",
                "parameters" => n.Declared is null or "PARAM",
                "header" => n.Declared is null or "TR31H",
                "secret" => n.Declared is null or "SECRET",
                _ => false
            };
            Check(validType && (n.TypeId == null) == (n.Declared == null), "Invalid declared type.");
            if (n.Binding == null) dependencies.Add(n.ObjectId);
            else Check(roots.TryAdd(n.Binding, n.ObjectId), "Duplicate root binding.");
            VariableDeclaration value;
            SourceDto source;
            switch (n.Representation)
            {
                case "string":
                    var s = Read<StringData>(n.Payload);
                    source = s.Source;
                    value = new StringVariableDeclaration { Value = s.Value, GMAC = s.Gmac };
                    break;
                case "path":
                    var path = Read<ScalarPayloadDto>(n.Payload);
                    source = path.Source;
                    value = new PathVariableDeclaration { Value = path.Content };
                    break;
                case "boolean":
                    var b = Read<BoolData>(n.Payload);
                    source = b.Source;
                    value = new ValVariableDeclaration(b.Value, n.TypeId, source.TypeText);
                    break;
                case "key":
                    var k = Read<KeyData>(n.Payload);
                    source = k.Value.Source;
                    Check(k.Metadata.Type == "KEY" && k.Metadata.Format == n.Format &&
                        k.Metadata.PayloadKind == "structured" && k.Metadata.RuntimeTypeId == n.TypeId, "Invalid KEY metadata.");
                    value = KeySnapshotCodec.Decode(k.Metadata, k.Value);
                    break;
                case "parameters":
                    var p = Read<ParamData>(n.Payload);
                    pending.Add(new(n.ObjectId, n.Binding, n.Identifier, n.Representation, n.Declared, n.TypeId, n.Format, p));
                    continue;
                case "header":
                    var h = Read<HeaderPayloadDto>(n.Payload);
                    source = h.Source;
                    value = HeaderSnapshotCodec.Decode(h);
                    break;
                default:
                    var secret = Read<SecretData>(n.Payload);
                    source = secret.Source;
                    value = DecodeSecret(secret, records, reservation);
                    break;
            }
            objects[n.ObjectId] = RestoreState(n, source, value);
        }
        foreach (var n in pending)
        {
            token.ThrowIfCancellationRequested();
            var p = n.Payload;
            BlockHeaderVariableDeclaration? header = null;
            if (p.Value.HeaderReference is { } edge)
            {
                Check(int.TryParse(edge, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var target) &&
                    edge == target.ToString(System.Globalization.CultureInfo.InvariantCulture) &&
                    objects.GetValueOrDefault(target) is BlockHeaderVariableDeclaration, "Invalid header edge.");
                header = (BlockHeaderVariableDeclaration)objects[target]!;
                references.Add(target);
            }
            var parameters = ParameterSnapshotCodec.Decode(new("PARAM", n.Format, "structured", n.TypeId, p.Mechanism),
                p.Value, header);
            parameters.OriginalExplicitPadding = p.OriginalExplicitPadding;
            objects[n.ObjectId] = RestoreState(n, p.Value.Source, parameters);
        }
        Check(dependencies.IsSubsetOf(references), "Unreachable header.");
        return roots.Values.Order().Select(id => objects[id]!).ToList();
    }

    private static VariableDeclaration RestoreState<T>(Node<T> n, SourceDto source, VariableDeclaration value)
    {
        Check((source.TypeText == null) == (n.Declared == null), "Invalid type provenance.");
        if (value is not ValVariableDeclaration)
        {
            value.Type = n.Declared == null ? null : CryptoType.Parse(n.Declared);
            if (value.Type != null) { value.Type.Id = n.TypeId!; value.Type.Text = source.TypeText!; }
        }
        value.Id = n.Identifier;
        value.Text = source.Text;
        value.ValueFormat = n.Format;
        return value;
    }

    private static SecretVariableDeclaration DecodeSecret(SecretData data, GraphRecordReader records,
        BookReservation reservation)
    {
        var d = data.Descriptor;
        var descriptor = new SecretDescriptor(d.Mechanism, d.Parts, d.MinParts, d.KeySizeBits, d.Profile);
        Check(d.Profile == descriptor.Profile && data.Coordinates.Length <= d.Parts, "Invalid SECRET descriptor.");
        int length = descriptor.KeySizeBits / 8;
        long minimumEncoded = checked(4L * ((length + 2L) / 3) * data.Coordinates.Length);
        Check(minimumEncoded <= records.Remaining && data.Coordinates.All(x => x is >= 1 and <= 255) &&
            data.Coordinates.Distinct().Count() == data.Coordinates.Length, "Invalid SECRET share extent or coordinates.");
        var shares = new List<SecretShare>();
        var m = data.Original;
        var metadata = m == null ? null : new SecretKeyMetadata(KeySnapshotCodec.ReadType(m.KeyType),
            KeySnapshotCodec.ReadUsage(m.Usage), m.DerivationMechanism,
            m.Attributes.Select(a => new SecretKeyAttribute(a.Id, a.Length, a.Data)));
        foreach (int x in data.Coordinates)
        {
            reservation.Charge(checked(128L + length));
            byte[] bytes = new byte[length];
            for (int offset = 0; offset < length;)
            {
                int expected = Math.Min(ShareChunk, length - offset);
                records.ReadShareChunk(bytes.AsSpan(offset, expected));
                offset += expected;
            }
            shares.Add(SecretShare.FromOwnedBytes(x, bytes));
        }
        return new(new SecretSet(descriptor, shares, data.ShareFormat, metadata));
    }
}
