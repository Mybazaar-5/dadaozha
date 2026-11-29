using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using BazaarGameClient.Domain.Cards;
using BazaarGameClient.Domain.Hints;
using BazaarGameClient.Domain.Models;
using BazaarGameClient.Domain.Models.Cards;
using BazaarGameShared.Domain.Cards;
using BazaarGameShared.Domain.Cards.Enchantments;
using BazaarGameShared.Domain.Cards.Interfaces;
using BazaarGameShared.Domain.Cards.Item;
using BazaarGameShared.Domain.Cards.Skill;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;
using Xunit.Abstractions;

namespace BazaarCore.Tests;

/// <summary>
/// 专项质量门禁回归测试（零 .csproj 侵入）：
///   1. 内存加载实机 Coffee.SoftMaskForUGUI.dll 与 TheBazaarRuntime.dll 执行 BazaarPerfPreloader 补丁，
///      逐方法验证全部 14 个改写方法的 IL 指令、CFG 求值栈平衡、分支目标与元数据 Token 合法性及幂等性；
///   2. 直读单一权威官方卡牌库（dist/data/GameData.db）构造随机复杂盘面（含小/中/大物品、技能、附魔、手牌/仓库、商店拖拽态），
///      对原版 BazaarGameClient.dll::HintService.ListHints 与优化版 VanillaRuntimeHotpathPatches.ListHintsOptimized
///      执行 100% 顺序与集合全量对拍及 GC 分配对比。
/// </summary>
[Collection("GlobalStaticState")]
public sealed class PreloaderAndHintParityTests
{
    private readonly ITestOutputHelper _output;

    private static readonly object ResolverLock = new();
    private static bool _defaultAlcResolverInstalled;
    private static string? _resolvedManagedDir;
    private static string? _resolvedBepInExCoreDir;

    public PreloaderAndHintParityTests(ITestOutputHelper output)
    {
        _output = output;
    }

    // ── 路径发现辅助 ────────────────────────────────────────────────────────

