using System.Buffers.Binary;
using System.Formats.Tar;
using System.IO.Compression;

namespace AlphaDefectAdvisor;

internal static class RuntimeArchive
{
    internal static void Verify(Stream stream,string expected)
    {
        string actual=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
        if(!actual.Equals(expected,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("File integrity check failed (SHA256 mismatch)");
    }

    static void RequireSpace(string directory,long bytes)
    {
        var drive=new DriveInfo(Path.GetPathRoot(Path.GetFullPath(directory))!);
        if(bytes<0 || bytes>drive.AvailableFreeSpace-128L*1024*1024)
            throw new IOException("Insufficient free space for the AI runtime and game saves.");
    }

    // The caller verifies the whole pack and publishes the staging directory only on success.
    internal static void Extract(Stream input,string directory)
    {
        input.Position=0;
        Span<byte> header=stackalloc byte[20];
        input.ReadExactly(header);
        if(!header[..8].SequenceEqual("SCTARBR1"u8)) {
            // Existing installations and macOS still use the original ZIP layout.
            input.Position=0;
            using var zip=new ZipArchive(input,ZipArchiveMode.Read,leaveOpen:true);
            RequireSpace(directory,zip.Entries.Sum(e=>e.Length));
            zip.ExtractToDirectory(directory);
            return;
        }

        long remaining=BinaryPrimitives.ReadInt64LittleEndian(header[8..]);
        int count=BinaryPrimitives.ReadInt32LittleEndian(header[16..]);
        RequireSpace(directory,remaining);
        using var decompressed=new BrotliStream(input,CompressionMode.Decompress,leaveOpen:true);
        using var tar=new TarReader(decompressed);
        while(tar.GetNextEntry() is {} entry) {
            // Only ordinary files in a fresh staging directory. No links or absolute paths.
            if(entry.EntryType!=TarEntryType.RegularFile || count--<=0 || entry.Length>remaining ||
                entry.Name.Contains('\\') || entry.Name.Contains(':') ||
                entry.Name.Split('/').Any(p=>p is "" or "." or ".." || p.EndsWith(' ') || p.EndsWith('.')))
                throw new InvalidDataException("Invalid runtime entry: "+entry.Name);
            string path=Path.Combine(directory,entry.Name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var output=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
            entry.DataStream?.CopyTo(output);
            if(output.Length!=entry.Length)throw new InvalidDataException("Truncated runtime file");
            remaining-=entry.Length;
        }
        if(remaining!=0 || count!=0)throw new InvalidDataException("Incomplete runtime archive");
    }
}
