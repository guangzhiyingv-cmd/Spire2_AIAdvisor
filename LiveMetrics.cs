using System.Diagnostics;

namespace AlphaDefectAdvisor;

internal sealed class LiveMetrics
{
    long window;
    long allocations;
    double totalMs, peakMs;
    int polls, pid;
    double previousCpu;
    public int Requests { get; set; }

    public void Record(long started, long allocated, ClockedWorker worker, AdvisorPanel panel)
    {
        allocations += GC.GetAllocatedBytesForCurrentThread() - allocated;
        double ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        totalMs += ms;
        peakMs = Math.Max(peakMs, ms);
        polls++;
        if (window == 0) {
            window = started;
            if (worker.Sample() is {} first) (pid, previousCpu) = (first.Pid, first.CpuMs);
        }
        double seconds = Stopwatch.GetElapsedTime(window).TotalSeconds;
        if (seconds < 2) return;
        string[] main = [$"{totalMs/seconds:F1} ms/s", $"{peakMs:F1} ms", $"{allocations/1048576.0/seconds:F2} MiB/s",
            polls.ToString(), Requests.ToString()];
        string[] background = ["—","—","—","—",""];
        if (worker.Sample() is {} sample) {
            string cpu = pid == sample.Pid ? $"{Math.Max(0, sample.CpuMs-previousCpu)/seconds/10:F1}%" : "…";
            string threads = sample.Threads > 0 ? sample.Threads.ToString() : "—";
            background[0] = cpu;
            background[1] = $"{sample.Resident>>20} MiB";
            background[2] = threads;
            (pid, previousCpu) = (sample.Pid, sample.CpuMs);
        } else pid = 0;
        if (worker.LastCost is {} last) {
            background[3] = $"{last.Inference:F1} ms";
            if (last.Load > 0) background[4] = $"{last.Load:F0} ms";
        }
        panel.SetMetrics(main, background);
        window = Stopwatch.GetTimestamp();
        ClearWindow();
    }

    public void Reset(AdvisorPanel panel)
    {
        if (window == 0) return;
        window = 0;
        pid = 0;
        ClearWindow();
        panel.HideMetrics();
    }

    void ClearWindow()
    {
        allocations = 0;
        totalMs = peakMs = 0;
        polls = Requests = 0;
    }
}