    private static string FindRepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        for (int i = 0; i < 10 && !string.IsNullOrEmpty(dir); i++)
        {
            if (File.Exists(Path.Combine(dir, "Bazaar.sln")))
                return dir;
            dir = Directory.GetParent(dir)?.FullName;
        }
        throw new DirectoryNotFoundException("未能从 AppContext.BaseDirectory 向上定位 Bazaar.sln 仓库根目录。");
    }

    private static string? FindRealManagedDir(string repoRoot)
    {
        string? envDir = Environment.GetEnvironmentVariable("THE_BAZAAR_MANAGED");
        string[] candidates =
        {
            envDir ?? string.Empty,
            @"<THE_BAZAAR_GAME_DIR>\TheBazaar_Data\Managed",
            @"C:\Program Files (x86)\Steam\steamapps\common\The Bazaar\TheBazaar_Data\Managed",
            @"<THE_BAZAAR_GAME_DIR>\TheBazaar_Data\Managed",
            Path.Combine(repoRoot, "ext", "Managed"),
        };

        foreach (string c in candidates)
        {
            if (string.IsNullOrWhiteSpace(c)) continue;
            if (File.Exists(Path.Combine(c, "TheBazaarRuntime.dll")) &&
                File.Exists(Path.Combine(c, "Coffee.SoftMaskForUGUI.dll")))
            {
                return c;
            }
        }
        return null;
    }

    private static string FindBepInExCoreDir(string repoRoot)
    {
        string[] candidates =
        {
            Path.Combine(repoRoot, "ext", "bepinex", "extracted", "BepInEx", "core"),
            Path.Combine(repoRoot, "ext", "bepinex", "BepInEx", "core"),
        };
        foreach (string c in candidates)
        {
            if (File.Exists(Path.Combine(c, "Mono.Cecil.dll")) &&
                File.Exists(Path.Combine(c, "BepInEx.dll")))
            {
                return c;
            }
        }
        throw new DirectoryNotFoundException("未找到 ext/bepinex/.../BepInEx/core（缺少 Mono.Cecil.dll / BepInEx.dll）。");
    }

    private static string FindBuildArtifact(string repoRoot, string relativeRelease, string relativeDebug)
    {
        string rel = Path.Combine(repoRoot, relativeRelease);
        if (File.Exists(rel)) return rel;
        string dbg = Path.Combine(repoRoot, relativeDebug);
        if (File.Exists(dbg)) return dbg;
        throw new FileNotFoundException($"未找到编译产物：{rel}（请先执行 dotnet build Bazaar.sln -c Release）。");
    }

    // ── Test 01：实机 DLL 内存 Preloader IL / 栈平衡 / Token / 幂等性验证 ─────

    private sealed class PreloaderTestLoadContext : AssemblyLoadContext
    {
        private readonly string[] _probeDirs;

        public PreloaderTestLoadContext(params string[] probeDirs)
            : base("PreloaderVerifyAlc", isCollectible: true)
        {
            _probeDirs = probeDirs;
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            string dllName = assemblyName.Name + ".dll";
            foreach (string dir in _probeDirs)
            {
                if (string.IsNullOrWhiteSpace(dir)) continue;
                string candidate = Path.Combine(dir, dllName);
                if (File.Exists(candidate))
                {
                    return LoadFromAssemblyPath(candidate);
                }
            }
            return null;
        }
    }

    [Fact]
    public void Test01_Preloader_RealGameDlls_InMemoryPatch_StackBalance_Tokens_Idempotency()
    {
        string repoRoot = FindRepoRoot();
        string? managedDir = FindRealManagedDir(repoRoot);
        if (managedDir == null)
        {
            _output.WriteLine("[SKIP] 本机未检测到实机 TheBazaarRuntime.dll / Coffee.SoftMaskForUGUI.dll，跳过实机 IL 验证。");
            return;
        }

        string bepCoreDir = FindBepInExCoreDir(repoRoot);
        string preloaderDll = FindBuildArtifact(
            repoRoot,
            Path.Combine("src", "BazaarPerfPreloader", "bin", "Release", "netstandard2.1", "BazaarPerfPreloader.dll"),
            Path.Combine("src", "BazaarPerfPreloader", "bin", "Debug", "netstandard2.1", "BazaarPerfPreloader.dll"));

        var alc = new PreloaderTestLoadContext(bepCoreDir, Path.GetDirectoryName(preloaderDll)!);
        try
        {
            Assembly cecilAsm = alc.LoadFromAssemblyPath(Path.Combine(bepCoreDir, "Mono.Cecil.dll"));
            Assembly preloaderAsm = alc.LoadFromAssemblyPath(preloaderDll);

            Type patcherType = preloaderAsm.GetType("BazaarPerfPreloader.PreloaderPatcher", throwOnError: true)!;
            MethodInfo patchAssemblyMi = patcherType.GetMethod("PatchAssembly", BindingFlags.Public | BindingFlags.Static)!;
            Assert.NotNull(patchAssemblyMi);

            Type asmDefType = cecilAsm.GetType("Mono.Cecil.AssemblyDefinition", throwOnError: true)!;
            Type readerParamsType = cecilAsm.GetType("Mono.Cecil.ReaderParameters", throwOnError: true)!;
            Type resolverType = cecilAsm.GetType("Mono.Cecil.DefaultAssemblyResolver", throwOnError: true)!;
            MethodInfo readAsmFromPath = asmDefType.GetMethod("ReadAssembly", new[] { typeof(string), readerParamsType })!;
            MethodInfo readAsmFromStream = asmDefType.GetMethod("ReadAssembly", new[] { typeof(Stream), readerParamsType })!;

            object CreateReaderParams()
            {
                object resolver = Activator.CreateInstance(resolverType)!;
                resolverType.GetMethod("AddSearchDirectory", new[] { typeof(string) })!.Invoke(resolver, new object[] { managedDir });
                object rp = Activator.CreateInstance(readerParamsType)!;
                readerParamsType.GetProperty("AssemblyResolver")!.SetValue(rp, resolver);
                readerParamsType.GetProperty("ReadWrite")!.SetValue(rp, false);
                return rp;
            }

            var logs = new List<string>();
            var warns = new List<string>();
            Action<string> logInfo = m => logs.Add(m);
            Action<string> logWarn = m => warns.Add(m);

            // 1. 改写 Coffee.SoftMaskForUGUI.dll
            string softMaskPath = Path.Combine(managedDir, "Coffee.SoftMaskForUGUI.dll");
            using var softMaskAsm = (IDisposable)readAsmFromPath.Invoke(null, new[] { softMaskPath, CreateReaderParams() })!;
            int softMaskBits = (int)patchAssemblyMi.Invoke(null, new object[] { softMaskAsm, logInfo, logWarn })!;
            Assert.Equal(0x01, softMaskBits);

            // 幂等性校验：二次执行必须返回 0
            int softMaskSecondBits = (int)patchAssemblyMi.Invoke(null, new object[] { softMaskAsm, logInfo, logWarn })!;
            Assert.Equal(0, softMaskSecondBits);

            // 2. 改写 TheBazaarRuntime.dll
            string runtimePath = Path.Combine(managedDir, "TheBazaarRuntime.dll");
            using var runtimeAsm = (IDisposable)readAsmFromPath.Invoke(null, new[] { runtimePath, CreateReaderParams() })!;
            int runtimeBits = (int)patchAssemblyMi.Invoke(null, new object[] { runtimeAsm, logInfo, logWarn })!;
            Assert.Equal(0x7E, runtimeBits);
            Assert.Equal(0x7F, softMaskBits | runtimeBits);

            // 幂等性校验
            int runtimeSecondBits = (int)patchAssemblyMi.Invoke(null, new object[] { runtimeAsm, logInfo, logWarn })!;
            Assert.Equal(0, runtimeSecondBits);

            // 3. 写入 MemoryStream 再重新读取（校验完整 PE/元数据编码回环）
            using var softMaskMs = new MemoryStream();
            asmDefType.GetMethod("Write", new[] { typeof(Stream) })!.Invoke(softMaskAsm, new object[] { softMaskMs });
            softMaskMs.Position = 0;

            using var runtimeMs = new MemoryStream();
            asmDefType.GetMethod("Write", new[] { typeof(Stream) })!.Invoke(runtimeAsm, new object[] { runtimeMs });
            runtimeMs.Position = 0;

            using var softMaskReloaded = (IDisposable)readAsmFromStream.Invoke(null, new[] { softMaskMs, CreateReaderParams() })!;
            using var runtimeReloaded = (IDisposable)readAsmFromStream.Invoke(null, new[] { runtimeMs, CreateReaderParams() })!;

            // 4. 校验 Marker 常量、注入字段与 visibleCardGems 可见性
            VerifyMarker(softMaskReloaded, expectedVersion: 1, expectedMask: 0x01);
            VerifyMarker(runtimeReloaded, expectedVersion: 1, expectedMask: 0x7E);

            VerifyInjectedField(runtimeReloaded, "ItemController", "__bzPerfHoverDisplaced", "System.Boolean");
            VerifyInjectedField(runtimeReloaded, "ItemController", "__bzPerfLastHintSection", "System.Int32");
            VerifyInjectedField(runtimeReloaded, "ItemController", "__bzPerfLastHintSocket", "System.Int32");
            VerifyInjectedField(runtimeReloaded, "ItemController", "__bzPerfLastHintFrame", "System.Int32");
            VerifyInjectedField(runtimeReloaded, "TheBazaar.Game.CardFrames.ItemVisualsController", "__bzPerfLastEnchantment", "System.Int32");
            VerifyInjectedField(runtimeReloaded, "BoardManager", "__bzPerfTournamentSmChecked", "System.Boolean");
            VerifyInjectedField(runtimeReloaded, "UnityEngine.UI.Extensions.UIParticleSystem", "__bzPerfWasNonEmpty", "System.Boolean");

            // 校验 CardGemGroupBase.visibleCardGems 已放宽至 protected internal (FamORAssem)
            object gemBaseType = FindCecilType(runtimeReloaded, "TheBazaar.CardGemGroupBase");
            object visibleField = FindCecilField(gemBaseType, "visibleCardGems");
            bool isFamOrAssem = (bool)visibleField.GetType().GetProperty("IsFamilyOrAssembly")!.GetValue(visibleField)!;
            Assert.True(isFamOrAssem, "CardGemGroupBase.visibleCardGems 应放宽为 FamORAssem 以避免 FieldAccessException。");

            // 5. 逐方法 CFG 求值栈平衡、分支合法性与元数据 Token 解析全量校验
            var targets = new (object Asm, string TypeFullName, string MethodName)[]
            {
                (softMaskReloaded, "Coffee.UISoftMask.SoftMask", "IsRaycastLocationValid"),
                (runtimeReloaded, "TheBazaar.Rendering.PostProcessing.GaussianBlurRenderFeature", "AddRenderPasses"),
                (runtimeReloaded, "TheBazaar.Rendering.PostProcessing.GaussianBlurRenderFeature", "SetupRenderPasses"),
                (runtimeReloaded, "UnityEngine.UI.Extensions.UIParticleSystem", "Update"),
                (runtimeReloaded, "UnityEngine.UI.Extensions.UIParticleSystem", "LateUpdate"),
                (runtimeReloaded, "BoardManager", "get_IsTournamentBoardActionLocked"),
                (runtimeReloaded, "BoardManager", "OnTournamentSpectateStarted"),
                (runtimeReloaded, "ItemController", "OnCardAttributeChanged"),
                (runtimeReloaded, "ItemController", "__bzPerfGetGemKind"),
                (runtimeReloaded, "TheBazaar.Game.CardFrames.ItemVisualsController", "ShowEnchantment"),
                (runtimeReloaded, "TheBazaar.Game.CardFrames.ItemVisualsController", "SetCardFrameMaterial"),
                (runtimeReloaded, "TheBazaar.Game.CardFrames.ItemVisualsController", "ClearEnchantmentKeywords"),
                (runtimeReloaded, "TheBazaar.Game.CardFrames.ItemVisualsController", "Cleanup"),
            };

            int verifiedMethodCount = 0;
            var allErrors = new List<string>();
            foreach (var (asmObj, typeName, methodName) in targets)
            {
                object typeDef = FindCecilType(asmObj, typeName);
                IEnumerable methods = (IEnumerable)typeDef.GetType().GetProperty("Methods")!.GetValue(typeDef)!;
                int matchedHere = 0;
                foreach (object m in methods)
                {
                    string mName = (string)m.GetType().GetProperty("Name")!.GetValue(m)!;
                    if (!string.Equals(mName, methodName, StringComparison.Ordinal)) continue;
                    matchedHere++;
                    verifiedMethodCount++;
                    VerifyMethodIlAndStack(m, $"{typeName}.{methodName}", allErrors);
                }
                Assert.True(matchedHere > 0, $"未在目标类型中找到已改写方法：{typeName}.{methodName}");
            }

            Assert.True(verifiedMethodCount >= 13, $"已校验方法数异常偏低：{verifiedMethodCount}");
            Assert.True(allErrors.Count == 0, "IL/栈平衡/Token 校验失败:\n" + string.Join("\n", allErrors));

            _output.WriteLine(
                $"[Preloader IL Gate PASS] SoftMask=0x{softMaskBits:X2}, TheBazaarRuntime=0x{runtimeBits:X2}, " +
                $"Combined=0x{softMaskBits | runtimeBits:X2}, VerifiedMethods={verifiedMethodCount}, RoundTripBytes={softMaskMs.Length + runtimeMs.Length:N0}");
        }
        finally
        {
            alc.Unload();
        }
    }

    private static object FindCecilType(object asmDef, string fullName)
    {
        object mainModule = asmDef.GetType().GetProperty("MainModule")!.GetValue(asmDef)!;
        object? t = mainModule.GetType().GetMethod("GetType", new[] { typeof(string) })!.Invoke(mainModule, new object[] { fullName });
        Assert.True(t != null, $"未找到 Cecil 类型：{fullName}");
        return t!;
    }

    private static object FindCecilField(object typeDef, string fieldName)
    {
        IEnumerable fields = (IEnumerable)typeDef.GetType().GetProperty("Fields")!.GetValue(typeDef)!;
        foreach (object f in fields)
        {
            string name = (string)f.GetType().GetProperty("Name")!.GetValue(f)!;
            if (string.Equals(name, fieldName, StringComparison.Ordinal))
                return f;
        }
        throw new Xunit.Sdk.XunitException($"未在类型 {typeDef} 中找到字段 {fieldName}。");
    }

    private static void VerifyMarker(object asmDef, int expectedVersion, int expectedMask)
    {
        object markerType = FindCecilType(asmDef, "__BazaarPerfPreloaderMarker");
        object verField = FindCecilField(markerType, "Version");
        object maskField = FindCecilField(markerType, "PatchedMask");
        Assert.Equal(expectedVersion, Convert.ToInt32(verField.GetType().GetProperty("Constant")!.GetValue(verField)));
        Assert.Equal(expectedMask, Convert.ToInt32(maskField.GetType().GetProperty("Constant")!.GetValue(maskField)));
    }

    private static void VerifyInjectedField(object asmDef, string typeFullName, string fieldName, string expectedTypeFullName)
    {
        object typeDef = FindCecilType(asmDef, typeFullName);
        object fieldDef = FindCecilField(typeDef, fieldName);
        object fieldType = fieldDef.GetType().GetProperty("FieldType")!.GetValue(fieldDef)!;
        string actualType = (string)fieldType.GetType().GetProperty("FullName")!.GetValue(fieldType)!;
        Assert.Equal(expectedTypeFullName, actualType);
    }

    /// <summary>
    /// 使用反射驱动 Cecil IL 校验器：
    /// 1) 所有分支指令的目标必须属于当前方法指令集；
    /// 2) 所有 TypeReference/MethodReference/FieldReference 操作数必须可成功 Resolve()；
    /// 3) 完整工作表 CFG 求值栈深度模拟（含异常处理器入口）确认零负栈、零汇合冲突且 ret 深度合法。
    /// </summary>
    private static void VerifyMethodIlAndStack(object methodDef, string label, List<string> errors)
    {
        bool hasBody = (bool)methodDef.GetType().GetProperty("HasBody")!.GetValue(methodDef)!;
        if (!hasBody)
        {
            errors.Add($"{label}: HasBody == false");
            return;
        }

        object body = methodDef.GetType().GetProperty("Body")!.GetValue(methodDef)!;
        IList insList = (IList)body.GetType().GetProperty("Instructions")!.GetValue(body)!;
        if (insList.Count == 0)
        {
            errors.Add($"{label}: Instructions is empty");
            return;
        }

        var indexByIns = new Dictionary<object, int>(insList.Count);
        for (int i = 0; i < insList.Count; i++)
            indexByIns[insList[i]!] = i;

        object returnType = methodDef.GetType().GetProperty("ReturnType")!.GetValue(methodDef)!;
        string retTypeName = (string)returnType.GetType().GetProperty("FullName")!.GetValue(returnType)!;
        bool returnsVoid = string.Equals(retTypeName, "System.Void", StringComparison.Ordinal);

        // 1. Token 解析与分支目标合法性检查
        for (int i = 0; i < insList.Count; i++)
        {
            object ins = insList[i]!;
            object? operand = ins.GetType().GetProperty("Operand")!.GetValue(ins);
            if (operand == null) continue;

            string opTypeName = operand.GetType().FullName ?? string.Empty;
            if (opTypeName == "Mono.Cecil.Cil.Instruction")
            {
                if (!indexByIns.ContainsKey(operand))
                    errors.Add($"{label} IL#{i}: branch target not in method body");
            }
            else if (operand is Array arr && opTypeName == "Mono.Cecil.Cil.Instruction[]")
            {
                foreach (object? tgt in arr)
                {
                    if (tgt == null || !indexByIns.ContainsKey(tgt))
                        errors.Add($"{label} IL#{i}: switch target not in method body");
                }
            }
            else if (opTypeName.StartsWith("Mono.Cecil.", StringComparison.Ordinal) &&
                     (opTypeName.EndsWith("Reference", StringComparison.Ordinal) || opTypeName.EndsWith("Instance", StringComparison.Ordinal)))
            {
                MethodInfo? resolveMi = operand.GetType().GetMethod("Resolve", Type.EmptyTypes);
                if (resolveMi != null)
                {
                    object? resolved = resolveMi.Invoke(operand, null);
                    if (resolved == null)
                        errors.Add($"{label} IL#{i}: unresolved metadata token {operand}");
                }
            }
        }

        // 2. CFG 工作表求值栈深度验证
        int[] depthAt = new int[insList.Count];
        Array.Fill(depthAt, int.MinValue);
        var queue = new Queue<int>();

        void Enqueue(int idx, int depth, string from)
        {
            if (idx < 0 || idx >= insList.Count)
            {
                errors.Add($"{label}: invalid target index {idx} from {from}");
                return;
            }
            if (depth < 0)
            {
                errors.Add($"{label}: negative stack depth {depth} at IL#{idx} from {from}");
                return;
            }
            if (depthAt[idx] == int.MinValue)
            {
                depthAt[idx] = depth;
                queue.Enqueue(idx);
            }
            else if (depthAt[idx] != depth)
            {
                errors.Add($"{label}: stack depth mismatch at IL#{idx}: {depthAt[idx]} vs {depth} (from {from})");
            }
        }

        Enqueue(0, 0, "entry");

        IList handlers = (IList)body.GetType().GetProperty("ExceptionHandlers")!.GetValue(body)!;
        foreach (object eh in handlers)
        {
            object? handlerStart = eh.GetType().GetProperty("HandlerStart")!.GetValue(eh);
            string hType = eh.GetType().GetProperty("HandlerType")!.GetValue(eh)!.ToString()!;
            if (handlerStart != null && indexByIns.TryGetValue(handlerStart, out int hIdx))
            {
                int initDepth = (hType == "Catch" || hType == "Filter") ? 1 : 0;
                Enqueue(hIdx, initDepth, "eh:" + hType);
            }
            object? filterStart = eh.GetType().GetProperty("FilterStart")!.GetValue(eh);
            if (filterStart != null && indexByIns.TryGetValue(filterStart, out int fIdx))
            {
                Enqueue(fIdx, 1, "eh:FilterStart");
            }
        }

        int maxObserved = 0;
        while (queue.Count > 0)
        {
            int idx = queue.Dequeue();
            int curDepth = depthAt[idx];
            if (curDepth > maxObserved) maxObserved = curDepth;

            object ins = insList[idx]!;
            object opcode = ins.GetType().GetProperty("OpCode")!.GetValue(ins)!;
            string codeName = opcode.GetType().GetProperty("Code")!.GetValue(opcode)!.ToString()!;
            string flowControl = opcode.GetType().GetProperty("FlowControl")!.GetValue(opcode)!.ToString()!;
            string popBeh = opcode.GetType().GetProperty("StackBehaviourPop")!.GetValue(opcode)!.ToString()!;
            string pushBeh = opcode.GetType().GetProperty("StackBehaviourPush")!.GetValue(opcode)!.ToString()!;
            object? operand = ins.GetType().GetProperty("Operand")!.GetValue(ins);

            int pop = ComputeStackPop(popBeh, codeName, operand, returnsVoid);
            int push = ComputeStackPush(pushBeh, codeName, operand);

            if (pop == int.MaxValue)
            {
                // PopAll (leave / leave.s) 清空当前求值栈
                curDepth = 0;
            }
            else
            {
                curDepth -= pop;
                if (curDepth < 0)
                {
                    errors.Add($"{label}: stack underflow at IL#{idx} ({codeName}), depth={curDepth}");
                    continue;
                }
                curDepth += push;
                if (curDepth > maxObserved) maxObserved = curDepth;
            }

            if (flowControl == "Return")
            {
                if (codeName == "Ret" && curDepth != 0)
                    errors.Add($"{label}: non-zero stack depth {curDepth} after ret at IL#{idx}");
                continue;
            }
            if (flowControl == "Throw")
                continue;

            if (flowControl == "Branch")
            {
                if (operand != null && indexByIns.TryGetValue(operand, out int tIdx))
                    Enqueue(tIdx, curDepth, $"br@{idx}");
                continue;
            }

            if (flowControl == "Cond_Branch")
            {
                if (operand is Array swArr)
                {
                    foreach (object? tgt in swArr)
                    {
                        if (tgt != null && indexByIns.TryGetValue(tgt, out int sIdx))
                            Enqueue(sIdx, curDepth, $"sw@{idx}");
                    }
                }
                else if (operand != null && indexByIns.TryGetValue(operand, out int tIdx))
                {
                    Enqueue(tIdx, curDepth, $"cbr@{idx}");
                }
                if (idx + 1 < insList.Count)
                    Enqueue(idx + 1, curDepth, $"fall@{idx}");
                continue;
            }

            if (idx + 1 < insList.Count)
                Enqueue(idx + 1, curDepth, $"next@{idx}");
        }

        int maxStackSize = (int)body.GetType().GetProperty("MaxStackSize")!.GetValue(body)!;
        if (maxStackSize < maxObserved)
        {
            errors.Add($"{label}: MaxStackSize ({maxStackSize}) < observed ({maxObserved})");
        }
    }

    private static int ComputeStackPop(string popBeh, string codeName, object? operand, bool methodReturnsVoid)
    {
        return popBeh switch
        {
            "Pop0" => 0,
            "Pop1" or "Popi" or "Popref" => 1,
            "Pop1_pop1" or "Popi_pop1" or "Popi_popi" or "Popi_popi8" or "Popi_popr4" or "Popi_popr8" or "Popref_pop1" or "Popref_popi" => 2,
            "Popi_popi_popi" or "Popref_popi_popi" or "Popref_popi_popi8" or "Popref_popi_popr4" or "Popref_popi_popr8" or "Popref_popi_popref" => 3,
            "PopAll" => int.MaxValue,
            "Varpop" => ComputeVarPop(codeName, operand, methodReturnsVoid),
            _ => 0,
        };
    }

    private static int ComputeVarPop(string codeName, object? operand, bool methodReturnsVoid)
    {
        if (codeName == "Ret") return methodReturnsVoid ? 0 : 1;
        if (operand == null) return 0;

        IList? parameters = operand.GetType().GetProperty("Parameters")?.GetValue(operand) as IList;
        int count = parameters?.Count ?? 0;
        bool hasThis = operand.GetType().GetProperty("HasThis")?.GetValue(operand) is bool ht && ht;
        if (hasThis && codeName != "Newobj")
            count++;
        if (codeName == "Calli")
            count++;
        return count;
    }

    private static int ComputeStackPush(string pushBeh, string codeName, object? operand)
    {
        return pushBeh switch
        {
            "Push0" => 0,
            "Push1" or "Pushi" or "Pushi8" or "Pushr4" or "Pushr8" or "Pushref" => 1,
            "Push1_push1" => 2,
            "Varpush" => ComputeVarPush(codeName, operand),
            _ => 0,
        };
    }

    private static int ComputeVarPush(string codeName, object? operand)
    {
        if (codeName == "Newobj") return 1;
        if (operand == null) return 0;
        object? retType = operand.GetType().GetProperty("ReturnType")?.GetValue(operand);
        string? retName = retType?.GetType().GetProperty("FullName")?.GetValue(retType) as string;
        return string.Equals(retName, "System.Void", StringComparison.Ordinal) ? 0 : 1;
    }

    // ── Test 02：HintService 原版 vs 优化版随机复杂盘面 100% 等价对拍 ─────────

    private static Func<Card, IEnumerable<Card>, Run, EContainerSocketId?, EInventorySection?, List<Hint>> LoadListHintsOptimizedDelegate(
        string repoRoot, string? managedDir)
    {
        string bepCoreDir = FindBepInExCoreDir(repoRoot);
        string launcherDll = FindBuildArtifact(
            repoRoot,
            Path.Combine("src", "BazaarLauncher", "bin", "Release", "netstandard2.1", "BazaarLauncher.dll"),
            Path.Combine("src", "BazaarLauncher", "bin", "Debug", "netstandard2.1", "BazaarLauncher.dll"));

        string launcherDir = Path.GetDirectoryName(launcherDll)!;

        lock (ResolverLock)
        {
            _resolvedManagedDir = managedDir;
            _resolvedBepInExCoreDir = bepCoreDir;
            if (!_defaultAlcResolverInstalled)
            {
                AssemblyLoadContext.Default.Resolving += (_, name) =>
                {
                    string dll = name.Name + ".dll";
                    string[] dirs = { launcherDir, _resolvedBepInExCoreDir ?? string.Empty, _resolvedManagedDir ?? string.Empty };
                    foreach (string dir in dirs)
                    {
                        if (string.IsNullOrWhiteSpace(dir)) continue;
                        string path = Path.Combine(dir, dll);
                        if (File.Exists(path))
                        {
                            return AssemblyLoadContext.Default.LoadFromAssemblyPath(path);
                        }
                    }
                    return null;
                };
                _defaultAlcResolverInstalled = true;
            }
        }

        Assembly launcherAsm = AssemblyLoadContext.Default.LoadFromAssemblyPath(launcherDll);
        Type patchesType = launcherAsm.GetType("BazaarLauncher.Modules.VanillaRuntimeHotpathPatches", throwOnError: true)!;
        MethodInfo mi = patchesType.GetMethod(
            "ListHintsOptimized",
            BindingFlags.Public | BindingFlags.Static,
            null,
            new[] { typeof(Card), typeof(IEnumerable<Card>), typeof(Run), typeof(EContainerSocketId?), typeof(EInventorySection?) },
            null)!;
        Assert.NotNull(mi);

        return (Func<Card, IEnumerable<Card>, Run, EContainerSocketId?, EInventorySection?, List<Hint>>)
            Delegate.CreateDelegate(typeof(Func<Card, IEnumerable<Card>, Run, EContainerSocketId?, EInventorySection?, List<Hint>>), mi);
    }

    private static (List<TCardItem> Items, List<TCardSkill> Skills) LoadRealOfficialTemplates(string repoRoot)
    {
        string dbPath = Path.Combine(repoRoot, "dist", "data", "GameData.db");
        Assert.True(File.Exists(dbPath), $"未找到单一权威官方卡牌数据库：{dbPath}");

        var items = new List<TCardItem>(512);
        var skills = new List<TCardSkill>(256);

        var connStr = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString();
        using var conn = new SqliteConnection(connStr);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Data FROM cards";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (reader.IsDBNull(0)) continue;
            string rawJson = reader.GetFieldValue<object>(0) is byte[] bytes
                ? System.Text.Encoding.UTF8.GetString(bytes)
                : reader.GetString(0);
            if (string.IsNullOrWhiteSpace(rawJson)) continue;

            JObject cardObj;
            try { cardObj = JObject.Parse(rawJson); }
            catch { continue; }

            string? typeDisc = (string?)cardObj["$type"];
            if (typeDisc != "TCardItem" && typeDisc != "TCardSkill") continue;

            // 筛选含能力/光环/附魔/前提的丰富真实卡牌，极大提高随机盘面 Hint 覆盖率
            bool hasAbilities = cardObj["Abilities"] is JObject abObj && abObj.Count > 0;
            bool hasAuras = cardObj["Auras"] is JObject auObj && auObj.Count > 0;
            if (!hasAbilities && !hasAuras) continue;

            try
            {
                ITCard? parsed = JsonConvert.DeserializeObject<ITCard>(rawJson, OfficialSharedOracle.OfficialJsonSettings);
                if (parsed is TCardItem it && it.Size is ECardSize.Small or ECardSize.Medium or ECardSize.Large)
                {
                    items.Add(it);
                }
                else if (parsed is TCardSkill sk)
                {
                    skills.Add(sk);
                }
            }
            catch
            {
                // 跳过个别非标准扩展字段卡，其余 1000+ 张官方卡全量纳入
            }
        }

        Assert.True(items.Count >= 100, $"官方 Item 模板加载数量不足：{items.Count}");
        Assert.True(skills.Count >= 50, $"官方 Skill 模板加载数量不足：{skills.Count}");
        return (items, skills);
    }

    private static ItemCard BuildItemCard(TCardItem tpl, string instId, ETier tier, EEnchantmentType? ench, Player? owner)
    {
        var card = new ItemCard
        {
            InstanceId = new InstanceId(instId),
            TemplateId = tpl.Id,
            Template = tpl,
            Type = ECardType.Item,
            Size = tpl.Size,
            Tier = tier,
            Enchantment = ench,
            Owner = owner,
            State = ECardState.Alive,
            Tags = tpl.Tags != null ? new HashSet<ECardTag>(tpl.Tags) : new HashSet<ECardTag>(),
            HiddenTags = tpl.HiddenTags != null ? new HashSet<EHiddenTag>(tpl.HiddenTags) : new HashSet<EHiddenTag>(),
            Heroes = tpl.Heroes != null ? new HashSet<EHero>(tpl.Heroes) : new HashSet<EHero>(),
        };

        if (tpl.Tiers != null && tpl.Tiers.TryGetValue(tier, out var tierData) && tierData?.Attributes != null)
        {
            foreach (var kv in tierData.Attributes)
            {
                card.Attributes[kv.Key] = kv.Value;
            }
        }
        return card;
    }

    private static SkillCard BuildSkillCard(TCardSkill tpl, string instId, ETier tier, Player owner)
    {
        var card = new SkillCard
        {
            InstanceId = new InstanceId(instId),
            TemplateId = tpl.Id,
            Template = tpl,
            Type = ECardType.Skill,
            Size = ECardSize.Small,
            Tier = tier,
            Owner = owner,
            Section = EInventorySection.Hand,
            State = ECardState.Alive,
            Tags = tpl.Tags != null ? new HashSet<ECardTag>(tpl.Tags) : new HashSet<ECardTag>(),
            HiddenTags = tpl.HiddenTags != null ? new HashSet<EHiddenTag>(tpl.HiddenTags) : new HashSet<EHiddenTag>(),
            Heroes = tpl.Heroes != null ? new HashSet<EHero>(tpl.Heroes) : new HashSet<EHero>(),
        };

        if (tpl.Tiers != null && tpl.Tiers.TryGetValue(tier, out var tierData) && tierData?.Attributes != null)
        {
            foreach (var kv in tierData.Attributes)
            {
                card.Attributes[kv.Key] = kv.Value;
            }
        }
        return card;
    }

    private static bool TryPlaceInContainer(CardContainer container, ItemCard item, int startSlot)
    {
        int width = Math.Max(1, (int)item.Size);
        if (startSlot < 0 || startSlot + width > container.Container.Sockets.Length)
            return false;
        for (int k = 0; k < width; k++)
        {
            if (container.Container.Sockets[startSlot + k] != null)
                return false;
        }
        for (int k = 0; k < width; k++)
        {
            container.Container.Sockets[startSlot + k] = item;
        }
        return true;
    }

    [Fact]
    public void Test02_HintService_ListHintsOptimized_100PercentParity_OnRandomizedComplexBoards()
    {
        string repoRoot = FindRepoRoot();
        string? managedDir = FindRealManagedDir(repoRoot);
        var listHintsOptimized = LoadListHintsOptimizedDelegate(repoRoot, managedDir);
        var (itemTemplates, skillTemplates) = LoadRealOfficialTemplates(repoRoot);

        var rng = new Random(20261129);
        ETier[] tiers = { ETier.Bronze, ETier.Silver, ETier.Gold, ETier.Diamond };
        EInventorySection?[] testSections = { EInventorySection.Hand, EInventorySection.Stash, null };

        int totalQueries = 0;
        int nonEmptyQueries = 0;
        int totalHintsMatched = 0;
        int targetHintHits = 0;
        int triggerHintHits = 0;
        int prereqHintHits = 0;

        // 保留最后一局用于微基准
        List<(Card Me, List<Card> AllCards, Run Run, EContainerSocketId? Socket, EInventorySection? Section)> benchSamples = new(256);

        const int boardCount = 40;
        for (int b = 0; b < boardCount; b++)
        {
            var handContainer = new CardContainer();
            var stashContainer = new CardContainer();
            var oppHandContainer = new CardContainer();

            var player = new Player
            {
                CombatantId = ECombatantId.Player,
                Hero = EHero.Vanessa,
                Hand = handContainer,
                Stash = stashContainer,
            };
            var opponent = new Player
            {
                CombatantId = ECombatantId.Opponent,
                Hero = EHero.Pygmalien,
                Hand = oppHandContainer,
            };
            var run = new Run
            {
                Day = (uint)(1 + (b % 10)),
                Hour = (uint)(1 + (b % 6)),
                Player = player,
                Opponent = opponent,
            };

            var allCards = new List<Card>(24);
            var candidateCards = new List<Card>(16);

            EEnchantmentType? PickRandomEnchant(TCardItem tpl)
            {
                if (tpl.Enchantments == null || tpl.Enchantments.Count == 0 || rng.NextDouble() >= 0.45)
                    return null;
                int idx = rng.Next(tpl.Enchantments.Count);
                int cur = 0;
                foreach (var k in tpl.Enchantments.Keys)
                {
                    if (cur++ == idx) return k;
                }
                return null;
            }

            // 填充玩家 Hand（5~8 张，混排小/中/大尺寸）
            int handSlot = 0;
            int handIdx = 0;
            while (handSlot < 10 && handIdx < 8)
            {
                TCardItem tpl = itemTemplates[rng.Next(itemTemplates.Count)];
                int width = Math.Max(1, (int)tpl.Size);
                if (handSlot + width > 10)
                {
                    handSlot++;
                    continue;
                }
                ETier tier = tiers[rng.Next(tiers.Length)];
                var item = BuildItemCard(tpl, $"b{b}_h_{handIdx++}", tier, PickRandomEnchant(tpl), player);
                if (TryPlaceInContainer(handContainer, item, handSlot))
                {
                    allCards.Add(item);
                    candidateCards.Add(item);
                    handSlot += width;
                }
                else
                {
                    handSlot++;
                }
            }
            handContainer.ApplyMetadata(player);

            // 填充玩家 Stash（3~5 张）
            int stashSlot = 0;
            int stashIdx = 0;
            while (stashSlot < 10 && stashIdx < 5)
            {
                TCardItem tpl = itemTemplates[rng.Next(itemTemplates.Count)];
                int width = Math.Max(1, (int)tpl.Size);
                if (stashSlot + width > 10)
                {
                    stashSlot++;
                    continue;
                }
                ETier tier = tiers[rng.Next(tiers.Length)];
                var item = BuildItemCard(tpl, $"b{b}_s_{stashIdx++}", tier, PickRandomEnchant(tpl), player);
                if (TryPlaceInContainer(stashContainer, item, stashSlot))
                {
                    allCards.Add(item);
                    candidateCards.Add(item);
                    stashSlot += width;
                }
                else
                {
                    stashSlot++;
                }
            }
            stashContainer.ApplyMetadata(player);

            // 填充玩家 Skills（4~6 张）
            int skillCount = 4 + (b % 3);
            for (int s = 0; s < skillCount; s++)
            {
                TCardSkill skTpl = skillTemplates[rng.Next(skillTemplates.Count)];
                ETier tier = tiers[rng.Next(tiers.Length)];
                var sk = BuildSkillCard(skTpl, $"b{b}_sk_{s}", tier, player);
                player.Skills.Add(sk);
                allCards.Add(sk);
            }

            // 填充对手 Hand（2 张，验证跨阵营不串扰）
            int oppSlot = 0;
            for (int o = 0; o < 2 && oppSlot < 8; o++)
            {
                TCardItem tpl = itemTemplates[rng.Next(itemTemplates.Count)];
                int width = Math.Max(1, (int)tpl.Size);
                if (oppSlot + width > 10) break;
                var oppItem = BuildItemCard(tpl, $"b{b}_opp_{o}", ETier.Silver, null, opponent);
                if (TryPlaceInContainer(oppHandContainer, oppItem, oppSlot))
                {
                    allCards.Add(oppItem);
                    oppSlot += width;
                }
            }
            oppHandContainer.ApplyMetadata(opponent);

            // 构造 2 张商店未持有拖拽候选卡（Owner == null）
            for (int sh = 0; sh < 2; sh++)
            {
                TCardItem tpl = itemTemplates[rng.Next(itemTemplates.Count)];
                var shopCard = BuildItemCard(tpl, $"b{b}_shop_{sh}", tiers[rng.Next(tiers.Length)], PickRandomEnchant(tpl), owner: null);
                allCards.Add(shopCard);
                candidateCards.Add(shopCard);
            }

            // 对每张候选卡测试多组 (socketId, section) 组合
            foreach (Card me in candidateCards)
            {
                // 选取 4 个代表性槽位 + 1 个 null 槽位
                EContainerSocketId?[] sockets =
                {
                    EContainerSocketId.Socket_0,
                    (EContainerSocketId)rng.Next(1, 5),
                    (EContainerSocketId)rng.Next(5, 9),
                    EContainerSocketId.Socket_9,
                    null,
                };

                for (int si = 0; si < sockets.Length; si++)
                {
                    EContainerSocketId? testSock = sockets[si];
                    EInventorySection? testSec = testSections[(b + si) % testSections.Length];

                    var origOwner = me.Owner;
                    var origSection = me.Section;
                    var origSocket = me.LeftSocketId;

                    List<Hint> expected = HintService.ListHints(me, allCards, run, testSock, testSec).ToList();
                    Assert.Same(origOwner, me.Owner);
                    Assert.Equal(origSection, me.Section);
                    Assert.Equal(origSocket, me.LeftSocketId);

                    List<Hint> actual = listHintsOptimized(me, allCards, run, testSock, testSec);
                    Assert.Same(origOwner, me.Owner);
                    Assert.Equal(origSection, me.Section);
                    Assert.Equal(origSocket, me.LeftSocketId);

                    totalQueries++;
                    if (expected.Count > 0)
                    {
                        nonEmptyQueries++;
                        totalHintsMatched += expected.Count;
                        foreach (Hint h in expected)
                        {
                            if (h.Type == HintType.Target) targetHintHits++;
                            else if (h.Type == HintType.Trigger) triggerHintHits++;
                            else if (h.Type == HintType.Prerequisite) prereqHintHits++;
                        }
                    }

                    // 严格断言数量、每条 (Card.InstanceId, HintType) 及输出顺序 100% 一致
                    if (expected.Count != actual.Count)
                    {
                        Assert.Fail(
                            $"Board={b} Card={me.InstanceId.Value} ({me.Template?.InternalName}) Sock={testSock} Sec={testSec}: " +
                            $"count mismatch expected={expected.Count} actual={actual.Count}\n" +
                            $"Expected: [{string.Join(", ", expected.Select(h => $"{h.Card.InstanceId.Value}:{h.Type}"))}]\n" +
                            $"Actual:   [{string.Join(", ", actual.Select(h => $"{h.Card.InstanceId.Value}:{h.Type}"))}]");
                    }

                    for (int k = 0; k < expected.Count; k++)
                    {
                        if (expected[k].Card.InstanceId.Value != actual[k].Card.InstanceId.Value ||
                            expected[k].Type != actual[k].Type)
                        {
                            Assert.Fail(
                                $"Board={b} Card={me.InstanceId.Value} Sock={testSock} Sec={testSec} index={k}: " +
                                $"expected=({expected[k].Card.InstanceId.Value},{expected[k].Type}) " +
                                $"actual=({actual[k].Card.InstanceId.Value},{actual[k].Type})");
                        }
                    }

                    if (benchSamples.Count < 200 && expected.Count > 0)
                    {
                        benchSamples.Add((me, allCards, run, testSock, testSec));
                    }
                }
            }
        }

        Assert.True(totalQueries >= 1500, $"对拍样本总数偏低：{totalQueries}");
        Assert.True(totalHintsMatched >= 500, $"命中 Hint 总数偏低（测试未充分覆盖）：{totalHintsMatched}");
        Assert.True(targetHintHits > 0 && triggerHintHits > 0,
            $"必须同时覆盖 Target ({targetHintHits}) 与 Trigger ({triggerHintHits}) Hint 分支。");

        // 微基准对比：Vanilla HintService.ListHints vs ListHintsOptimized（单线程计时 + 托管堆分配字节）
        Assert.True(benchSamples.Count >= 50, $"微基准非空样本不足：{benchSamples.Count}");
        const int benchLoops = 10;

        // 预热
        for (int i = 0; i < benchSamples.Count; i++)
        {
            var s = benchSamples[i];
            _ = HintService.ListHints(s.Me, s.AllCards, s.Run, s.Socket, s.Section).ToList();
            _ = listHintsOptimized(s.Me, s.AllCards, s.Run, s.Socket, s.Section);
        }

        long origAllocBefore = GC.GetAllocatedBytesForCurrentThread();
        var swOrig = Stopwatch.StartNew();
        int origSum = 0;
        for (int loop = 0; loop < benchLoops; loop++)
        {
            for (int i = 0; i < benchSamples.Count; i++)
            {
                var s = benchSamples[i];
                origSum += HintService.ListHints(s.Me, s.AllCards, s.Run, s.Socket, s.Section).ToList().Count;
            }
        }
        swOrig.Stop();
        long origAllocBytes = GC.GetAllocatedBytesForCurrentThread() - origAllocBefore;

        long optAllocBefore = GC.GetAllocatedBytesForCurrentThread();
        var swOpt = Stopwatch.StartNew();
        int optSum = 0;
        for (int loop = 0; loop < benchLoops; loop++)
        {
            for (int i = 0; i < benchSamples.Count; i++)
            {
                var s = benchSamples[i];
                optSum += listHintsOptimized(s.Me, s.AllCards, s.Run, s.Socket, s.Section).Count;
            }
        }
        swOpt.Stop();
        long optAllocBytes = GC.GetAllocatedBytesForCurrentThread() - optAllocBefore;

        Assert.Equal(origSum, optSum);

        int totalBenchOps = benchLoops * benchSamples.Count;
        double allocReductionPct = origAllocBytes > 0 ? (1.0 - (double)optAllocBytes / origAllocBytes) * 100.0 : 0.0;
        double speedup = swOpt.Elapsed.TotalMilliseconds > 0 ? swOrig.Elapsed.TotalMilliseconds / swOpt.Elapsed.TotalMilliseconds : 1.0;

        string summary =
            $"[HintService Parity PASS] Boards={boardCount}, Queries={totalQueries}, NonEmpty={nonEmptyQueries}, " +
            $"TotalHints={totalHintsMatched} (Target={targetHintHits}, Trigger={triggerHintHits}, Prereq={prereqHintHits}) | " +
            $"Bench({totalBenchOps} ops): Vanilla={swOrig.Elapsed.TotalMilliseconds:F2}ms ({origAllocBytes / 1024.0:F1} KB) vs " +
            $"Optimized={swOpt.Elapsed.TotalMilliseconds:F2}ms ({optAllocBytes / 1024.0:F1} KB), Speedup={speedup:F2}x, AllocReduction=-{allocReductionPct:F1}%";
        _output.WriteLine(summary);
        Console.WriteLine(summary);
    }
}
