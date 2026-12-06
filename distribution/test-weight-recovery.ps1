# Tests run in a fresh temporary profile. The optional network test downloads one
# official checkpoint and verifies its hash against the embedded manifest.
param([string]$Dotnet='dotnet',[switch]$Online,[string]$Models)
$ErrorActionPreference='Stop'
$root=(Resolve-Path "$PSScriptRoot/..").Path
$test=New-Item -ItemType Directory (Join-Path ([IO.Path]::GetTempPath()) ("advisor-weight-test-"+[guid]::NewGuid()))
Copy-Item "$root/src/Runtime/WeightRecovery.cs","$root/spirenet/models/SHA256SUMS" $test
@'
<Project Sdk="Microsoft.NET.Sdk">
<PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net9.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup>
<ItemGroup><EmbeddedResource Include="SHA256SUMS" LogicalName="SpireNet.SHA256SUMS" /></ItemGroup>
</Project>
'@ | Set-Content "$test/test.csproj"
@'
namespace AlphaDefectAdvisor;
static class RuntimeFiles {
 public static string Cache=>Path.GetFullPath("primary");
 public static string Local=>Path.GetFullPath("fallback");
}
class Program {
 static async Task Main(string[] args) {
  foreach(int n in new[]{1,2,3,4,13,1048579}){
   var raw=new byte[n];new Random(n).NextBytes(raw);
   byte[] grouped=raw.Chunk(1<<20).SelectMany(block=>Enumerable.Range(0,4).SelectMany(k=>block.Where((_,i)=>i%4==k))).ToArray();
   using var output=new MemoryStream();
   WeightRecovery.Decode(new MemoryStream(grouped),output,n);
   if(!raw.SequenceEqual(output.ToArray()))throw new Exception("decode");
   try{WeightRecovery.Decode(new MemoryStream(grouped[..^1]),Stream.Null,n);throw new Exception("truncation accepted");}catch(EndOfStreamException){}
  }
  Directory.CreateDirectory("mod/spirenet/models");
  File.WriteAllText("mod/spirenet/models/SHA256SUMS","damaged");
  if(args.Contains("online")){
   string path=await WeightRecovery.Resolve("mod","SILENT");
   if(path!=WeightRecovery.Inspect("mod","SILENT")||path!=await WeightRecovery.Resolve("mod","SILENT"))throw new Exception("cache");
   Console.WriteLine("GitHub recovery and cache reuse PASS");
  }
  if(args.Length>1){
   var source=Directory.GetFiles(args[1],"IRONCLAD-s49r4*.pt").Single();
   string local="mod/spirenet/models/"+Path.GetFileName(source);
   File.WriteAllText(local,"damaged");
   using(var input=File.OpenRead(source))
   using(var output=File.Create(local+".planes")){
    byte[] buf=new byte[1<<20],grouped=new byte[buf.Length];int n;
    while((n=input.ReadAtLeast(buf,buf.Length,false))>0){
     int j=0;for(int k=0;k<4;k++)for(int i=k;i<n;i+=4)grouped[j++]=buf[i];
     output.Write(grouped,0,n);
    }
   }
   string blocked=Path.Combine(RuntimeFiles.Cache,"models","SpireNet",Path.GetFileName(source));
   Directory.CreateDirectory(blocked);
   var results=await Task.WhenAll(Enumerable.Range(0,4).Select(_=>Task.Run(()=>WeightRecovery.Resolve("mod","IRONCLAD"))));
   string path=results.Distinct().Single();
   if(!path.StartsWith(RuntimeFiles.Local)||!Directory.Exists(blocked)||path!=WeightRecovery.Inspect("mod","IRONCLAD")||File.ReadAllText(local)!="damaged")throw new Exception("local repair");
   Console.WriteLine("Local recovery PASS");
  }
  Console.WriteLine("Weight tests PASS");
 }
}
'@ | Set-Content "$test/Program.cs"
$options=@($(if($Online){'online'}else{'offline'}))
if($Models){$options+=(Resolve-Path $Models).Path}
Push-Location $test
try {
 & $Dotnet run --project test.csproj -- @options
 if($LASTEXITCODE){throw 'Weight tests failed'}
} finally {Pop-Location}
