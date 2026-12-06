# Exercise the real Harmony overloads without starting the game.
param([Parameter(Mandatory)][string]$GameDir,[Parameter(Mandatory)][string]$Adapter,
      [string]$Dotnet='dotnet')
$ErrorActionPreference='Stop'
$dir=Join-Path ([IO.Path]::GetTempPath()) ('advisor-prompt-'+[guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory $dir|Out-Null
@'
<Project Sdk="Microsoft.NET.Sdk">
<PropertyGroup><TargetFramework>net9.0</TargetFramework><OutputType>Exe</OutputType><ImplicitUsings>enable</ImplicitUsings></PropertyGroup>
<ItemGroup>
<Reference Include="sts2;GodotSharp;0Harmony;MonoMod.Backports;MonoMod.ILHelpers"><HintPath>$(GameDir)/%(Identity).dll</HintPath></Reference>
</ItemGroup>
</Project>
'@ | Set-Content "$dir/test.csproj"
@'
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;

static class Program {
    static readonly TaskCompletionSource<IEnumerable<CardModel>> wait = new();
    // Simulate the model stack changing before the command returns its task.
    static bool Stub(PlayerChoiceContext context, ref Task<IEnumerable<CardModel>> __result) {
        context.PopModel(context.LastInvolvedModel);
        __result=wait.Task;
        return false;
    }
    static object Blank(Type t)=>RuntimeHelpers.GetUninitializedObject(t);
    static void Main(string[] args) {
        var mod=Assembly.LoadFrom(args[0]);
        var patch=mod.GetType("AlphaDefectAdvisor.Screens+SelectionSource",true);
        var h=new Harmony("qa.selection");
        var patched=h.CreateClassProcessor(patch).Patch();
        var context=(PlayerChoiceContext)Blank(typeof(PlayerChoiceContext).Assembly.GetType(
            "MegaCrit.Sts2.Core.GameActions.Multiplayer.GameActionPlayerChoiceContext",true));
        var card=(Headbutt)Blank(typeof(Headbutt));
        var me=(Player)Blank(typeof(Player));
        var ally=(Player)Blank(typeof(Player));
        var current=AccessTools.Method(patch,"Current");
        object Read(Player who,string mode="FromCombatPile")=>current.Invoke(null,new object[]{who,mode});
        var cmd=typeof(CardSelectCmd).GetMethods().Single(m=>m.Name=="FromCombatPile" && m.GetParameters().Length==4);
        h.Patch(cmd,prefix:new HarmonyMethod(typeof(Program),nameof(Stub)){priority=Priority.Last});
        context.PushModel(card);
        var task=CardSelectCmd.FromCombatPile(context,null,me,default);
        if(!ReferenceEquals(Read(me),card) || Read(ally)!=null || Read(me,"FromHand")!=null)
            throw new Exception("Incorrect source, player or prompt isolation");
        wait.SetResult(Array.Empty<CardModel>());
        if(Read(me)!=null)throw new Exception("Stale source");
        Console.WriteLine($"PASS {patched.Count} patched methods, Headbutt pile source, player and selection isolation, completion");
    }
}
'@ | Set-Content "$dir/Program.cs"
& $Dotnet run --project "$dir/test.csproj" "-p:GameDir=$GameDir" -- (Resolve-Path $Adapter).Path
if($LASTEXITCODE){throw 'Selection source regression failed'}
