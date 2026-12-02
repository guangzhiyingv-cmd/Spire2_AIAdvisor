using Godot;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Runtime.InteropServices;

namespace AlphaDefectAdvisor;

internal static class RuntimeFiles
{
    public static readonly string Mod = Path.GetDirectoryName(typeof(Advisor).Assembly.Location)!;
    public static string Cache { get; private set; } = "";
    static readonly Lazy<Task<string>> Runtime = new(() => Task.Run(Extract));
    public static Task<string> Ready => Runtime.Value;

    public static void Initialize()
    {
        Cache = Path.Combine(OS.GetUserDataDir(), "SpireCoach");
    }

    static string Extract()
    {
        bool mac = OperatingSystem.IsMacOSVersionAtLeast(12) && RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
        if (!mac && !(OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64))
            throw new PlatformNotSupportedException("Requires Windows x64 or native Apple silicon on macOS 12+.");
        string archive = mac ? "runtime-osx-arm64" : "runtime";
        string digest = File.ReadAllText(Path.Combine(Mod,archive+".sha256")).Trim();
        if (digest.Length != 64 || !digest.All(Uri.IsHexDigit)) throw new InvalidDataException("Invalid runtime digest");
        Directory.CreateDirectory(Cache);
        string target = Path.Combine(Cache, digest);
        if (Directory.Exists(target)) return target;
        // One staging directory per package, even if a game process is interrupted.
        using var installLock = new System.Threading.Mutex(false, "AlphaDefectAdvisor.Runtime." + digest);
        try { installLock.WaitOne(); }
        catch (AbandonedMutexException) { /* The previous extractor exited. We own the lock. */ }
        string tmp = target + ".partial";
        try {
            if (Directory.Exists(target)) return target;
            if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true);
            using var stream = File.OpenRead(Path.Combine(Mod,archive+".pack"));
            if (!Convert.ToHexString(SHA256.HashData(stream)).Equals(digest,StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Runtime integrity check failed. Verify the Workshop download.");
            stream.Position = 0;
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
            long bytes = zip.Entries.Sum(entry => entry.Length);
            using var cacheDirectory = DirAccess.Open(Cache);
            ulong available = cacheDirectory?.GetSpaceLeft() ?? 0;
            const ulong saveHeadroom = 64UL * 1024 * 1024;
            if (cacheDirectory != null && available < (ulong)bytes + saveHeadroom)
                throw new IOException("Insufficient free space for the AI runtime and game saves.");
            try {
                zip.ExtractToDirectory(tmp);
                try { Directory.Move(tmp,target); }
                catch (IOException) when (Directory.Exists(target)) { }
            } finally { if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true); }
        } finally { installLock.ReleaseMutex(); }
        return target;
    }

    public static string PythonExecutable(string runtime)
    {
        if (!OperatingSystem.IsMacOS()) return Path.Combine(runtime,"python","python.exe");
        string path = Path.Combine(runtime,"python","bin","python3.12");
        var mode = File.GetUnixFileMode(path);
        if ((mode & UnixFileMode.UserExecute) == 0) File.SetUnixFileMode(path, mode | UnixFileMode.UserExecute);
        return path;
    }
}
