using System.Security.Cryptography;

namespace AlphaDefectAdvisor;

// The six v2.2 checkpoints are identical across game branches and operating systems.
// Never trust a replacement file just because its name or its adjacent manifest matches.
internal static class WeightRecovery
{
    internal static readonly string Manifest = ReadManifest();
    static string ReadManifest()
    {
        using var stream = typeof(WeightRecovery).Assembly.GetManifestResourceStream("SpireNet.SHA256SUMS")
            ?? throw new InvalidDataException("Missing embedded SpireNet manifest");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    const string Release = "https://github.com/YuuLuo/spirenet/releases/download/v2.2/";
    const int Limit = 128 * 1024 * 1024;
    static readonly HttpClient Http = new();
    internal static volatile string? Downloading;
    static readonly SemaphoreSlim Gate = new(1);
    static readonly Dictionary<string,(DateTime retry, Exception error)> Failures = new();

    static (string name,string hash) Expected(string role)
    {
        var row = Manifest.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .Single(x => x.Length == 2 && x[1].StartsWith(role+"-",StringComparison.Ordinal));
        return (row[1],row[0]);
    }

    static string[] Paths(string mod,string name) => [
        Path.Combine(mod,"spirenet","models",name),
        Path.Combine(RuntimeFiles.Cache,"models","SpireNet",name),
        Path.Combine(RuntimeFiles.Local,"models","SpireNet",name)
    ];

    static bool Valid(string path,string hash)
    {
        try {
            using var f=File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(f)).Equals(hash,StringComparison.OrdinalIgnoreCase);
        } catch(Exception e) when(e is IOException or UnauthorizedAccessException) { return false; }
    }

    internal static string Inspect(string mod,string role)
    {
        var (name,hash)=Expected(role);
        var paths=Paths(mod,name);
        return paths.FirstOrDefault(p=>Valid(p,hash)) ??
            throw new InvalidDataException((File.Exists(paths[0])?"checksum mismatch or unreadable: ":"missing: ")+paths[0]);
    }

    // Reverse installer byte grouping in bounded blocks. The final block may be partial.
    internal static void Decode(Stream input,Stream output,int size)
    {
        byte[] grouped=new byte[1<<20], raw=new byte[grouped.Length];
        for(int left=size;left>0;left-=grouped.Length) {
            int count=Math.Min(left,grouped.Length);
            input.ReadExactly(grouped,0,count);
            int j=0;
            for(int lane=0;lane<4;lane++)
                for(int i=lane;i<count;i+=4) raw[i]=grouped[j++];
            output.Write(raw,0,count);
        }
        if(input.ReadByte()!=-1) throw new InvalidDataException("Oversized checkpoint");
    }

    static string Restore(string[] paths,string hash,Action<Stream> write)
    {
        var errors=new List<Exception>();
        foreach(string path in paths.Skip(1)) {
            string temp=path+"."+Guid.NewGuid().ToString("N")+".partial";
            try {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using(var file=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                    write(file);
                if(!Valid(temp,hash)) throw new InvalidDataException("Recovered checkpoint checksum mismatch");
                File.Move(temp,path,true);
                Console.WriteLine("[Advisor] Verified recovered SpireNet checkpoint "+Path.GetFileName(path));
                return path;
            } catch(Exception e) when(e is IOException or UnauthorizedAccessException) {
                errors.Add(new IOException("Recovery target "+path,e));
                if(Valid(path,hash)) return path;
            } finally {
                try { File.Delete(temp); } catch(Exception e) { Console.Error.WriteLine(e.Message); }
            }
        }
        throw new IOException("Cannot write either SpireNet recovery cache",new AggregateException(errors));
    }

    static async Task Download(string name,Stream destination)
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var token=timeout.Token;
        using var response=await Http.GetAsync(Release+Uri.EscapeDataString(name),HttpCompletionOption.ResponseHeadersRead,token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if(response.Content.Headers.ContentLength>Limit) throw new InvalidDataException("Oversized checkpoint");
        await using var input=await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var buffer=new byte[81920];
        int count,total=0;
        while(true) {
            try { count=await input.ReadAsync(buffer,token).ConfigureAwait(false); }
            catch(IOException e) { throw new HttpRequestException("Interrupted checkpoint download",e); }
            if(count==0) break;
            if((total+=count)>Limit) throw new InvalidDataException("Oversized checkpoint");
            await destination.WriteAsync(buffer.AsMemory(0,count),token).ConfigureAwait(false);
        }
    }
    internal static async Task<string> Resolve(string mod,string role)
    {
        var (name,hash)=Expected(role);
        var paths=Paths(mod,name);
        await Gate.WaitAsync().ConfigureAwait(false);
        try {
            foreach(var path in paths) if(Valid(path,hash)) return path;

            var dir=Path.GetDirectoryName(paths[0])!;
            try {
                if(Directory.Exists(dir))
                    foreach(var candidate in Directory.EnumerateFiles(dir,"*.pt"))
                        if(string.Equals(Path.GetFileName(candidate),name,StringComparison.OrdinalIgnoreCase) && Valid(candidate,hash))
                            return candidate;
            } catch(Exception e) when(e is IOException or UnauthorizedAccessException) {
                Console.Error.WriteLine("[Advisor] Cannot enumerate installed weights: "+e.Message);
            }
            Exception? localFailure=null;
            string packed=paths[0]+".planes";
            if(File.Exists(packed)) {
                try {
                    return Restore(paths,hash,output=>{
                        using var input=File.OpenRead(packed);
                        if(input.Length>Limit) throw new InvalidDataException("Oversized checkpoint");
                        Decode(input,output,(int)input.Length);
                    });
                } catch(Exception e) when(e is IOException or UnauthorizedAccessException or InvalidDataException) {
                    localFailure=e;
                    Console.Error.WriteLine("[Advisor] Local checkpoint recovery: "+e);
                }
            }
            if(Failures.TryGetValue(role,out var prior) && DateTime.UtcNow<prior.retry)
                throw new IOException(prior.error.Message,prior.error);
            try {
                Downloading=role;
                return Restore(paths,hash,output=>Download(name,output).GetAwaiter().GetResult());
            } catch(Exception e) {
                string reason=$"SpireNet repair failed ({(File.Exists(paths[0])?"invalid":"missing")} {name}): {e.Message}";
                var failure=new IOException(reason,localFailure==null ? e : new AggregateException(localFailure,e));
                Failures[role]=(DateTime.UtcNow.AddMinutes(5),failure);
                throw failure;
            } finally { Downloading=null; }
        } finally { Gate.Release(); }
    }
}
