using CryptoScript.Model.Ast;

namespace CryptoScript.Model.Planning;

// Each instance belongs to one immutable revision and parser/profile build.
// The reader still proves both original fences before it consults a cached interval.
internal sealed class RegionalProofCache
{
    private readonly Dictionary<SourceSpan, StatementNode?> entries = new();
    private readonly object sync = new();
    private long retained;

    private readonly Dictionary<(SourceSpan Span, bool Map, int Priority), TaskCompletionSource> pending = new();

    internal StatementNode? Resolve(SourceSpan span, bool map, long bytes, int priority,
        CancellationToken cancellation, Func<StatementNode?> parse)
    {
        var key = (span, map, priority);
        while (true)
        {
            Task? wait = null;
            TaskCompletionSource? owned = null;
            lock (sync)
            {
                if (TryGet(span, map, out var existing)) return existing;
                foreach (var (other, signal) in pending)
                    if (other.Span == span && (other.Map || !map) && other.Priority <= priority)
                    {
                        wait = signal.Task;
                        break;
                    }
                if (wait == null)
                {
                    owned = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    pending.Add(key, owned);
                }
            }
            if (wait != null)
            {
                wait.Wait(cancellation);
                continue;
            }
            try
            {
                var node = parse();
                Remember(span, node, bytes);
                return node;
            }
            finally
            {
                lock (sync) pending.Remove(key);
                owned!.SetResult();
            }
        }
    }

    private bool TryGet(SourceSpan span, bool map, out StatementNode? node)
    {
        lock (sync) return entries.TryGetValue(span, out node) && (!map || node != null);
    }

    private void Remember(SourceSpan span, StatementNode? node, long bytes)
    {
        lock (sync)
        {
            if (bytes > RegionalWorkerProtocol.FrameLimit || entries.TryGetValue(span, out var previous) && previous != null) return;
            if (entries.ContainsKey(span)) retained -= 128; // Replace a fence-only proof.
            if (entries.Count >= 512 || retained + bytes > RegionalWorkerProtocol.FrameLimit)
            {
                entries.Clear();
                retained = 0;
            }
            entries[span] = node;
            retained += bytes;
        }
    }
}
