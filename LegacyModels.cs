using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace AlphaDefectAdvisor;

internal static class LegacyModels
{
    // The second fingerprint is the slim checkpoint shipped with the 2.1.1 mod.
    sealed record Checkpoint(string Character, string File, string Tag, long Size, string Sha,
        long SlimSize, string SlimSha);

    static readonly Checkpoint[] Models = [
        new("IRONCLAD", "ironclad_ema_v24782.pt", "weights-v6", 78429905,
            "78ba58312335b1a49823fdaf6aa263ee46f9dae46b5d4753bc609eb671588f20", 45510132,
            "435f2049da297e10aa156f6021079559e24c5ed9c48aae754a448c4fa1f8452f"),
        new("SILENT", "silent_ema_v26428.pt", "weights-v4", 77698355,
            "800b8cc293d834661c890deb72fc7940ed85766e767e58a84cdd5495b6d85d82", 44901309,
            "8b0eb274723ee932b02c12f6a71021021bf2108b3eb6af1c7e3f534cb64916f2"),
        new("DEFECT", "student_e_v165018.pt", "weights-v1", 77695155,
            "f51545673c578e0d2970a3cf1fd5cb47fd894bc4bbbdcfe962c2b472828ac44e", 44147448,
            "6a6a6681629b3f1195630d7da069f465927c63e4abac4fe35bca75350e7b5479"),
        new("REGENT", "regent_student_e8.pt", "weights-v2", 77698675,
            "744256ed7049691f0e25c61d58f892d244cecc92ad34ec864c81dd21776c478d", 44926809,
            "95af3683613cc7c1d151ab5a91e635f578e33d52a43ad66bd2b81e5636b0b408"),
        new("NECROBINDER", "necrobinder_raw_v25875.pt", "weights-v6", 78400958,
            "587be7c75b4b19ecc2c8694894e12dc122d5db0da0a0738f94a07749a9d8d674", 45524610,
            "af1e07aa05dfff0ec296b444094948b514de64f82f356aaa3d7a8daa1cebaebc"),
        new("FOOL", "fool_ema_v24181.pt", "weights-v5", 78399301,
            "6ea4fdc5fbb49cb61558f45269a3b2194b54b9dce5969662bc64745a0e99241d", 45476525,
            "03ee53364388993203b6ce6764ef957df804a2b53820cd6a8098aee0cad66234")
    ];

    static readonly HttpClient Client = new();
    static readonly ConcurrentDictionary<string, string> Available = new(StringComparer.OrdinalIgnoreCase);
    static readonly Lazy<Task> InitialScan = new(() => Task.Run(() => {
        foreach (var model in Models) FindInstalled(model);
    }));

    static string Cache => Path.Combine(RuntimeFiles.Cache, "models", "AlphaDefect");
    public static Task InitializeAsync() => InitialScan.Value;
    public static string? TryPath(string character) => Available.GetValueOrDefault(character);

    static bool FindInstalled(Checkpoint model)
    {
        foreach (var path in new[] { Path.Combine(Cache, model.File), Path.Combine(RuntimeFiles.Mod, "models", model.File) }) {
            try {
                var info = new FileInfo(path);
                if (!info.Exists || (info.Length != model.Size && info.Length != model.SlimSize)) continue;
                string expected = info.Length == model.Size ? model.Sha : model.SlimSha;
                using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                if (!string.Equals(Convert.ToHexString(SHA256.HashData(stream)), expected, StringComparison.OrdinalIgnoreCase)) continue;
            } catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }
            Available[model.Character] = path;
            return true;
        }
        Available.TryRemove(model.Character, out _);
        return false;
    }

    public static async Task DownloadAsync(string character, IProgress<int> progress, CancellationToken token)
    {
        var model = Array.Find(Models, m => m.Character == character)
            ?? throw new ArgumentOutOfRangeException(nameof(character));
        await InitializeAsync().ConfigureAwait(false);
        await Task.Run(async () => {
            Directory.CreateDirectory(Cache);
            string target = Path.Combine(Cache, model.File);
            using var lease = await GetDownloadLock(target + ".lock", token).ConfigureAwait(false);
            if (FindInstalled(model)) { progress.Report(100); return; }
            string partial = target + ".download";
            int lastPercent = -1;
            void Report(long bytes) {
                int percent = (int)Math.Min(99, bytes * 100 / model.Size);
                if (percent == lastPercent) return;
                progress.Report(percent);
                lastPercent = percent;
            }
            Report(0);
            try {
                await Fetch(model, partial, Report, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                File.Move(partial, target, true);
                Available[character] = target;
                progress.Report(100);
            } finally { File.Delete(partial); }
        }, token).ConfigureAwait(false);
    }

    static async Task<FileStream> GetDownloadLock(string file, CancellationToken token)
    {
        while (true) {
            token.ThrowIfCancellationRequested();
            try { return File.Open(file, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None); }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 11 or 32 or 33 or 35) {
                await Task.Delay(300, token).ConfigureAwait(false);
            }
        }
    }

    static async Task Fetch(Checkpoint model, string temp, Action<long> report, CancellationToken token)
    {
        string url = $"https://github.com/hmty-CHEN/AlphaDefect-Public/releases/download/{model.Tag}/{model.File}";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        using var result = await Client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        result.EnsureSuccessStatusCode();
        if (result.Content.Headers.ContentLength is long length && length != model.Size)
            throw new InvalidDataException($"Unexpected file size: {model.File}");
        using var input = await result.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        using var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None,
            81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[81920];
        long written = 0;
        int count;
        while ((count = await input.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) > 0) {
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            written += count;
            if (written > model.Size) throw new InvalidDataException($"Unexpected file size: {model.File}");
            hash.AppendData(buffer, 0, count);
            await output.WriteAsync(buffer.AsMemory(0, count), timeout.Token).ConfigureAwait(false);
            report(written);
        }
        if (written != model.Size || !string.Equals(Convert.ToHexString(hash.GetHashAndReset()), model.Sha, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"SHA-256 verification failed: {model.File}");
    }
}
