param([Parameter(Mandatory)][string]$Tar,[Parameter(Mandatory)][string]$Pack)
$ErrorActionPreference='Stop'
# The wide window is useful for repeated machine code in torch_cpu.dll.
Add-Type -TypeDefinition @"
using System;
using System.IO;
using System.IO.Compression;
public static class RuntimeEncoder {
    public static void Append(string tar, string pack) {
        byte[] raw=File.ReadAllBytes(tar);
        byte[] compressed=new byte[BrotliEncoder.GetMaxCompressedLength(raw.Length)];
        if(!BrotliEncoder.TryCompress(raw,compressed,out int count,10,24))
            throw new IOException("Brotli compression failed");
        using var output=new FileStream(pack,FileMode.Append);
        output.Write(compressed,0,count);
    }
}
"@
[RuntimeEncoder]::Append($Tar,$Pack)
