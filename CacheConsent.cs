using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace AlphaDefectAdvisor;

// Runs on the extraction worker. Never elevate the game, Python, or a script in the mod directory.
internal static class CacheConsent
{
    static int asked;
    static string? lastFailure;
    [DllImport("user32.dll", CharSet=CharSet.Unicode, ExactSpelling=true)]
    static extern int MessageBoxW(IntPtr owner,string message,string title,uint flags);

    internal static bool Denied(Exception e) => e is UnauthorizedAccessException ||
        e.HResult==unchecked((int)0x80070005) || e is Win32Exception {NativeErrorCode:5};

    internal static bool SafeDirectory(string path)
    {
        try {
            if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") || !Directory.Exists(path)) return false;
            for (var dir=new DirectoryInfo(path); dir!=null; dir=dir.Parent)
                if ((dir.Attributes & FileAttributes.ReparsePoint)!=0) return false;
            return true;
        } catch { return false; }
    }

    internal static ProcessStartInfo Grant(string root,string sid)
    {
        var start=new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"icacls.exe")) {
            UseShellExecute=true, Verb="runas", WindowStyle=ProcessWindowStyle.Hidden,
            WorkingDirectory=Environment.SystemDirectory
        };
        start.ArgumentList.Add(root);
        start.ArgumentList.Add("/grant");
        start.ArgumentList.Add("*"+sid+":(OI)(CI)M");
        start.ArgumentList.Add("/L");
        return start;
    }

    internal static bool Request(IEnumerable<string> denied,bool zh)
    {
        if (!OperatingSystem.IsWindows()) return false;
        // Only one usable cache is needed. Prefer the normal per-user cache.
        string primary=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                                    "SlayTheSpire2","SpireCoach");
        foreach (string root in denied) {
            if (!(string.Equals(root,primary,StringComparison.OrdinalIgnoreCase) ||
                  string.Equals(root,RuntimeFiles.Local,StringComparison.OrdinalIgnoreCase)) || !SafeDirectory(root)) continue;
            try { LocalChecks.Probe(root); continue; }
            catch (Exception ex) { if (!Denied(ex)) continue; }
            if (Interlocked.Exchange(ref asked,1)!=0) {
                if(lastFailure!=null) throw new UnauthorizedAccessException(lastFailure);
                return false;
            }
            try {
                using var user=WindowsIdentity.GetCurrent();
                string sid=user.User!.Value;
                string message=zh
                    ? $"允许 AI决策学习修复模型缓存并自动重试吗？\n\n{root}\n\n将通过 Windows 为 {user.Name} 授予此文件夹及继承权限的内容的「修改」权限。游戏仍以原账户运行。取消后本次启动不再询问。"
                    : $"Repair the model cache and retry automatically?\n\n{root}\n\nWindows will grant {user.Name} Modify access to this folder and its inheriting contents. The game keeps its current privileges. Cancel to skip for this session.";
                // Yes/No, question, default No, foreground. A separate UAC prompt belongs to Windows.
                if (MessageBoxW(IntPtr.Zero,message,"SpireCoach",0x10000|0x100|0x20|4)!=6)
                    throw new Win32Exception(1223);
                if (!SafeDirectory(root)) return false;
                using var child=Process.Start(Grant(root,sid)) ?? throw new IOException("Cannot start icacls");
                child.WaitForExit();
                if (child.ExitCode!=0) throw new IOException("icacls exit "+child.ExitCode);
                LocalChecks.Probe(root);
                return true;
            } catch (Win32Exception ex) when (ex.NativeErrorCode==1223) {
                lastFailure="cache-consent-cancelled";
                throw new UnauthorizedAccessException(lastFailure,ex);
            } catch (Exception ex) {
                lastFailure="cache-repair-failed";
                throw new UnauthorizedAccessException(lastFailure,ex);
            }
        }
        return false;
    }
}
