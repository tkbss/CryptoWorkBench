using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace CryptoScript.Model.Planning;

// Fixed descriptor sizes make the length/count checks possible before allocating token strings.
internal static class WorkerRequestWire
{
    private const int Header = 16 + 4 + 8 + 4 + 4 + 8 + 4;
    internal static void CheckTokenExtents(IList<Antlr4.Runtime.IToken> tokens, CancellationToken cancellation)
    {
        long size = Header + 24L * tokens.Count;
        foreach (var token in tokens)
        {
            cancellation.ThrowIfCancellationRequested();
            size += 2L * (token.StopIndex - (long)token.StartIndex + 1);
        }
        CheckSize(size, tokens[0].StartIndex);
    }

    private static void CheckSize(long size, int start)
    {
        if (size > RegionalWorkerProtocol.FrameLimit)
            throw new AnalysisRefusal(AnalysisOutcome.ResourceLimit, "request frame", start,
                "encoded bytes", size, RegionalWorkerProtocol.FrameLimit);
    }

    internal static int Write(Stream output, WorkerRequest request)
    {
        long size = Header + request.Tokens.Sum(t => 24L + 2L * t.Text.Length);
        CheckSize(size, request.Tokens[0].Start);
        byte[] bytes = new byte[(int)size + 4];
        int at = 0;
        void Int(int n) { BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(at), n); at += 4; }
        void Long(long n) { BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(at), n); at += 8; }
        Int((int)size);
        RegionalWorkerProtocol.BuildId.TryWriteBytes(bytes.AsSpan(at)); at += 16;
        Int(RegionalWorkerProtocol.Version);
        Long(request.Id); Int(request.Map ? 1 : 0); Int(request.Depth); Long(request.Work); Int(request.Tokens.Length);
        foreach (var t in request.Tokens)
        {
            Int(t.Kind); Int(t.Start); Int(t.Stop); Int(t.Line); Int(t.Column); Int(t.Text.Length);
            MemoryMarshal.AsBytes(t.Text.AsSpan()).CopyTo(bytes.AsSpan(at));
            at += 2 * t.Text.Length;
        }
        output.Write(bytes);
        output.Flush();
        return bytes.Length;
    }
    internal static WorkerRequest Read(byte[] bytes)
    {
        int at = 0;
        int Int() { int n = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(at)); at += 4; return n; }
        long Long() { long n = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(at)); at += 8; return n; }
        if (bytes.Length < Header || new Guid(bytes.AsSpan(0,16)) != RegionalWorkerProtocol.BuildId) throw new InvalidDataException();
        at = 16;
        if (Int() != RegionalWorkerProtocol.Version) throw new InvalidDataException();
        long id = Long(); int map = Int(), depth = Int(); long work = Long(); int count = Int();
        if (map is not (0 or 1) || count < 1 || count > (bytes.Length - at) / 24 || count > AnalysisBudget.MaxTokens)
            throw new InvalidDataException();
        var tokens = new WorkerToken[count];
        for (int i = 0; i < count; i++)
        {
            if (bytes.Length - at < 24) throw new InvalidDataException();
            int kind = Int(), start = Int(), stop = Int(), line = Int(), column = Int(), length = Int();
            if (length < 1 || length != (long)stop-start+1 || length > (bytes.Length-at)/2) throw new InvalidDataException();
            string value = new(MemoryMarshal.Cast<byte,char>(bytes.AsSpan(at, 2*length)));
            at += 2*length;
            tokens[i] = new(kind,start,stop,line,column,value);
        }
        if (at != bytes.Length) throw new InvalidDataException();
        return new(id,tokens,map != 0,depth,work);
    }
}
