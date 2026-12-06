# Run with PowerShell 7.5+ (no game installation required).
$ErrorActionPreference = 'Stop'
$source = Get-Content (Join-Path $PSScriptRoot '../src/Runtime/ModelDiagnostic.cs') -Raw
Add-Type -TypeDefinition ("#nullable enable annotations`n" + "using System; using System.IO; using System.Linq; using System.Collections.Generic; " + $source + @'
public static class DiagnosisTests
{
    public static void Run()
    {
        void Check(Exception cause, string stage, string stderr, string expected, string family = "spirenet")
        {
            var d = ModelDiagnostic.Create(new ModelFailure(stage, cause, stderr),
                "infer", "IRONCLAD", family, "v0.111.1", "2.8.1", true);
            if (!d.Problem.Contains(expected) || d.Remedy.Length == 0 ||
                !d.Report.Contains("IRONCLAD") || !d.Report.Contains(d.Stage) ||
                d.Report.Contains("Private User"))
                throw new Exception(d.Report);
            if (family == "alphadefect" && !d.Remedy.Contains("重新下载")) throw new Exception(d.Remedy);
        }
        Check(new UnauthorizedAccessException(@"C:\Users\Private User\cache"), "runtime", "", "模型缓存");
        Check(new UnauthorizedAccessException("old.partial"), "runtime", "", "模型缓存");
        const string writable = "profile-cache OK\nlocal-cache OK\nruntime-pack OK\ncheckpoint FAILED";
        Check(new IOException("runtime unpack failed",new UnauthorizedAccessException()), "runtime", writable, "解压运行文件");
        Check(new IOException("runtime rename failed",new UnauthorizedAccessException()), "runtime", writable, "重命名");
        const string both = "profile-cache FAILED UnauthorizedAccessException\nlocal-cache FAILED UnauthorizedAccessException";
        Check(new IOException(), "runtime", both, "主缓存和备用缓存");
        Check(new IOException("disk full"), "runtime", both, "空间不足");
        var hint = ModelDiagnostic.Create(new ModelFailure("runtime", new IOException(), both),
            "runtime", "IRONCLAD", "spirenet", "0.114.0", "3.0.0", true);
        if (hint.Remedy.Contains("右键") || hint.Remedy.Contains("勾选")) throw new Exception(hint.Remedy);
        Check(new UnauthorizedAccessException("cache-consent-cancelled"), "runtime", both, "已取消");
        Check(new UnauthorizedAccessException("cache-repair-failed"), "runtime", both, "未成功");
        Check(new IOException("Insufficient free space"), "runtime", "", "空间");
        Check(new InvalidDataException(), "runtime", "", "解压");
        Check(new PlatformNotSupportedException(), "runtime", "", "不受支持");
        Check(new Win32Exception(2), "start", "", "找不到");
        Check(new TimeoutException(), "prepare", "", "90");
        Check(new EndOfStreamException(), "prepare", "ImportError: DLL load failed", "动态库");
        Check(new EndOfStreamException(), "prepare", "missing MSVCP140.dll", "可能缺失");
        Check(new EndOfStreamException(), "prepare", "Exit code 0xC000001D", "指令");
        Check(new EndOfStreamException(), "prepare", "", "尚未确定");
        Check(new InvalidDataException("checkpoint checksum mismatch"), "prepare", "", "权重");
        Check(new InvalidDataException(), "prepare", "FileNotFoundError: /Users/Private User/a.pt", "权重", "alphadefect");
        Check(new Exception(), "infer", "SchemaError", "局面");
        Check(new Exception(), "infer", "MemoryError", "内存");
        Check(new Exception(), "infer", "", "尚未确定");
        Check(new KeyNotFoundException("CARD.ACCELERANT (34551262)"), "selection", "", "选牌状态");
        var full=ModelDiagnostic.Create(new ModelFailure("infer",new IOException(@"C:\Users\Private User\missing.pt"),
            new string('x',12000)+"END_OF_TRACE"),"infer","SILENT","spirenet","0.114.0","3.0.1",true);
        if(hint.NeedsFeedback || !full.NeedsFeedback || !full.Original.Contains("Private User") || full.Report.Contains("Private User") ||
           !full.Report.EndsWith("END_OF_TRACE") || !full.Remedy.Contains("反馈")) throw new Exception("Incomplete report");
        var clean = ModelDiagnostic.Redact("File \"/Users/Private User/model.py\", line 31\n" +
            @"'C:\\Users\\Private User\\torch_cpu.dll'" + "\n" + @"\\Private User\share\weights.pt");
        if (clean.Contains("Private User") || !clean.Contains("torch_cpu.dll") ||
            !clean.Contains("model.py") || !clean.Contains("line 31")) throw new Exception(clean);
    }
}
'@)
[AlphaDefectAdvisor.DiagnosisTests]::Run()
'Diagnostic tests passed'
