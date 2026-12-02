using System.Runtime.Loader;
using MegaCrit.Sts2.Core.Debug;
using MegaCrit.Sts2.Core.Modding;

namespace AlphaDefectWorkshop;

[ModInitializer(nameof(Initialize))]
public static class WorkshopLoader
{
    public static void Initialize()
    {
        var version = ReleaseInfoManager.Instance.ReleaseInfo?.Version?.TrimStart('v', 'V');
        var adapter = version == "0.111.1" ? "0.111.1" : "0.114.0";
        var loader = typeof(WorkshopLoader).Assembly;
        var directory = Path.GetDirectoryName(loader.Location)!;
        var path = Path.Combine(directory, $"AlphaDefectAdvisor-{adapter}.bin");
        var assembly = AssemblyLoadContext.GetLoadContext(loader)!.LoadFromAssemblyPath(path);
        Console.WriteLine($"[AlphaDefectAdvisor] Game {version}, loading adapter {adapter}");
        var advisor = assembly.GetType("AlphaDefectAdvisor.Advisor", throwOnError: true)!;
        advisor.GetMethod("InitializeWorkshop", Type.EmptyTypes)!.CreateDelegate<Action>()();
    }
}
