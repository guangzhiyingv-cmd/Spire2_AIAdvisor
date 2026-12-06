using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Godot;

namespace AlphaDefectAdvisor;

internal sealed class ClockedWorker(string root)
{
    Process? process;
    readonly StringBuilder stderr = new();
    TaskCompletionSource? stderrEnded;
    readonly object gate = new();
    readonly SemaphoreSlim commands = new(1);
    volatile WorkerModel? loaded;
    double firstLoadMs;
    volatile bool closed;
    internal bool ReadyFor(WorkerModel key) => loaded == key;

    public int Threads { get; private set; }
    internal sealed record Cost(double Inference, double Load);
    internal volatile Cost? LastCost;
    internal (int Pid, double CpuMs, long Resident, int Threads)? Sample()
    {
        if (!Monitor.TryEnter(gate)) return null;
        try {
            if (process == null || process.HasExited) return null;
            process.Refresh();
            int threadCount;
            try { threadCount = process.Threads.Count; } catch (NotSupportedException) { threadCount = 0; }
            return (process.Id, process.TotalProcessorTime.TotalMilliseconds, process.WorkingSet64, threadCount);
        } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { return null; }
        finally { Monitor.Exit(gate); }
    }

    public Process Start()
    {
        if (closed) throw new OperationCanceledException();
        string runtime;
        try { runtime = RuntimeFiles.Ready.GetAwaiter().GetResult(); }
        catch (Exception ex) { throw new ModelFailure("runtime", ex, ""); }
        lock (gate) {
            if (closed) throw new OperationCanceledException();
            if (process == null || process.HasExited) {
                loaded = null;
                process?.Dispose();
                var start = new ProcessStartInfo(RuntimeFiles.PythonExecutable(runtime)) {
                    WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8
                };
                start.ArgumentList.Add(OperatingSystem.IsMacOS() ? "-IB" : "-B");
                start.ArgumentList.Add("-u");
                start.Environment["PYTHONIOENCODING"] = "utf-8";
                start.Environment["ADVISOR_SPIRENET_MANIFEST"] = WeightRecovery.Manifest;
                start.StandardErrorEncoding = Encoding.UTF8;
                start.ArgumentList.Add(Path.Combine(root,"worker.py"));
                process = Process.Start(start) ?? throw new IOException("Could not start Python");
                var child = process;
                // Process raises Exited under its own lock. Never acquire gate there:
                // the failure path holds gate while disposing that same process.
                child.Exited += (_,_) => ThreadPool.QueueUserWorkItem(_ => {
                    lock (gate) if (ReferenceEquals(process, child)) loaded = null;
                });
                child.EnableRaisingEvents = true;
                var ended = stderrEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                process.ErrorDataReceived += (_,e) => {
                    if (e.Data == null) { ended.TrySetResult(); return; }
                    if (string.IsNullOrWhiteSpace(e.Data)) return;
                    lock (stderr) {
                        if (!ReferenceEquals(stderrEnded, ended)) return;
                        stderr.AppendLine(e.Data);
                        if (stderr.Length > 8192) stderr.Remove(0, stderr.Length - 8192);
                    }
                    GD.Print("[AlphaDefect policy] " + e.Data);
                };
                process.BeginErrorReadLine();
            }
            return process;
        }
    }
    async Task<JsonDocument> Exchange(Process child, object request)
    {
        await child.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request));
        await child.StandardInput.FlushAsync();
        var answer = await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(90));
        return JsonDocument.Parse(answer ?? throw new EndOfStreamException("Worker exited"));
    }

    async Task EnsureLoaded(Process child, WorkerModel key, int threads)
    {
        if (ReadyFor(key)) return;
        loaded = null;
        string? checkpoint = key.Family == "spirenet" ? await WeightRecovery.Resolve(root,key.Character) : null;
        using var doc = await Exchange(child, new { op="prepare", character=key.Character, family=key.Family, model=key.Path, checkpoint, threads });
        var reply = doc.RootElement;
        if (reply.TryGetProperty("error", out var error)) throw new InvalidDataException(error.GetString());
        if (!reply.GetProperty("ready").GetBoolean() || reply.GetProperty("character").GetString() != key.Character ||
            reply.GetProperty("family").GetString() != key.Family || reply.GetProperty("model").GetString() != key.Path)
            throw new InvalidDataException("Worker acknowledged a different model");
        firstLoadMs = reply.GetProperty("loadMs").GetDouble();
        lock (gate) {
            if (closed || process != child || child.HasExited) throw new EndOfStreamException("Worker exited during model preparation");
            loaded = key;
        }
    }

    internal Task Prepare(WorkerModel key, int threads) => Request(key, threads, null, false);

    public Task<Prediction> Infer(string character, byte[] bytes, InferenceOptions options, bool measure = false) =>
        Request(new(character, options.Family, options.Model), options.Threads, bytes, measure);

    async Task<Prediction> Request(WorkerModel key, int threads, byte[]? bytes, bool measure)
    {
        await commands.WaitAsync();
        Process? child = null;
        string stage = "start";
        lock (stderr) stderr.Clear();
        try {
            child = Start();
            stage = "prepare";
            await EnsureLoaded(child, key, threads);
            if (bytes == null) return new([], null);
            stage = "infer";
            using var doc = await Exchange(child, new { op="infer", character=key.Character, frame=bytes, family=key.Family, model=key.Path, threads, measure });
            if (doc.RootElement.TryGetProperty("error",out var err)) throw new InvalidDataException(err.GetString());
            Threads=doc.RootElement.GetProperty("threads").GetInt32();
            LastCost = measure ? new(doc.RootElement.GetProperty("inferMs").GetDouble(), firstLoadMs) : null;
            firstLoadMs = 0;
            double? win = doc.RootElement.TryGetProperty("win", out var value) &&
                value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double w) && w is >= 0 and <= 1 ? w : null;
            return new(doc.RootElement.GetProperty("p").Deserialize<double[]>()!, win);
        } catch (Exception ex) {
            // stdout can close before the last Python traceback arrives on stderr.
            if (child != null && stderrEnded is { } ended)
                await Task.WhenAny(ended.Task, Task.Delay(300)).ConfigureAwait(false);
            string detail;
            lock (gate) {
                lock (stderr) { detail = stderr.ToString(); stderrEnded = null; }
                if (child != null && process == child) {
                    if (child.HasExited) detail += $"\nExit code 0x{child.ExitCode:X8}";
                    Stop();
                }
            }
            if (closed) throw;
            var failure=ex as ModelFailure;
            detail += await LocalChecks.For(key).ConfigureAwait(false);
            throw new ModelFailure(failure?.Stage ?? stage, failure?.InnerException ?? ex, detail);
        } finally { commands.Release(); }
    }

    void Stop()
    {
        loaded = null;
        if (process == null) return;
        try { if (!process.HasExited) process.Kill(); } catch (InvalidOperationException) { }
        process.Dispose();
        process = null;
    }
    // Called from the game frame when leaving a run. Process.Start and process
    // teardown can block on the OS. Neither belongs on the path back to the menu.
    public void Retire()
    {
        closed = true;
        _ = Task.Run(() => {
            try { Close(); }
            catch (Exception ex) { GD.PushWarning("[AlphaDefectAdvisor] Worker cleanup: " + ex.Message); }
        });
    }

    public void Close()
    {
        closed = true;
        lock (gate) Stop();
    }
}
