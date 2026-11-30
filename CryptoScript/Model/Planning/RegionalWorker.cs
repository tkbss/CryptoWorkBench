using System.Diagnostics;
using Antlr4.Runtime;
using CryptoScript.Model.Ast;

namespace CryptoScript.Model.Planning;

// One disposable, resource-limited process per analysis pass, started at its first strict regional parse.
// No part of an unrelated tail is copied into its input frame.
internal sealed class RegionalWorker(string executable, CancellationToken cancellation, TimeSpan timeout, Action<Process>? started = null) : IDisposable
{
    private Process? child;
    private IDisposable? resources;
    private CancellationTokenSource? deadline;
    private CancellationTokenRegistration cancel, expire;
    private long sequence;

    internal StatementNode? Parse(IList<IToken> tokens, AnalysisInput meter, int depth, bool map)
    {
        int start = tokens[0].StartIndex;
        try
        {
            cancellation.ThrowIfCancellationRequested();
            WorkerRequestWire.CheckTokenExtents(tokens, cancellation);
            if (child == null) Start();
            var originals = tokens.Select(t=>new WorkerToken(t.Type,t.StartIndex,t.StopIndex,t.Line,t.Column,t.Text)).ToArray();
            if (meter.Remaining == 0) throw new AnalysisRefusal(AnalysisOutcome.ResourceLimit, "regional work", start);
            var request = new WorkerRequest(++sequence,originals,map,depth,meter.Remaining);
            meter.RequestBytes += RegionalWorkerProtocol.Write(child!.StandardInput.BaseStream,request);
            var frame = RegionalWorkerProtocol.Read<WorkerFrame>(child.StandardOutput.BaseStream, out int received, request, deadline!.Token);
            meter.ResponseBytes += received;
            meter.WorkerCpu = child.TotalProcessorTime;
            var reply = frame.Unpack(request, deadline!.Token);
            cancellation.ThrowIfCancellationRequested();
            deadline.Token.ThrowIfCancellationRequested();
            meter.WorkerAllocatedBytes = checked(meter.WorkerAllocatedBytes + reply.AllocatedBytes);
            meter.WorkerPeakWorkingSet = Math.Max(meter.WorkerPeakWorkingSet,reply.PeakWorkingSet);
            // Debit the performed work even when the worker exhausted its reservation.
            meter.Charge(Math.Min(reply.Work, request.Work));
            if (reply.Work > request.Work)
                throw new AnalysisRefusal(AnalysisOutcome.ResourceLimit,"worker parser work",start,"work units",reply.Work,request.Work);
            if (reply.Outcome == AnalysisOutcome.ResourceLimit && reply.RuleDepth > 8 + 4 * request.Depth)
                throw new AnalysisRefusal(reply.Outcome,"parser rule depth",start,"nested rules",reply.RuleDepth,8 + 4 * request.Depth);
            meter.MaxRuleDepth = Math.Max(meter.MaxRuleDepth,reply.RuleDepth);
            meter.Predictions += reply.Predictions;
            meter.ReachSets += reply.ReachSets;
            if (reply.Outcome is AnalysisOutcome.SyntaxError or AnalysisOutcome.ResourceLimit)
                throw new AnalysisRefusal(reply.Outcome,"regional worker",start);
            return reply.Node;
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested && deadline?.IsCancellationRequested == true)
        {
            throw new AnalysisRefusal(AnalysisOutcome.ResourceLimit, "worker deadline", start, "milliseconds", (long)timeout.TotalMilliseconds, (long)timeout.TotalMilliseconds);
        }
        catch (Exception error) when (error is not (AnalysisRefusal or OperationCanceledException))
        {
            cancellation.ThrowIfCancellationRequested();
            // Pipe EOF may precede publication of the child's exit code by the OS.
            if (error is EndOfStreamException && child != null) child.WaitForExit(250);
            if (deadline?.IsCancellationRequested == true)
                throw new AnalysisRefusal(AnalysisOutcome.ResourceLimit,"worker deadline",start,
                    "milliseconds",(long)timeout.TotalMilliseconds,(long)timeout.TotalMilliseconds);
            if (child is {HasExited:true,ExitCode:23})
                throw new AnalysisRefusal(AnalysisOutcome.ResourceLimit,"worker resource limit",start);
            throw new AnalysisRefusal(AnalysisOutcome.AnalysisUnavailable,"worker unavailable",start);
        }
    }

    internal static void Validate(WorkerResponse reply, WorkerRequest request, CancellationToken cancellation = default)
    {
        int start = request.Tokens[0].Start;
            if (reply.Id != request.Id || reply.Start != start || reply.End != request.Tokens[^1].Stop+1 ||
                reply.AllocatedBytes < 0 || reply.PeakWorkingSet < 0 || reply.Work < 0 || reply.Work > request.Work + RegionalWorkerProtocol.FrameLimit ||
                reply.RuleDepth < 0 || reply.RuleDepth > 8+4*request.Depth+1 || reply.Predictions < 0 || reply.ReachSets < 0)
                throw new InvalidDataException();
        if (reply.Outcome is AnalysisOutcome.SyntaxError or AnalysisOutcome.ResourceLimit)
        {
            if (reply.Node != null) throw new InvalidDataException();
            return;
        }
        if (reply.Outcome != AnalysisOutcome.Certified || request.Map != (reply.Node != null))
            throw new InvalidDataException();
        if (reply.Node == null) return;
        new SourceBoundNode(request.Tokens, cancellation).Validate(reply.Node);
    }

    private void Start()
    {
        var start = new ProcessStartInfo(executable) { UseShellExecute=false, CreateNoWindow=true,
            RedirectStandardInput=true, RedirectStandardOutput=true };
        start.ArgumentList.Add("--statement-analysis-worker");
        start.Environment["DOTNET_GCHeapHardLimit"]="8000000"; // 128 MiB managed heap
        start.Environment["CWB_ANALYSIS_PARENT_PID"] = Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        start.Environment["DOTNET_EnableDiagnostics"]="0";
        child = Process.Start(start) ?? throw new IOException();
        resources = WorkerResources.Attach(child);
        deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(timeout);
        cancel = cancellation.Register(Kill);
        expire = deadline.Token.Register(Kill);
        child.StandardInput.BaseStream.WriteByte(1);
        child.StandardInput.BaseStream.Flush();
        started?.Invoke(child);
    }

    private void Kill()
    {
        try { if (child is { HasExited:false } running) running.Kill(); }
        catch (InvalidOperationException) { } // Exited concurrently.
    }

    public void Dispose()
    {
        try
        {
            if (child == null) return;
            try { if (!child.HasExited) child.StandardInput.Close(); }
            catch (IOException) { Kill(); }
            if (!child.WaitForExit(250)) Kill();
            if (!child.WaitForExit(2000))
                throw new AnalysisRefusal(AnalysisOutcome.AnalysisUnavailable,"worker drain",0);
        }
        finally
        {
            cancel.Dispose();
            expire.Dispose();
            deadline?.Dispose();
            resources?.Dispose();
            if (child != null)
            {
                try { child.StandardInput.Dispose(); }
                catch (IOException) { } // Broken pipe after forced termination.
                finally { child.StandardOutput.Dispose(); child.Dispose(); }
            }
        }
    }
}
