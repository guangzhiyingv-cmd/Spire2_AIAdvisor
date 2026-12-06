using Godot;
using System.Runtime.InteropServices;

namespace AlphaDefectAdvisor;

internal static class RuntimeFiles
{
    public static readonly string Mod = Path.GetDirectoryName(typeof(Advisor).Assembly.Location)!;
    public static string Cache { get; private set; } = "";
    static readonly object Gate = new();
    static Task<string>? extraction;
    internal static string? Active => extraction is { IsCompletedSuccessfully:true } t ? t.Result : null;
    internal static string Local => Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData),"SpireCoach","runtime");
    public static Task<string> Ready {
        get {
            lock(Gate) {
                if (extraction == null || extraction.IsFaulted || extraction.IsCanceled ||
                    extraction.IsCompletedSuccessfully && !Complete(extraction.Result))
                    extraction = Task.Run(Extract);
                return extraction;
            }
        }
    }

    public static void Initialize() => Cache = Path.Combine(OS.GetUserDataDir(),"SpireCoach");

    static string Executable(string dir) => OperatingSystem.IsMacOS()
        ? Path.Combine(dir,"python","bin","python3.12") : Path.Combine(dir,"python","python.exe");

    static bool Complete(string dir) => File.Exists(Executable(dir)) && (!OperatingSystem.IsWindows() ||
        File.Exists(Path.Combine(dir,"python","python312.dll")) &&
        File.Exists(Path.Combine(dir,"python","Lib","site-packages","torch","lib","torch_cpu.dll")));

    static string Extract()
    {
        bool mac = OperatingSystem.IsMacOSVersionAtLeast(12) && RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
        if (!mac && !(OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64))
            throw new PlatformNotSupportedException("Requires Windows x64 or native Apple silicon on macOS 12+.");
        string archive = Path.Combine(Mod,mac ? "runtime-osx-arm64" : "runtime");
        string digest = File.ReadAllText(archive+".sha256").Trim();
        if (digest.Length!=64 || !digest.All(Uri.IsHexDigit)) throw new InvalidDataException("Invalid runtime digest");
        try { return Resolve(Cache,Local,archive,digest); }
        catch (CachesFailed ex) {
            // Resolve has released its named mutex before waiting for the user.
            if (!CacheConsent.Request(ex.DeniedRoots,Ui.Chinese)) throw;
            return Resolve(Cache,Local,archive,digest);
        }
    }

    sealed class CachesFailed(string primary,Exception first,string fallback,Exception second)
        : IOException("Both runtime caches failed. "+first.Message,second)
    {
        internal IEnumerable<string> DeniedRoots {
            get {
                if (CacheConsent.Denied(first.GetBaseException())) yield return primary;
                if (CacheConsent.Denied(InnerException!.GetBaseException())) yield return fallback;
            }
        }
    }

    internal static string Resolve(string primary,string fallback,string archive,string digest)
    {
        using var mutex=new System.Threading.Mutex(false,"AlphaDefectAdvisor.Runtime."+digest);
        try { if(!mutex.WaitOne(TimeSpan.FromSeconds(90))) throw new TimeoutException("Runtime extraction lock timeout"); }
        catch(AbandonedMutexException) { }
        try {
            foreach(string root in new[]{primary,fallback})
                foreach(string path in Slots(root,digest))
                    if(Complete(path)) return path;
            // Verify the same open file once, even if the first cache is unwritable.
            using var stream=File.OpenRead(archive+".pack");
            RuntimeArchive.Verify(stream,digest);
            try { return Install(primary,stream,digest); }
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {
                Console.Error.WriteLine("[Advisor] Primary runtime cache failed: "+ex.Message);
                try { return Install(fallback,stream,digest); }
                catch(Exception second) { throw new CachesFailed(primary,ex,fallback,second); }
            }
        } finally { mutex.ReleaseMutex(); }
    }

    // Older runtimes can still be in use by a worker. Leave even incomplete slots alone.
    static IEnumerable<string> Slots(string root,string digest)
    {
        yield return Path.Combine(root,digest);
        yield return Path.Combine(root,digest+".repair");
        string[] repairs;
        try { repairs=Directory.GetDirectories(root,digest+".repair-*"); }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException) { yield break; }
        foreach(string path in repairs)
            if(Guid.TryParseExact(Path.GetFileName(path).Substring(digest.Length+8),"N",out _)) yield return path;
    }

    static string Install(string root,Stream stream,string digest)
    {
        Directory.CreateDirectory(root);
        string target=Path.Combine(root,digest);
        if(Complete(target)) return target;
        if(Directory.Exists(target)||File.Exists(target)) target+=".repair";
        if(Directory.Exists(target)||File.Exists(target)) target+="-"+Guid.NewGuid().ToString("N");
        // Never touch another process's staging directory, including legacy digest.partial.
        string tmp=Path.Combine(root,"unpack-"+Guid.NewGuid().ToString("N"));
        string operation="runtime unpack";
        try {
            RuntimeArchive.Extract(stream,tmp);
            if(!Complete(tmp)) throw new InvalidDataException("Incomplete runtime after extraction");
            operation="runtime rename";
            try { Directory.Move(tmp,target); }
            catch(Exception e) when(e is IOException or UnauthorizedAccessException) {
                target=Path.Combine(root,digest+".repair-"+Guid.NewGuid().ToString("N"));
                Directory.Move(tmp,target);
            }
            return target;
        } catch(Exception e) when(e is IOException or UnauthorizedAccessException) {
            throw new IOException(operation+" failed: "+e.Message,e);
        } finally {
            // Only this invocation's GUID directory may be cleaned up. Preserve the original exception.
            try { if(Directory.Exists(tmp)) Directory.Delete(tmp,true); } catch(Exception ex) { Console.Error.WriteLine(ex.Message); }
        }
    }

    public static string PythonExecutable(string runtime)
    {
        string path=Executable(runtime);
        if(OperatingSystem.IsMacOS()){
            var mode=File.GetUnixFileMode(path);
            if((mode&UnixFileMode.UserExecute)==0) File.SetUnixFileMode(path,mode|UnixFileMode.UserExecute);
        }
        return path;
    }
}
