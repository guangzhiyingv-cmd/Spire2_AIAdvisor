using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace AlphaDefectAdvisor;

internal sealed class ModelFailure(string stage, Exception source, string detail)
    : Exception(source.Message, source)
{
    internal string Stage => stage;
    internal string Detail => detail;
}

internal sealed record ModelDiagnostic(string Stage, string Problem, string Remedy, string Report)
{
    // Show the unabridged original locally. The clipboard uses the path-redacted copy.
    internal string Original { get; init; } = Report;
    internal bool NeedsFeedback { get; init; }

    internal static ModelDiagnostic Create(Exception error, string stage, string role, string family,
        string game, string mod, bool zh)
    {
        string T(string cn, string en) => zh ? cn : en;
        var failure = error as ModelFailure;
        var cause = error.GetBaseException();
        stage = failure?.Stage ?? stage;
        string step = stage switch {
            "selection" => T("核对选牌", "Check card selection"),
            "screen" => T("读取界面", "Read game screen"),
            "benchmark" => T("性能测试", "Benchmark"),
            "runtime" => T("解压运行环境", "Unpack runtime"),
            "start" => T("启动模型进程", "Start worker"),
            "prepare" => T("加载模型", "Load model"),
            _ => T("计算建议", "Score actions")
        };
        string detail = failure?.Detail ?? "";
        string evidence = string.Join("\n", Messages(error)) + "\n" + detail;
        static IEnumerable<string> Messages(Exception? ex) {
            for(;ex!=null;ex=ex.InnerException) yield return ex.Message;
        }
        bool Has(params string[] hints) => hints.Any(h => evidence.Contains(h, StringComparison.OrdinalIgnoreCase));
        int code = cause is Win32Exception win ? win.NativeErrorCode :
            (uint)cause.HResult >> 16 == 0x8007 ? cause.HResult & 65535 : 0;
        bool cancelled = error.ToString().Contains("cache-consent-cancelled", StringComparison.Ordinal);
        bool repairFailed = error.ToString().Contains("cache-repair-failed", StringComparison.Ordinal);
        bool legacy = family == "alphadefect";
        string reinstall = T("退出游戏，用对应游戏版本的完整安装包重装模组。工坊用户请检查下载是否完整。",
            "Exit the game and reinstall the complete package for your game version, or verify the Workshop download.");
        string weights = legacy
            ? T("在角色设置里切回 SpireNet，或重新下载该角色的 AlphaDefect 权重。",
                "Switch to SpireNet or download this character's AlphaDefect weights again.")
            : reinstall;
        string fallback = T("请注明出错前的操作、角色和同时启用的模组。",
            "Include the preceding action, character and enabled mods.");
        bool needsFeedback=false;
        (string,string) Feedback(string problem,string next) {
            needsFeedback=true;
            return (problem,next);
        }

        (string, string) Diagnose()
        {
            if (stage=="selection")
                return Feedback(T("选牌状态仍不一致，已放弃旧建议","Card selection changed. Old advice discarded."),
                    T("请等待动画结束。若仍无法识别，请暂停接管，手动完成这次选择。反馈时请注明事件、是否开启 F7，以及出错时是否已打钩。",
                      "Wait for animations. If this persists, pause control and select manually. Include the event, F7 state and confirmation step."));
            if (code is 39 or 112 || Has("insufficient free space", "no space left", "disk full", "空间不足"))
                return (T("磁盘空间不足", "Not enough disk space"),
                    T("在用户数据所在磁盘腾出空间，再重启游戏以重新解压。", "Free space on the user data drive and restart the game."));
            if (cancelled) return (T("已取消缓存修复","Cache repair cancelled"),
                T("本次启动不再弹窗。重启游戏后可重新授权。","Restart the game to request access again."));
            if (repairFailed) return (T("缓存自动修复未成功","Cache repair failed"),
                T("请检查安全软件的拦截记录，或运行安装器修复缓存。","Check security software or repair the cache with the installer."));
            bool permission = cause is UnauthorizedAccessException || code == 5 ||
                Has("UnauthorizedAccessException", "PermissionError", "permission denied", "access is denied", "拒绝访问");
            bool bothCaches = Has("profile-cache FAILED") && Has("local-cache FAILED");
            if (stage=="runtime" && Has("runtime-pack FAILED"))
                return (T("运行包缺失、损坏或不可读","Runtime pack missing, damaged or unreadable"),reinstall);
            if (stage=="runtime" && Has("profile-cache OK") && Has("local-cache OK") && permission) {
                string where=Has("runtime rename failed") ? T("运行环境目录重命名受阻","Runtime rename blocked")
                    : Has("runtime unpack failed") ? T("解压运行文件时被拦截","Runtime unpack blocked")
                    : T("读取运行环境受阻","Runtime access blocked");
                return (where,T("两个缓存目录均可写。请检查安全软件的拦截记录和文件占用。若直接解压到了 mods，请将安装包移到游戏外，运行安装器。复制报错可查看失败步骤。",
                    "Both cache folders passed the write test. Check security logs and file locks. If you unpacked the installer in mods, move it outside the game and run it. Copy the report for details."));
            }
            if (bothCaches || (permission && (stage == "runtime" || Has(".partial")))) {
                if (OperatingSystem.IsMacOS())
                    return (T("模型缓存无法写入","Model cache unavailable"),
                        T("在访达的「显示简介 → 共享与权限」中为游戏账户选择「读与写」。","Allow Read & Write in Finder → Get Info → Sharing & Permissions."));
                return (bothCaches ? T("主缓存和备用缓存均无法使用","Both model caches are unavailable")
                                   : T("模型缓存无法写入","Cannot write the model cache"),
                    T("自动修复未完成。请检查磁盘空间和安全软件的拦截记录，或使用安装器修复后重试。",
                      "Automatic repair could not finish. Check free space and security software, or run the installer to repair the cache."));
            }
            if (Has("runtime-pack FAILED"))
                return (T("运行包缺失、损坏或不可读","Runtime pack missing, damaged or unreadable"),reinstall);
            if (Has("SpireNet repair failed")) {
                string reason = Has("Cannot write either SpireNet recovery cache")
                    ? T("无法写入权重缓存，请检查磁盘空间和安全软件记录。","Cannot write the model cache. Check disk space and security software.")
                    : T("请检查 GitHub 下载连接。5 分钟后可自动重试。也可运行完整包的安装器，确认游戏只加载一份 Advisor。",
                        "Check GitHub connectivity. Automatic downloads retry after 5 minutes. You can also run the installer and check for duplicate Advisor copies.");
                return (T(Has("repair failed (missing") ? "本角色权重缺失，自动补齐失败" : "本角色权重校验失败，自动修复未完成",
                    "Could not restore this character’s weights"),reason);
            }
            if (Has("checkpoint FAILED"))
                return (T("当前角色权重或校验清单异常","Checkpoint or manifest failed verification"),weights);
            if (Has("worker.py FAILED"))
                return (T("模型启动脚本不可读","Worker script unreadable"),reinstall);
            if (stage!="runtime" && Has("VC-x64 FAILED") && Has("python/numpy/torch FAILED","DLL load failed","WinError 126","WinError 1114","vcruntime140","msvcp140"))
                return (T("模型依赖加载失败，VC++ x64 缺失或偏旧","Dependency load failed, VC++ x64 missing or old"),
                    T("重新运行新版安装器，按提示更新微软 VC++ x64。若仍失败，复制自检结果查看缺失的 DLL。","Run the updated installer to upgrade VC++ x64. Copy the checks if the failure persists."));
            if (cause is PlatformNotSupportedException)
                return (T("当前系统或处理器不受支持", "Unsupported system or CPU"),
                    T("请使用 Windows x64 或 macOS 12 及以上的 Apple 芯片原生版。",
                        "Use Windows x64 or native Apple silicon on macOS 12 or newer."));
            if (permission)
                return (T("请检查模组读取、缓存修改和程序运行权限", "Check mod read, cache modify and program execute permissions"),
                    T("检查当前账户能否读取模组、读写 SpireCoach 缓存并运行其中的 Python。查看系统安全软件的拦截记录后重启游戏。",
                        "Check mod read access, SpireCoach cache write and Python execute permissions, and security software history. Restart the game."));
            if (Has("msvcp140", "vcruntime140", "Visual C++ Redistributable is not installed"))
                return (T("Visual C++ 运行库可能缺失或损坏", "Visual C++ runtime may be missing or damaged"),
                    T("从微软官网下载或修复 Visual C++ x64 运行库，然后重启游戏。",
                        "Install or repair Microsoft's Visual C++ x64 Redistributable and restart."));
            if (Has("DLL load failed", "WinError 126", "WinError 1114", "0xC0000135", "Library not loaded"))
                return (T("模型依赖的动态库未能加载", "A model library failed to load"),
                    T("检查安全软件是否隔离了文件。Windows 可尝试修复微软 Visual C++ x64 运行库。仍失败请复制报错。",
                        "Check for quarantined files. On Windows try repairing Microsoft's Visual C++ x64 runtime. Copy the report if unresolved."));
            if (cause is OutOfMemoryException || Has("MemoryError", "out of memory", "can't allocate memory", "WinError 1455"))
                return (T("可用内存不足", "Not enough memory"),
                    T("关闭占用内存较多的程序后重启游戏。", "Close memory-intensive apps and restart the game."));
            if (cause is TimeoutException)
                return (T("模型超过 90 秒未响应", "No model response within 90 seconds"),
                    T("关闭高负载程序后重试。若反复超时，请复制报错。", "Close busy apps and retry. Copy the report if timeouts continue."));
            if (Has("checkpoint checksum", "checkpoint format", "checkpoint character", "catalog/checkpoint") ||
                (Has(".pt", "SHA256SUMS") && Has("FileNotFound", "no such file", "cannot find")))
                return (T("角色权重缺失、损坏或版本不匹配", "Missing, damaged or incompatible weights"), weights);
            if (stage == "runtime" && (cause is InvalidDataException || Has("integrity check", "invalid runtime digest")))
                return (T("运行环境压缩包校验或解压失败", "Runtime archive failed verification or extraction"), reinstall);
            if (stage == "runtime" && (cause is FileNotFoundException or DirectoryNotFoundException))
                return (T("缺少运行环境文件", "Runtime package files missing"), reinstall);
            if (cause is FileNotFoundException or DirectoryNotFoundException || code is 2 or 3 ||
                Has("ModuleNotFoundError", "FileNotFoundError", "can't open file"))
                return (T("找不到模型所需的文件", "Required model files missing"),
                    T("检查安全软件的隔离记录。缓存缺失时，退出游戏，将 SpireCoach 中名称为 64 个字符的运行环境文件夹改名备份，再启动。模组文件缺失时，请重装对应版本。",
                        "Check quarantine history. For missing cache files, exit and rename the 64-character hash folder inside SpireCoach to rebuild it. For missing mod files, reinstall."));
            if (Has("SchemaError", "invalid observation", "catalog vocabulary"))
                return (T("模型无法读取当前局面或卡牌数据", "Incompatible game or card data"),
                    T("核对游戏与模组版本。暂时停用新增角色或卡牌的模组后重试。", "Check game and mod versions. Retry without extra character or card mods."));
            if (Has("0xC000001D"))
                return Feedback(T("处理器可能不支持模型所用的指令", "Possible unsupported CPU instruction"),
                    T("请附上 CPU 型号。", "Include the CPU model."));
            if (stage=="screen")
                return Feedback(T("当前界面或操作异常","Game screen or action failed"),
                    T("请暂停接管，手动操作并记录触发步骤和同时启用的模组。",
                      "Pause control, play manually and note the steps and enabled mods."));
            if (cause is EndOfStreamException || Has("Exit code", "Worker exited", "broken pipe"))
                return Feedback(T("模型进程退出，原因尚未确定", "Worker exited, cause unknown"), fallback);
            return Feedback(T("此步骤失败，原因尚未确定", "This step failed, cause unknown"), fallback);
        }

        var (problem, remedy) = Diagnose();
        if (needsFeedback)
            remedy += "\n"+T("请复制完整报错反馈给作者。发送前请检查个人信息。",
                "Copy the full error for the author. Review personal details before sharing.");
        string report = $"AlphaDefectAdvisor {mod} · STS2 {game}\n{RuntimeInformation.OSDescription} · {RuntimeInformation.ProcessArchitecture}\n" +
            $"{role} · {family} · {step}\n{problem}\n{remedy}\n{error}\n{detail}";
        if(detail.Contains("[Local checks]")){
            string checks=detail[(detail.IndexOf("[Local checks]",StringComparison.Ordinal))..];
            string summary=string.Join(" · ",new[]{"profile-cache","local-cache","runtime-pack","checkpoint","VC-x64","python/numpy/torch"}
                .Where(k=>checks.Contains(k+" OK")||checks.Contains(k+" FAILED"))
                .Select(k=>k.Replace("profile-cache",T("主缓存","Cache")).Replace("local-cache",T("备用缓存","Fallback")).Replace("runtime-pack",T("运行包","Pack")).Replace("checkpoint",T("权重","Weights")).Replace("python/numpy/torch","Python")+
                    (checks.Contains(k+" FAILED")?T("异常"," failed"):T("正常"," OK"))));
            if(checks.Contains("VC-x64 FAILED") && checks.Contains("python/numpy/torch OK"))
                summary=summary.Replace("VC-x64异常","VC 版本待核对，推理库可加载").Replace("VC-x64 failed","VC version needs checking, imports passed");
            remedy+="\n"+T("本机自检  ","Local checks  ")+summary;
            string reason=Redact(cause.Message.Split((char)10)[0]).Trim();
            if(reason.Length>140)reason=reason[..140]+"…";
            if (!cancelled && !repairFailed && !Has("profile-cache FAILED","local-cache FAILED")) remedy+="\n"+T("原始错误  ","Error  ")+reason;
        }
        return new(step, problem, remedy, Redact(report.TrimEnd())) { Original=report.TrimEnd(), NeedsFeedback=needsFeedback };
    }

    internal static string Redact(string text)
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (home.Length > 3) {
            foreach (var path in new[] { home, home.Replace("\\", "\\\\"), home.Replace('\\', '/') })
                text = text.Replace(path, "/USER", StringComparison.OrdinalIgnoreCase);
        }
        // Preserve traceback line numbers and library names, but strip absolute directories,
        // including backslash-escaped Python paths and paths containing spaces.
        return Regex.Replace(text, @"(?i)(?:[a-z]:[\\/]|\\\\|(?<![\w:/])/)[^""'\r\n<>|]*", match => {
            string value = match.Value;
            var file = Regex.Match(value, @"(?i)[^\\/\s:""']+\.(?:py|cs|dll|exe|pt|pack|sha256|json|pyd|so|dylib)\b(?=[^\\/]*$)");
            return file.Success ? "[…]/" + value[file.Index..] : "[…]";
        });
    }
}
