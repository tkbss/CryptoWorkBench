using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Antlr4.Runtime;
using Antlr4.Runtime.Misc;
using CryptoScript.Model.Ast;

namespace CryptoScript.Model.Planning;

internal sealed record WorkerToken(int Kind, int Start, int Stop, int Line, int Column, string Text);
internal sealed record WorkerRequest(long Id, WorkerToken[] Tokens, bool Map, int Depth, long Work);
internal sealed record WorkerResponse(long Id, AnalysisOutcome Outcome, StatementNode? Node,
    int Start, int End, long Work, int RuleDepth, int Predictions, int ReachSets,
    long AllocatedBytes = 0, long PeakWorkingSet = 0);

/// <summary>Private, bounded pipe protocol. Only detached syntax records cross this boundary.</summary>
public static class RegionalWorkerProtocol
{
    internal const int Version = 2;
    internal static readonly Guid BuildId = typeof(RegionalWorkerProtocol).Module.ModuleVersionId;
    internal static readonly string Build = BuildId.ToString("N");
    internal const int FrameLimit = 4 * 1024 * 1024;
    private static readonly JsonSerializerOptions Options = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        var resolver = new DefaultJsonTypeInfoResolver();
        resolver.Modifiers.Add(info =>
        {
            Type[] types = info.Type == typeof(StatementNode)
                ? [typeof(AssignmentStatementNode),typeof(VariableDeclarationStatementNode),typeof(FunctionCallStatementNode)]
                : info.Type == typeof(ExpressionNode) ? [typeof(FunctionCallExpressionNode),typeof(LiteralInitializerNode)]
                : info.Type == typeof(FunctionCallArgumentNode) ? [typeof(SecureOptionArgumentNode),typeof(HeaderAttributeArgumentNode),
                    typeof(MechanismArgumentNode),typeof(VariableArgumentNode),typeof(LiteralArgumentNode),typeof(ParameterArgumentNode),
                    typeof(InfoArgumentNode),typeof(NestedCallArgumentNode),typeof(EmptyArgumentNode)] : [];
            if (types.Length == 0) return;
            info.PolymorphismOptions = new();
            foreach (var type in types) info.PolymorphismOptions.DerivedTypes.Add(new JsonDerivedType(type,type.Name));
        });
        return new() { TypeInfoResolver = resolver, MaxDepth = 96, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            Converters = { new ExactStringConverter(), new FrozenList<FunctionCallArgumentNode>(),
                new FrozenList<ParameterInitializerNode>(), new FrozenList<HeaderAttributeArgumentNode>() } };
    }

    [ThreadStatic] private static CancellationToken decoding;

    private sealed class FrozenList<T> : JsonConverter<IReadOnlyList<T>>
    {
        public override IReadOnlyList<T> Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.StartArray) throw new JsonException();
            var result = new List<T>();
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                decoding.ThrowIfCancellationRequested();
                result.Add(JsonSerializer.Deserialize<T>(ref reader, options) ?? throw new JsonException());
            }
            if (reader.TokenType != JsonTokenType.EndArray) throw new JsonException();
            return result.AsReadOnly();
        }
        public override void Write(Utf8JsonWriter writer, IReadOnlyList<T> value, JsonSerializerOptions options)
        {
            writer.WriteStartArray();
            foreach (var item in value) JsonSerializer.Serialize(writer, item, options);
            writer.WriteEndArray();
        }
    }

    // JSON scalar encoders can replace unpaired UTF-16 surrogates. Literal and raw text must round-trip exactly.
    private sealed class ExactStringConverter : JsonConverter<string>
    {
        public override string Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            decoding.ThrowIfCancellationRequested();
            var bytes = reader.GetBytesFromBase64();
            if (bytes.Length % 2 != 0) throw new JsonException();
            return new string(MemoryMarshal.Cast<byte,char>(bytes));
        }
        public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) =>
            writer.WriteBase64StringValue(MemoryMarshal.AsBytes(value.AsSpan()));
    }

    internal static int Write<T>(Stream destination, T value)
    {
        if (value is WorkerRequest request) return WorkerRequestWire.Write(destination, request);
        using var frame = new LimitedBuffer();
        JsonSerializer.Serialize(frame, value, Options);
        var data = frame.GetBuffer().AsSpan(0, checked((int)frame.Length));
        Span<byte> prefix = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(prefix,data.Length);
        destination.Write(prefix);
        destination.Write(data);
        destination.Flush();
        return prefix.Length + data.Length;
    }

    private sealed class LimitedBuffer : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
            Check(count);
            base.Write(buffer, offset, count);
        }
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Check(buffer.Length);
            base.Write(buffer);
        }
        private void Check(int count)
        {
            if (count > FrameLimit - Position)
                throw new AnalysisRefusal(AnalysisOutcome.ResourceLimit,"worker frame bytes",0);
            int required = checked((int)Position + count);
            if (required > Capacity)
                Capacity = Math.Min(FrameLimit, Math.Max(required, Math.Max(256, Capacity * 2)));
        }
    }

    internal static T Read<T>(Stream source) => Read<T>(source, out _);

    internal static T Read<T>(Stream source, out int bytes, WorkerRequest? expected = null, CancellationToken token = default)
    {
        Span<byte> prefix = stackalloc byte[4];
        source.ReadExactly(prefix);
        int size = BinaryPrimitives.ReadInt32LittleEndian(prefix);
        if (size is <= 0 or > FrameLimit) throw new InvalidDataException("Invalid analysis frame size.");
        if (expected != null)
        {
            var tokens = expected.Tokens;
            long units = (long)tokens[^1].Stop - tokens[0].Start + 1;
            long bound = 1024L + 256L * tokens.Length + 8L * units * expected.Depth;
            if (size > bound) throw new InvalidDataException("Response exceeds original region envelope.");
        }
        bytes = size + prefix.Length;
        token.ThrowIfCancellationRequested();
        var buffer = new byte[size];
        source.ReadExactly(buffer);
        token.ThrowIfCancellationRequested();
        if (typeof(T) == typeof(WorkerRequest)) return (T)(object)WorkerRequestWire.Read(buffer);
        if (expected != null) CheckReplyShape(buffer, expected, token);
        var previous = decoding;
        decoding = token;
        try
        {
            var value = JsonSerializer.Deserialize<T>(buffer, Options) ?? throw new InvalidDataException();
            token.ThrowIfCancellationRequested();
            return value;
        }
        finally { decoding = previous; }
    }

    private static void CheckReplyShape(ReadOnlySpan<byte> bytes, WorkerRequest request, CancellationToken token)
    {
        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = 96 });
        long items = 0, maximum = 128L + 96L * request.Tokens.Length;
        long transient = bytes.Length;
        // Includes the encoded frame, collection slots, detached records and decoded UTF-16 strings.
        const long decodeAllowance = 2L * FrameLimit;
        int containers = 0;
        long maxContainers = 16L + 12L * request.Tokens.Length;
        int maxScalar = Math.Min(FrameLimit, checked(256 + (int)Math.Min(FrameLimit,
            3L * (1L + request.Tokens[^1].Stop - request.Tokens[0].Start))));
        Span<int> arraySizes = stackalloc int[98];
        arraySizes.Fill(-1);
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            transient += reader.TokenType switch
            {
                JsonTokenType.StartArray or JsonTokenType.StartObject => 192L,
                JsonTokenType.String => 64L + 2L * reader.ValueSpan.Length,
                _ => 16L
            };
            if (transient > decodeAllowance)
                throw new AnalysisRefusal(AnalysisOutcome.ResourceLimit, "response decode", request.Tokens[0].Start,
                    "estimated transient bytes", transient, decodeAllowance);
            int depth = reader.CurrentDepth;
            if (depth > 0 && arraySizes[depth - 1] >= 0 &&
                reader.TokenType is not (JsonTokenType.EndObject or JsonTokenType.EndArray) &&
                ++arraySizes[depth - 1] > request.Tokens.Length) throw new InvalidDataException();
            arraySizes[depth] = reader.TokenType == JsonTokenType.StartArray ? 0 : -1;
            if (++items > maximum || reader.ValueSpan.Length > maxScalar) throw new InvalidDataException();
            if (reader.TokenType is JsonTokenType.StartArray or JsonTokenType.StartObject && ++containers > maxContainers)
                throw new InvalidDataException();
        }
    }

    public static int Serve(Stream requests, Stream responses)
    {
        // Start without Avalonia, MCP activation, a store handle or interpreter registration.
        if (requests.ReadByte() != 1 || !WorkerResources.ConstrainChild()) return 21;
        try
        {
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            while (true)
            {
                long allocated = GC.GetAllocatedBytesForCurrentThread();
                var request = Read<WorkerRequest>(requests);
                if (request.Depth < 1 || request.Depth > request.Tokens.Length || request.Work is < 1 or > 2_000_000 ||
                    request.Tokens.Length is < 1 or > AnalysisBudget.MaxTokens || request.Depth > AnalysisBudget.WorkerDepth) return 22;
                var tokens = new List<IToken>(request.Tokens.Length);
                int previous = -1;
                foreach (var t in request.Tokens)
                {
                    if (t.Kind <= 0 || t.Start <= previous || t.Stop < t.Start ||
                        t.Text.Length != (long)t.Stop-t.Start+1 || t.Line < 1 || t.Column < 0) return 22;
                    previous = t.Stop;
                    tokens.Add(new CommonToken(t.Kind,t.Text) {StartIndex=t.Start,StopIndex=t.Stop,Line=t.Line,Column=t.Column});
                }
                var input = new AnalysisInput("",request.Work,CancellationToken.None);
                AnalysisOutcome outcome = AnalysisOutcome.Certified;
                StatementNode? node=null;
                try { node=RegionalParser.ParseRegion(tokens,input,request.Depth,request.Map); }
                catch (AnalysisRefusal failure) { outcome=failure.Issue(0).Outcome; }
                catch (Exception error) when (error is RecognitionException or ParseCanceledException) { outcome=AnalysisOutcome.SyntaxError; }
                process.Refresh();
                Write(responses, WorkerFrame.Pack(new WorkerResponse(request.Id,outcome,node,tokens[0].StartIndex,tokens[^1].StopIndex+1,
                    input.Work,input.MaxRuleDepth,input.Predictions,input.ReachSets,GC.GetAllocatedBytesForCurrentThread()-allocated,process.PeakWorkingSet64), request));
            }
        }
        catch (EndOfStreamException) { return 0; }
        catch (OutOfMemoryException) { return 23; }
        catch (AnalysisRefusal) { return 23; }
        catch (Exception) { return 24; }
    }
}
