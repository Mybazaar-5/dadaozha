using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Logging;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace BazaarPerfPreloader
{
    /// <summary>
    /// 《The Bazaar》BepInEx 5.x Preloader 内存 IL 性能优化补丁器。
    /// 在 Unity Mono 加载目标程序集前于内存中执行零磁盘污染、带严格签名/指令指纹预检的精准 IL 改写：
    ///   - 绝不修改任何游戏玩法逻辑、数值、随机种子或 UI 交互正确性；
    ///   - 任何目标签名或指令特征不匹配时仅安全跳过并告警，绝不产出非法 IL；
    ///   - 在被改写程序集顶层注入 <c>__BazaarPerfPreloaderMarker</c>（含 <c>Version</c> 与 <c>PatchedMask</c>），
    ///     供 <c>BazaarLauncher</c> 的运行时优化模块精准感知并避免双重挂钩。
    /// </summary>
    public static class PreloaderPatcher
    {
        public const int MarkerVersion = 1;
        public const string MarkerTypeName = "__BazaarPerfPreloaderMarker";

        // 与 BazaarLauncher.Modules.VanillaRuntimeHotpathPatches 约定的功能位掩码
        public const int BitSoftMaskRaycastNoReadPixels = 1 << 0;      // 0x01
        public const int BitGaussianBlurSkipInactive = 1 << 1;         // 0x02
        public const int BitUIParticleSystemIdleVerticesOnly = 1 << 2; // 0x04
        public const int BitBoardManagerTournamentLockCache = 1 << 3;  // 0x08
        public const int BitItemControllerAttrCacheFix = 1 << 4;       // 0x10
        public const int BitItemVisualsEnchantmentCache = 1 << 5;      // 0x20
        public const int BitNativeFieldsInjected = 1 << 6;             // 0x40

        /// <summary>本次启动全局累计已生效的功能位掩码。</summary>
        public static int AppliedMask { get; private set; }

        private static ManualLogSource _logger;

        /// <summary>BepInEx Preloader 契约：要拦截的程序集文件名列表。</summary>
        public static IEnumerable<string> TargetDLLs { get; } = new[]
        {
            "Coffee.SoftMaskForUGUI.dll",
            "TheBazaarRuntime.dll"
        };

        /// <summary>BepInEx Preloader 契约：预加载初始化。</summary>
        public static void Initialize()
        {
            try
            {
                _logger = Logger.CreateLogSource("BazaarPerfPreloader");
                _logger?.LogInfo("BazaarPerfPreloader 已初始化（内存 IL 零开销优化管线就绪）。");
            }
            catch
            {
                // 离线单测宿主可能未初始化 BepInEx Logger
            }
        }

        /// <summary>BepInEx Preloader 契约：对目标程序集执行内存 IL 改写。</summary>
        public static void Patch(AssemblyDefinition assembly)
        {
            if (assembly == null) return;
            int mask = PatchAssembly(
                assembly,
                msg => { try { _logger?.LogInfo(msg); } catch { } },
                msg => { try { _logger?.LogWarning(msg); } catch { } });
            AppliedMask |= mask;
        }

        /// <summary>BepInEx Preloader 契约：所有目标程序集处理完毕。</summary>
        public static void Finish()
        {
            try
            {
                _logger?.LogInfo($"BazaarPerfPreloader 完成，总计生效位掩码 AppliedMask=0x{AppliedMask:X2}。");
            }
            catch
            {
            }
        }

        /// <summary>
        /// 无 BepInEx 宿主依赖的纯内存改写入口，方便单元测试与离线验证直接调用。
        /// 返回本次在该程序集上实际生效的位掩码。
        /// </summary>
        public static int PatchAssembly(
            AssemblyDefinition assembly,
            Action<string> logInfo = null,
            Action<string> logWarn = null)
        {
            if (assembly?.MainModule == null) return 0;

            var module = assembly.MainModule;
            string asmName = assembly.Name?.Name ?? string.Empty;

            // 幂等保护：避免重复改写同一程序集
            if (module.Types.Any(t => t.FullName == MarkerTypeName))
            {
                logWarn?.Invoke($"[{asmName}] 已存在 {MarkerTypeName}，跳过重复 Patch。");
                return 0;
            }

            int mask = 0;

            if (string.Equals(asmName, "Coffee.SoftMaskForUGUI", StringComparison.OrdinalIgnoreCase))
            {
                if (TryPatchSoftMaskRaycast(module, logInfo, logWarn))
                {
                    mask |= BitSoftMaskRaycastNoReadPixels;
                }
            }
            else if (string.Equals(asmName, "TheBazaarRuntime", StringComparison.OrdinalIgnoreCase))
            {
                if (TryInjectNativeFields(module, out var fields, logInfo, logWarn))
                {
                    mask |= BitNativeFieldsInjected;
                }

                if (TryPatchGaussianBlurRenderFeature(module, logInfo, logWarn))
                {
                    mask |= BitGaussianBlurSkipInactive;
                }

                if (fields.UiParticleWasNonEmpty != null &&
                    TryPatchUIParticleSystem(module, fields.UiParticleWasNonEmpty, logInfo, logWarn))
                {
                    mask |= BitUIParticleSystemIdleVerticesOnly;
                }

                if (fields.BoardTournamentSmChecked != null &&
                    TryPatchBoardManagerTournamentLock(module, fields.BoardTournamentSmChecked, logInfo, logWarn))
                {
                    mask |= BitBoardManagerTournamentLockCache;
                }

                if (TryPatchItemControllerAttributeChanged(module, logInfo, logWarn))
                {
                    mask |= BitItemControllerAttrCacheFix;
                }

                if (fields.ItemVisualsLastEnchantment != null &&
                    TryPatchItemVisualsEnchantmentCache(module, fields.ItemVisualsLastEnchantment, logInfo, logWarn))
                {
                    mask |= BitItemVisualsEnchantmentCache;
                }
            }

            if (mask != 0)
            {
                InjectMarkerType(module, mask);
                logInfo?.Invoke($"[{asmName}] 内存 IL Patch 完成，PatchedMask=0x{mask:X2}。");
            }

            return mask;
        }

        // =========================================================================
        // 0. 标记类与原生字段注入
        // =========================================================================

        private struct InjectedFields
        {
            public FieldDefinition ItemHoverDisplaced;
            public FieldDefinition ItemLastHintSection;
            public FieldDefinition ItemLastHintSocket;
            public FieldDefinition ItemLastHintFrame;
            public FieldDefinition ItemInitGemMask;
            public FieldDefinition ItemVisualsLastEnchantment;
            public FieldDefinition BoardTournamentSmChecked;
            public FieldDefinition UiParticleWasNonEmpty;
        }

        private static void InjectMarkerType(ModuleDefinition module, int patchedMask)
        {
            var marker = new TypeDefinition(
                string.Empty,
                MarkerTypeName,
                TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
                module.TypeSystem.Object);

            var verField = new FieldDefinition(
                "Version",
                FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.Literal | FieldAttributes.HasDefault,
                module.TypeSystem.Int32)
            {
                Constant = MarkerVersion
            };

            var maskField = new FieldDefinition(
                "PatchedMask",
                FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.Literal | FieldAttributes.HasDefault,
                module.TypeSystem.Int32)
            {
                Constant = patchedMask
            };

            marker.Fields.Add(verField);
            marker.Fields.Add(maskField);
            module.Types.Add(marker);
        }

        private static bool TryInjectNativeFields(
            ModuleDefinition module,
            out InjectedFields fields,
            Action<string> logInfo,
            Action<string> logWarn)
        {
            fields = default;
            var itemType = FindType(module, "ItemController");
            var visualsType = FindType(module, "TheBazaar.Game.CardFrames.ItemVisualsController");
            var boardType = FindType(module, "BoardManager");
            var uiParticleType = FindType(module, "UnityEngine.UI.Extensions.UIParticleSystem");

            bool allOk = true;

            if (itemType != null)
            {
                fields.ItemHoverDisplaced = EnsurePublicField(itemType, "__bzPerfHoverDisplaced", module.TypeSystem.Boolean);
                fields.ItemLastHintSection = EnsurePublicField(itemType, "__bzPerfLastHintSection", module.TypeSystem.Int32);
                fields.ItemLastHintSocket = EnsurePublicField(itemType, "__bzPerfLastHintSocket", module.TypeSystem.Int32);
                fields.ItemLastHintFrame = EnsurePublicField(itemType, "__bzPerfLastHintFrame", module.TypeSystem.Int32);
                fields.ItemInitGemMask = EnsurePublicField(itemType, "__bzPerfInitGemMask", module.TypeSystem.Int32);
            }
            else
            {
                allOk = false;
                logWarn?.Invoke("[NativeFields] 未找到 ItemController，跳过对应字段注入。");
            }

            if (visualsType != null)
            {
                fields.ItemVisualsLastEnchantment = EnsurePublicField(visualsType, "__bzPerfLastEnchantment", module.TypeSystem.Int32);
            }
            else
            {
                allOk = false;
                logWarn?.Invoke("[NativeFields] 未找到 ItemVisualsController，跳过对应字段注入。");
            }

            if (boardType != null)
            {
                fields.BoardTournamentSmChecked = EnsurePublicField(boardType, "__bzPerfTournamentSmChecked", module.TypeSystem.Boolean);
            }
            else
            {
                allOk = false;
                logWarn?.Invoke("[NativeFields] 未找到 BoardManager，跳过对应字段注入。");
            }

            if (uiParticleType != null)
            {
                fields.UiParticleWasNonEmpty = EnsurePublicField(uiParticleType, "__bzPerfWasNonEmpty", module.TypeSystem.Boolean);
            }
            else
            {
                allOk = false;
                logWarn?.Invoke("[NativeFields] 未找到 UIParticleSystem，跳过对应字段注入。");
            }

            if (allOk)
            {
                logInfo?.Invoke("[NativeFields] 全部 8 个原生性能字段注入成功。");
            }
            return allOk;
        }

        private static FieldDefinition EnsurePublicField(TypeDefinition type, string name, TypeReference fieldType)
        {
            var existing = type.Fields.FirstOrDefault(f => f.Name == name);
            if (existing != null) return existing;
            var field = new FieldDefinition(name, FieldAttributes.Public, fieldType);
            type.Fields.Add(field);
            return field;
        }

        // =========================================================================
        // 1. Coffee.SoftMaskForUGUI.dll :: SoftMask.IsRaycastLocationValid
        //    彻底消除同步 GPU Texture2D.ReadPixels() / Apply() 管线冲刷，
        //    同时 100% 保留 4 层嵌套、反向遮罩(VisibleOutside)、ignoreSelfGraphic 与 partOfParent 矩形裁剪准确性
        // =========================================================================

        private static bool TryPatchSoftMaskRaycast(ModuleDefinition module, Action<string> logInfo, Action<string> logWarn)
        {
            try
            {
                var softMaskType = FindType(module, "Coffee.UISoftMask.SoftMask");
                var softMaskableType = FindType(module, "Coffee.UISoftMask.SoftMaskable");
                if (softMaskType == null || softMaskableType == null)
                {
                    logWarn?.Invoke("[SoftMask] 未找到 SoftMask/SoftMaskable 类型，跳过。");
                    return false;
                }

                var targetMethod = softMaskType.Methods.FirstOrDefault(m =>
                    m.Name == "IsRaycastLocationValid"
                    && m.HasBody
                    && m.ReturnType.FullName == "System.Boolean"
                    && m.Parameters.Count == 4
                    && m.Parameters[0].ParameterType.FullName == "UnityEngine.Vector2"
                    && m.Parameters[1].ParameterType.FullName == "UnityEngine.Camera"
                    && m.Parameters[2].ParameterType.FullName == "UnityEngine.UI.Graphic"
                    && m.Parameters[3].ParameterType.FullName == "System.Int32[]");

                if (targetMethod == null)
                {
                    logWarn?.Invoke("[SoftMask] 未匹配到 4 参 SoftMask.IsRaycastLocationValid，跳过。");
                    return false;
                }

                // 前置指令指纹核验：确认原方法确实调用 GetPixelValue
                bool callsGetPixel = targetMethod.Body.Instructions.Any(ins =>
                    ins.Operand is MethodReference mr && mr.Name == "GetPixelValue");
                if (!callsGetPixel)
                {
                    logWarn?.Invoke("[SoftMask] 原方法未包含 GetPixelValue 调用，跳过以避免版本错配。");
                    return false;
                }

                // 字段核验
                var fParent = FindField(softMaskType, "_parent", "Coffee.UISoftMask.SoftMask");
                var fChildren = FindField(softMaskType, "_children");
                var fIgnoreSelf = FindField(softMaskType, "m_IgnoreSelfGraphic", "System.Boolean");
                var fPartOfParent = FindField(softMaskType, "m_PartOfParent", "System.Boolean");
                if (fParent == null || fChildren == null || fIgnoreSelf == null || fPartOfParent == null)
                {
                    logWarn?.Invoke("[SoftMask] 缺失必需字段(_parent/_children/m_IgnoreSelfGraphic/m_PartOfParent)，跳过。");
                    return false;
                }

                // 从同程序集已有指令直接提取精确 MethodReference（零元数据构造误差）
                var mGetIsActiveAndEnabled = FindCalledMethod(targetMethod, "get_isActiveAndEnabled", 0);
                var mGetGraphic = FindCalledMethod(targetMethod, "get_graphic", 0);
                var mObjEquality = FindCalledMethod(targetMethod, "op_Equality", 2, "UnityEngine.Object");
                var mGetRaycastTarget = FindCalledMethod(targetMethod, "get_raycastTarget", 0);

                var mObjImplicit = FindCalledMethodInType(softMaskType, "op_Implicit", 1, "UnityEngine.Object");
                var mGetRectTransform = FindCalledMethodInType(softMaskType, "get_rectTransform", 0);
                var mRectContains = FindCalledMethodInType(softMaskableType, "RectangleContainsScreenPoint", 3, "UnityEngine.RectTransformUtility");
                var mListCount = FindCalledMethodInType(softMaskType, "get_Count", 0, "System.Collections.Generic.List`1<Coffee.UISoftMask.SoftMask>");
                var mListItem = FindCalledMethodInType(softMaskType, "get_Item", 1, "System.Collections.Generic.List`1<Coffee.UISoftMask.SoftMask>");

                if (mGetIsActiveAndEnabled == null || mGetGraphic == null || mObjEquality == null
                    || mGetRaycastTarget == null || mObjImplicit == null || mGetRectTransform == null
                    || mRectContains == null || mListCount == null || mListItem == null)
                {
                    logWarn?.Invoke("[SoftMask] 缺失必需成员引用，跳过改写。");
                    return false;
                }

                // 重写方法体（纯 CPU 矩形几何 + 4 层嵌套 + partOfParent 并集 + 反向遮罩）
                var body = targetMethod.Body;
                body.ExceptionHandlers.Clear();
                body.Variables.Clear();
                body.Instructions.Clear();
                body.InitLocals = true;

                // 局部变量表：
                // 0: SoftMask cur
                // 1: int i
                // 2: int inter
                // 3: bool hasAnyGraphic
                // 4: bool hit
                // 5: List<SoftMask> children
                // 6: int count
                // 7: int c
                // 8: SoftMask child
                var vCur = new VariableDefinition(softMaskType);
                var vI = new VariableDefinition(module.TypeSystem.Int32);
                var vInter = new VariableDefinition(module.TypeSystem.Int32);
                var vHasAny = new VariableDefinition(module.TypeSystem.Boolean);
                var vHit = new VariableDefinition(module.TypeSystem.Boolean);
                var vChildren = new VariableDefinition(fChildren.FieldType);
                var vCount = new VariableDefinition(module.TypeSystem.Int32);
                var vC = new VariableDefinition(module.TypeSystem.Int32);
                var vChild = new VariableDefinition(softMaskType);
                body.Variables.Add(vCur);
                body.Variables.Add(vI);
                body.Variables.Add(vInter);
                body.Variables.Add(vHasAny);
                body.Variables.Add(vHit);
                body.Variables.Add(vChildren);
                body.Variables.Add(vCount);
                body.Variables.Add(vC);
                body.Variables.Add(vChild);

                var il = body.GetILProcessor();

                var lblReturnTrue = il.Create(OpCodes.Ldc_I4_1);
                var lblCheckGraphic = il.Create(OpCodes.Ldarg_3);
                var lblInitLoop = il.Create(OpCodes.Ldarg_0);
                var lblLoopCond = il.Create(OpCodes.Ldloc, vI);
                var lblLoopBody = il.Create(OpCodes.Ldloc, vCur);
                var lblDefaultInter = il.Create(OpCodes.Ldc_I4_1);
                var lblAfterInter = il.Create(OpCodes.Stloc, vInter);
                var lblDoCheck = il.Create(OpCodes.Ldc_I4_0);
                var lblCheckChildren = il.Create(OpCodes.Ldloc, vHit);
                var lblChildLoopCond = il.Create(OpCodes.Ldloc, vC);
                var lblChildLoopBody = il.Create(OpCodes.Ldloc, vChildren);
                var lblChildNext = il.Create(OpCodes.Ldloc, vC);
                var lblEvalLayer = il.Create(OpCodes.Ldloc, vHasAny);
                var lblLoopStep = il.Create(OpCodes.Ldloc, vCur);

                // if (!this.isActiveAndEnabled) return true;
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Call, mGetIsActiveAndEnabled);
                il.Emit(OpCodes.Brfalse, lblReturnTrue);

                // if (g == this.graphic && !g.raycastTarget) return true;
                il.Append(lblCheckGraphic); // ldarg.3 (g)
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Call, mGetGraphic);
                il.Emit(OpCodes.Call, mObjEquality);
                il.Emit(OpCodes.Brfalse, lblInitLoop);
                il.Emit(OpCodes.Ldarg_3);
                il.Emit(OpCodes.Callvirt, mGetRaycastTarget);
                il.Emit(OpCodes.Brfalse, lblReturnTrue);

                // SoftMask cur = this; int i = 0;
                il.Append(lblInitLoop); // ldarg.0
                il.Emit(OpCodes.Stloc, vCur);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Stloc, vI);
                il.Emit(OpCodes.Br, lblLoopCond);

                // Loop body: if (!(bool)cur) break;
                il.Append(lblLoopBody); // ldloc cur
                il.Emit(OpCodes.Call, mObjImplicit);
                il.Emit(OpCodes.Brfalse, lblReturnTrue);

                // inter = (interactions != null && i < interactions.Length) ? interactions[i] : 1;
                var pInteractions = targetMethod.Parameters[3];
                il.Emit(OpCodes.Ldarg, pInteractions); // interactions
                il.Emit(OpCodes.Brfalse, lblDefaultInter);
                il.Emit(OpCodes.Ldloc, vI);
                il.Emit(OpCodes.Ldarg, pInteractions);
                il.Emit(OpCodes.Ldlen);
                il.Emit(OpCodes.Conv_I4);
                il.Emit(OpCodes.Bge, lblDefaultInter);
                il.Emit(OpCodes.Ldarg, pInteractions);
                il.Emit(OpCodes.Ldloc, vI);
                il.Emit(OpCodes.Ldelem_I4);
                il.Emit(OpCodes.Br, lblAfterInter);

                il.Append(lblDefaultInter); // ldc.i4.1
                il.Append(lblAfterInter);   // stloc inter

                // if (inter == 1 || inter == 2)
                il.Emit(OpCodes.Ldloc, vInter);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Beq, lblDoCheck);
                il.Emit(OpCodes.Ldloc, vInter);
                il.Emit(OpCodes.Ldc_I4_2);
                il.Emit(OpCodes.Bne_Un, lblLoopStep);

                // hasAnyGraphic = false; hit = false;
                il.Append(lblDoCheck); // ldc.i4.0
                il.Emit(OpCodes.Stloc, vHasAny);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Stloc, vHit);

                // if (!cur.m_IgnoreSelfGraphic) { hasAnyGraphic = true; hit = RectangleContainsScreenPoint(cur.rectTransform, sp, eventCamera); }
                il.Emit(OpCodes.Ldloc, vCur);
                il.Emit(OpCodes.Ldfld, fIgnoreSelf);
                il.Emit(OpCodes.Brtrue, lblCheckChildren);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Stloc, vHasAny);
                il.Emit(OpCodes.Ldloc, vCur);
                il.Emit(OpCodes.Call, mGetRectTransform);
                il.Emit(OpCodes.Ldarg_1); // sp
                il.Emit(OpCodes.Ldarg_2); // eventCamera
                il.Emit(OpCodes.Call, mRectContains);
                il.Emit(OpCodes.Stloc, vHit);

                // if (!hit) { children = cur._children; if (children != null) for (c=0; c<count; c++) ... }
                il.Append(lblCheckChildren); // ldloc hit
                il.Emit(OpCodes.Brtrue, lblEvalLayer);
                il.Emit(OpCodes.Ldloc, vCur);
                il.Emit(OpCodes.Ldfld, fChildren);
                il.Emit(OpCodes.Stloc, vChildren);
                il.Emit(OpCodes.Ldloc, vChildren);
                il.Emit(OpCodes.Brfalse, lblEvalLayer);
                il.Emit(OpCodes.Ldloc, vChildren);
                il.Emit(OpCodes.Callvirt, mListCount);
                il.Emit(OpCodes.Stloc, vCount);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Stloc, vC);
                il.Emit(OpCodes.Br, lblChildLoopCond);

                // Child loop body
                il.Append(lblChildLoopBody); // ldloc children
                il.Emit(OpCodes.Ldloc, vC);
                il.Emit(OpCodes.Callvirt, mListItem);
                il.Emit(OpCodes.Stloc, vChild);

                // if ((bool)child && child.m_PartOfParent && !child.m_IgnoreSelfGraphic)
                il.Emit(OpCodes.Ldloc, vChild);
                il.Emit(OpCodes.Call, mObjImplicit);
                il.Emit(OpCodes.Brfalse, lblChildNext);
                il.Emit(OpCodes.Ldloc, vChild);
                il.Emit(OpCodes.Ldfld, fPartOfParent);
                il.Emit(OpCodes.Brfalse, lblChildNext);
                il.Emit(OpCodes.Ldloc, vChild);
                il.Emit(OpCodes.Ldfld, fIgnoreSelf);
                il.Emit(OpCodes.Brtrue, lblChildNext);

                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Stloc, vHasAny);
                il.Emit(OpCodes.Ldloc, vChild);
                il.Emit(OpCodes.Call, mGetRectTransform);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Call, mRectContains);
                il.Emit(OpCodes.Brfalse, lblChildNext);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Stloc, vHit);
                il.Emit(OpCodes.Br, lblEvalLayer);

                // c++
                il.Append(lblChildNext); // ldloc c
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Stloc, vC);

                // c < count
                il.Append(lblChildLoopCond); // ldloc c
                il.Emit(OpCodes.Ldloc, vCount);
                il.Emit(OpCodes.Blt, lblChildLoopBody);

                // if (hasAnyGraphic && hit != (inter == 1)) return false;
                il.Append(lblEvalLayer); // ldloc hasAnyGraphic
                il.Emit(OpCodes.Brfalse, lblLoopStep);
                il.Emit(OpCodes.Ldloc, vHit);
                il.Emit(OpCodes.Ldloc, vInter);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Ceq);
                il.Emit(OpCodes.Beq, lblLoopStep);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Ret);

                // cur = cur._parent; i++;
                il.Append(lblLoopStep); // ldloc cur
                il.Emit(OpCodes.Ldfld, fParent);
                il.Emit(OpCodes.Stloc, vCur);
                il.Emit(OpCodes.Ldloc, vI);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Stloc, vI);

                // i < 4
                il.Append(lblLoopCond); // ldloc i
                il.Emit(OpCodes.Ldc_I4_4);
                il.Emit(OpCodes.Blt, lblLoopBody);

                // return true;
                il.Append(lblReturnTrue); // ldc.i4.1
                il.Emit(OpCodes.Ret);

                logInfo?.Invoke("[SoftMask] 已改写 SoftMask.IsRaycastLocationValid（零 GPU ReadPixels，完整保留 4 层矩形/反向遮罩）。");
                return true;
            }
            catch (Exception ex)
            {
                logWarn?.Invoke($"[SoftMask] 改写异常已熔断跳过: {ex.Message}");
                return false;
            }
        }

        // =========================================================================
        // 2. TheBazaarRuntime.dll :: GaussianBlurRenderFeature.AddRenderPasses & SetupRenderPasses
        //    当 blurSettings == null || !blurSettings.IsActive() 时跳过 EnqueuePass 与 ConfigureInput(Color)，
        //    避免 Unity 6 URP RenderGraph 每帧白做 1440p 全屏 CopyColorPass
        // =========================================================================

        private static bool TryPatchGaussianBlurRenderFeature(ModuleDefinition module, Action<string> logInfo, Action<string> logWarn)
        {
            try
            {
                var featType = FindType(module, "TheBazaar.Rendering.PostProcessing.GaussianBlurRenderFeature");
                var passType = FindType(module, "TheBazaar.Rendering.GaussianBlurRenderPass");
                var settingsType = FindType(module, "TheBazaar.GaussianBlurSettings");
                if (featType == null || passType == null || settingsType == null)
                {
                    logWarn?.Invoke("[GaussianBlur] 未找到目标类型，跳过。");
                    return false;
                }

                var fPass = FindField(featType, "blurRenderPass", passType.FullName);
                var fSettings = FindField(passType, "blurSettings", settingsType.FullName);
                var mIsActive = settingsType.Methods.FirstOrDefault(m =>
                    m.Name == "IsActive" && m.Parameters.Count == 0 && m.ReturnType.FullName == "System.Boolean");
                var mAdd = featType.Methods.FirstOrDefault(m => m.Name == "AddRenderPasses" && m.HasBody && m.Parameters.Count == 2);
                var mSetup = featType.Methods.FirstOrDefault(m => m.Name == "SetupRenderPasses" && m.HasBody && m.Parameters.Count == 2);
                var mExec = passType.Methods.FirstOrDefault(m => m.Name == "Execute" && m.HasBody);

                if (fPass == null || fSettings == null || mIsActive == null || mAdd == null || mSetup == null || mExec == null)
                {
                    logWarn?.Invoke("[GaussianBlur] 缺失字段或方法签名，跳过。");
                    return false;
                }

                var mObjEq = FindCalledMethod(mExec, "op_Equality", 2, "UnityEngine.Object");
                if (mObjEq == null)
                {
                    logWarn?.Invoke("[GaussianBlur] 未找到 UnityEngine.Object.op_Equality 引用，跳过。");
                    return false;
                }

                // 将 GaussianBlurRenderPass.blurSettings 开放为 internal，保证同程序集访问 100% 合法
                if (fSettings.IsPrivate)
                {
                    fSettings.IsPrivate = false;
                    fSettings.IsAssembly = true;
                }

                PrependBlurActiveGuard(mAdd, fPass, fSettings, mObjEq, mIsActive);
                PrependBlurActiveGuard(mSetup, fPass, fSettings, mObjEq, mIsActive);

                logInfo?.Invoke("[GaussianBlur] 已为 AddRenderPasses & SetupRenderPasses 注入非激活态早退守卫。");
                return true;
            }
            catch (Exception ex)
            {
                logWarn?.Invoke($"[GaussianBlur] 改写异常已熔断跳过: {ex.Message}");
                return false;
            }
        }

        private static void PrependBlurActiveGuard(
            MethodDefinition method,
            FieldDefinition fPass,
            FieldDefinition fSettings,
            MethodReference mObjEq,
            MethodDefinition mIsActive)
        {
            var body = method.Body;
            ExpandShortBranches(body);
            var first = body.Instructions[0];
            var il = body.GetILProcessor();

            var vSettings = new VariableDefinition(fSettings.FieldType);
            body.Variables.Add(vSettings);
            body.InitLocals = true;

            var lblRet = il.Create(OpCodes.Ret);

            // if (this.blurRenderPass == null) return;
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldfld, fPass));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, lblRet));

            // var settings = this.blurRenderPass.blurSettings;
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldfld, fPass));
            il.InsertBefore(first, il.Create(OpCodes.Ldfld, fSettings));
            il.InsertBefore(first, il.Create(OpCodes.Stloc, vSettings));

            // if (settings == null) return;
            il.InsertBefore(first, il.Create(OpCodes.Ldloc, vSettings));
            il.InsertBefore(first, il.Create(OpCodes.Ldnull));
            il.InsertBefore(first, il.Create(OpCodes.Call, mObjEq));
            il.InsertBefore(first, il.Create(OpCodes.Brtrue, lblRet));

            // if (!settings.IsActive()) return;
            il.InsertBefore(first, il.Create(OpCodes.Ldloc, vSettings));
            il.InsertBefore(first, il.Create(OpCodes.Callvirt, mIsActive));
            il.InsertBefore(first, il.Create(OpCodes.Brtrue, first));

            il.InsertBefore(first, lblRet);
        }

        // =========================================================================
        // 3. TheBazaarRuntime.dll :: UnityEngine.UI.Extensions.UIParticleSystem.Update & LateUpdate
        //    保留原生 pSystem.Simulate(...)（确保延迟发射/低发射率/Burst/非 PlayOnAwake 粒子与材质热切
        //    100% 原版一致），仅将运行期无条件 SetAllDirty() 替换为：
        //    - particleCount > 0 时：置 __bzPerfWasNonEmpty = true，且仅调用 SetVerticesDirty()；
        //    - particleCount == 0 且 __bzPerfWasNonEmpty 时：置 false 并最后一次 SetVerticesDirty() 清网防残留；
        //    - 持续 0 粒子时：零 Canvas 脏化，彻底消除整张 Canvas 每帧 Layout + Material + Mesh 重建。
        // =========================================================================

        private static bool TryPatchUIParticleSystem(
            ModuleDefinition module,
            FieldDefinition fWasNonEmpty,
            Action<string> logInfo,
            Action<string> logWarn)
        {
            try
            {
                var uiPsType = FindType(module, "UnityEngine.UI.Extensions.UIParticleSystem");
                if (uiPsType == null)
                {
                    logWarn?.Invoke("[UIParticleSystem] 未找到类型，跳过。");
                    return false;
                }

                var mUpdate = uiPsType.Methods.FirstOrDefault(m => m.Name == "Update" && m.HasBody && m.Parameters.Count == 0);
                var mLateUpdate = uiPsType.Methods.FirstOrDefault(m => m.Name == "LateUpdate" && m.HasBody && m.Parameters.Count == 0);
                var fPSystem = FindField(uiPsType, "pSystem", "UnityEngine.ParticleSystem");

                if (mUpdate == null || mLateUpdate == null || fPSystem == null)
                {
                    logWarn?.Invoke("[UIParticleSystem] 缺失 Update/LateUpdate/pSystem，跳过。");
                    return false;
                }

                var mSetAllDirty = FindCalledMethod(mUpdate, "SetAllDirty", 0) ?? FindCalledMethod(mLateUpdate, "SetAllDirty", 0);
                if (mSetAllDirty == null)
                {
                    logWarn?.Invoke("[UIParticleSystem] 缺失 SetAllDirty 引用，跳过。");
                    return false;
                }

                var mSetVerticesDirty = FindOrCreateMethodRef(
                    module,
                    mSetAllDirty.DeclaringType,
                    "SetVerticesDirty",
                    module.TypeSystem.Void,
                    hasThis: true);

                var mPsParticleCount = FindOrCreateMethodRef(
                    module,
                    fPSystem.FieldType,
                    "get_particleCount",
                    module.TypeSystem.Int32,
                    hasThis: true);

                if (!HasSimulateFollowedBySetAllDirty(mUpdate) || !HasSimulateFollowedBySetAllDirty(mLateUpdate))
                {
                    logWarn?.Invoke("[UIParticleSystem] 未在 Update/LateUpdate 中匹配到 Simulate -> SetAllDirty 指令指纹，跳过。");
                    return false;
                }

                PatchSingleUIParticleMethod(mUpdate, fPSystem, fWasNonEmpty, mPsParticleCount, mSetVerticesDirty);
                PatchSingleUIParticleMethod(mLateUpdate, fPSystem, fWasNonEmpty, mPsParticleCount, mSetVerticesDirty);

                logInfo?.Invoke("[UIParticleSystem] 已改写 Update & LateUpdate（保留 Simulate，零粒子零脏化 + 首次归零清网 + SetVerticesDirty 替代 SetAllDirty）。");
                return true;
            }
            catch (Exception ex)
            {
                logWarn?.Invoke($"[UIParticleSystem] 改写异常已熔断跳过: {ex.Message}");
                return false;
            }
        }

        private static bool HasSimulateFollowedBySetAllDirty(MethodDefinition method)
        {
            var insList = method.Body.Instructions;
            for (int i = 0; i < insList.Count; i++)
            {
                if (insList[i].Operand is MethodReference mr && mr.Name == "Simulate")
                {
                    for (int j = i + 1; j < Math.Min(insList.Count, i + 8); j++)
                    {
                        var ins = insList[j];
                        if ((ins.OpCode == OpCodes.Call || ins.OpCode == OpCodes.Callvirt)
                            && ins.Operand is MethodReference mr2 && mr2.Name == "SetAllDirty")
                        {
                            return true;
                        }
                    }
                }
            }
            return false;
        }

        private static void PatchSingleUIParticleMethod(
            MethodDefinition method,
            FieldDefinition fPSystem,
            FieldDefinition fWasNonEmpty,
            MethodReference mPsParticleCount,
            MethodReference mSetVerticesDirty)
        {
            var body = method.Body;
            ExpandShortBranches(body);
            var il = body.GetILProcessor();

            // 仅替换播放态 Simulate 紧后的 SetAllDirty()（保留 LateUpdate 开头 !Application.isPlaying 编辑器分支与尾部材质热切检查）：
            // if (this.pSystem.particleCount > 0) { this.__bzPerfWasNonEmpty = true; this.SetVerticesDirty(); }
            // else if (this.__bzPerfWasNonEmpty)  { this.__bzPerfWasNonEmpty = false; this.SetVerticesDirty(); }
            int simIdx = -1;
            for (int i = 0; i < body.Instructions.Count; i++)
            {
                if (body.Instructions[i].Operand is MethodReference mr && mr.Name == "Simulate")
                {
                    simIdx = i;
                    break;
                }
            }

            if (simIdx < 0) return;

            for (int i = simIdx + 1; i < Math.Min(body.Instructions.Count, simIdx + 8); i++)
            {
                var ins = body.Instructions[i];
                if ((ins.OpCode == OpCodes.Call || ins.OpCode == OpCodes.Callvirt)
                    && ins.Operand is MethodReference mr && mr.Name == "SetAllDirty")
                {
                    Instruction afterIns = ins.Next;
                    if (afterIns == null)
                    {
                        afterIns = il.Create(OpCodes.Nop);
                        il.Append(afterIns);
                    }

                    var lblCheckEmptyClear = il.Create(OpCodes.Ldarg_0);

                    // 保留上游可能指向原 ldarg.0 的分支，直接把原 SetAllDirty 改为 Pop 消费该 this，再顺序执行条件标脏
                    ins.OpCode = OpCodes.Pop;
                    ins.Operand = null;

                    // if (this.pSystem.particleCount > 0) { __bzPerfWasNonEmpty = true; SetVerticesDirty(); }
                    il.InsertBefore(afterIns, il.Create(OpCodes.Ldarg_0));
                    il.InsertBefore(afterIns, il.Create(OpCodes.Ldfld, fPSystem));
                    il.InsertBefore(afterIns, il.Create(OpCodes.Callvirt, mPsParticleCount));
                    il.InsertBefore(afterIns, il.Create(OpCodes.Ldc_I4_0));
                    il.InsertBefore(afterIns, il.Create(OpCodes.Ble, lblCheckEmptyClear));

                    il.InsertBefore(afterIns, il.Create(OpCodes.Ldarg_0));
                    il.InsertBefore(afterIns, il.Create(OpCodes.Ldc_I4_1));
                    il.InsertBefore(afterIns, il.Create(OpCodes.Stfld, fWasNonEmpty));
                    il.InsertBefore(afterIns, il.Create(OpCodes.Ldarg_0));
                    il.InsertBefore(afterIns, il.Create(OpCodes.Callvirt, mSetVerticesDirty));
                    il.InsertBefore(afterIns, il.Create(OpCodes.Br, afterIns));

                    // else if (this.__bzPerfWasNonEmpty) { __bzPerfWasNonEmpty = false; SetVerticesDirty(); }
                    il.InsertBefore(afterIns, lblCheckEmptyClear); // ldarg.0
                    il.InsertBefore(afterIns, il.Create(OpCodes.Ldfld, fWasNonEmpty));
                    il.InsertBefore(afterIns, il.Create(OpCodes.Brfalse, afterIns));
                    il.InsertBefore(afterIns, il.Create(OpCodes.Ldarg_0));
                    il.InsertBefore(afterIns, il.Create(OpCodes.Ldc_I4_0));
                    il.InsertBefore(afterIns, il.Create(OpCodes.Stfld, fWasNonEmpty));
                    il.InsertBefore(afterIns, il.Create(OpCodes.Ldarg_0));
                    il.InsertBefore(afterIns, il.Create(OpCodes.Callvirt, mSetVerticesDirty));
                    break;
                }
            }
        }

        // =========================================================================
        // 4. TheBazaarRuntime.dll :: BoardManager.get_IsTournamentBoardActionLocked
        //    缓存非锦标赛局 TryGetComponent 结果（仅在 BoardManager.IsInitialized == true 后置位，
        //    100% 保留 Init() L808 动态添加 TournamentGameplayStateMachineController 的锦标赛兼容性）
        // =========================================================================

        private static bool TryPatchBoardManagerTournamentLock(
            ModuleDefinition module,
            FieldDefinition fChecked,
            Action<string> logInfo,
            Action<string> logWarn)
        {
            try
            {
                var bmType = FindType(module, "BoardManager");
                if (bmType == null)
                {
                    logWarn?.Invoke("[BoardManager] 未找到 BoardManager，跳过。");
                    return false;
                }

                var getter = bmType.Methods.FirstOrDefault(m =>
                    m.Name == "get_IsTournamentBoardActionLocked"
                    && m.HasBody
                    && m.Parameters.Count == 0
                    && m.ReturnType.FullName == "System.Boolean");
                var getIsInit = bmType.Methods.FirstOrDefault(m =>
                    m.Name == "get_IsInitialized"
                    && m.Parameters.Count == 0
                    && m.ReturnType.FullName == "System.Boolean");
                var fSm = FindField(bmType, "_tournamentGameplayStateMachine");

                if (getter == null || getIsInit == null || fSm == null)
                {
                    logWarn?.Invoke("[BoardManager] 缺失 getter/IsInitialized/_tournamentGameplayStateMachine，跳过。");
                    return false;
                }

                var mObjEq = FindCalledMethod(getter, "op_Equality", 2, "UnityEngine.Object");
                var mObjNeq = FindCalledMethod(getter, "op_Inequality", 2, "UnityEngine.Object");
                var mTryGet = getter.Body.Instructions
                    .Select(i => i.Operand as MethodReference)
                    .FirstOrDefault(mr => mr != null && mr.Name == "TryGetComponent" && mr.Parameters.Count == 1);
                var mGetLocked = FindCalledMethod(getter, "get_IsBoardActionLocked", 0);

                if (mObjEq == null || mObjNeq == null || mTryGet == null || mGetLocked == null)
                {
                    logWarn?.Invoke("[BoardManager] 原方法指令指纹未匹配，跳过。");
                    return false;
                }

                var body = getter.Body;
                body.ExceptionHandlers.Clear();
                body.Variables.Clear();
                body.Instructions.Clear();

                var il = body.GetILProcessor();
                var lblCheckSm = il.Create(OpCodes.Ldarg_0);
                var lblReturnFalse = il.Create(OpCodes.Ldc_I4_0);

                // if (!this.__bzPerfTournamentSmChecked && this._tournamentGameplayStateMachine == null)
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, fChecked);
                il.Emit(OpCodes.Brtrue, lblCheckSm);

                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, fSm);
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Call, mObjEq);
                il.Emit(OpCodes.Brfalse, lblCheckSm);

                // TryGetComponent<TournamentGameplayStateMachineController>(out _tournamentGameplayStateMachine);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldflda, fSm);
                il.Emit(OpCodes.Call, mTryGet);
                il.Emit(OpCodes.Pop);

                // if (this.IsInitialized) this.__bzPerfTournamentSmChecked = true;
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Call, getIsInit);
                il.Emit(OpCodes.Brfalse, lblCheckSm);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Stfld, fChecked);

                // if (this._tournamentGameplayStateMachine != null) return _tournamentGameplayStateMachine.IsBoardActionLocked;
                il.Append(lblCheckSm); // ldarg.0
                il.Emit(OpCodes.Ldfld, fSm);
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Call, mObjNeq);
                il.Emit(OpCodes.Brfalse, lblReturnFalse);

                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, fSm);
                il.Emit(OpCodes.Callvirt, mGetLocked);
                il.Emit(OpCodes.Ret);

                // return false;
                il.Append(lblReturnFalse); // ldc.i4.0
                il.Emit(OpCodes.Ret);

                // P1 加固：锦标赛观战会在 IsInitialized == true 后动态 AddComponent<TournamentGameplayStateMachineController>()
                // 并触发 BoardManager.OnTournamentSpectateStarted，在此入口清零缓存标志以 100% 覆盖观战动态挂载
                var mSpectateStarted = bmType.Methods.FirstOrDefault(m =>
                    m.Name == "OnTournamentSpectateStarted" && m.HasBody);
                if (mSpectateStarted != null)
                {
                    PrependResetIntField(mSpectateStarted, fChecked);
                }

                logInfo?.Invoke("[BoardManager] 已改写 IsTournamentBoardActionLocked（Init 后缓存非锦标赛局空查 + OnTournamentSpectateStarted 重置）。");
                return true;
            }
            catch (Exception ex)
            {
                logWarn?.Invoke($"[BoardManager] 改写异常已熔断跳过: {ex.Message}");
                return false;
            }
        }

        // =========================================================================
        // 5. TheBazaarRuntime.dll :: ItemController.OnCardAttributeChanged
        //    基于单一真相源 `CardGemGroupBase.visibleCardGems.ContainsKey` 实现零状态失步修复：
        //    (a) 非 8 种真实 Gem 属性（Cooldown/Haste/Slow/Freeze/Flying 等每 50ms Tick）直接跳过 InitializeGems()；
        //    (b) Lifesteal (25) 始终放行 InitializeGems()，100% 保留 0<->1 双向紫/红变色；
        //    (c) 其余 7 种数值 Gem 仅在 `GemController != null && !GemController.visibleCardGems.ContainsKey(attr)` 时
        //        调用 InitializeGems()，彻底解决局外光环反复增删 Gem 状态失步，且零触碰 `_cachedAttributes`
        //        （100% 保护战后 ClearTemporaryAttributes 临时属性清理语义）。
        // =========================================================================

        private static bool TryPatchItemControllerAttributeChanged(
            ModuleDefinition module,
            Action<string> logInfo,
            Action<string> logWarn)
        {
            try
            {
                var itemType = FindType(module, "ItemController");
                var gemBaseType = FindType(module, "TheBazaar.CardGemGroupBase");
                if (itemType == null || gemBaseType == null) return false;

                var mAttrChanged = itemType.Methods.FirstOrDefault(m =>
                    m.Name == "OnCardAttributeChanged" && m.HasBody && m.Parameters.Count == 1);
                var fGemController = FindField(itemType, "GemController");
                var fVisibleGems = FindField(gemBaseType, "visibleCardGems");

                if (mAttrChanged == null || fGemController == null || fVisibleGems == null)
                {
                    logWarn?.Invoke("[ItemController] 缺失 OnCardAttributeChanged/GemController/visibleCardGems，跳过。");
                    return false;
                }

                // 从 CardGemGroupBase 提取已存在的 Dictionary<ECardAttributeType, CardGemControllerBase>.ContainsKey 引用
                var mDictContainsKey = FindCalledMethodInType(gemBaseType, "ContainsKey", 1, fVisibleGems.FieldType.FullName);
                var mObjNeq = FindCalledMethodInType(itemType, "op_Inequality", 2, "UnityEngine.Object");
                if (mDictContainsKey == null || mObjNeq == null)
                {
                    logWarn?.Invoke("[ItemController] 缺失 visibleCardGems.ContainsKey 或 UnityEngine.Object.op_Inequality 引用，跳过。");
                    return false;
                }

                // 定位原方法中紧邻的 `_cachedAttributes.Contains(...) -> brtrue -> GemController.InitializeGems(...)` 块
                var insList = mAttrChanged.Body.Instructions;
                int containsIdx = -1;
                int initGemsIdx = -1;
                Instruction skipTarget = null;

                for (int i = 0; i < insList.Count; i++)
                {
                    if (insList[i].Operand is MethodReference mr && mr.Name == "Contains"
                        && mr.DeclaringType.FullName.Contains("ECardAttributeType"))
                    {
                        if (i + 1 < insList.Count && (insList[i + 1].OpCode == OpCodes.Brtrue || insList[i + 1].OpCode == OpCodes.Brtrue_S))
                        {
                            var brTarget = insList[i + 1].Operand as Instruction;
                            // 兼容 S20 原版与 S21 PTR（新增 && GemController != null 判空使 InitializeGems 后移约 5 条 IL）
                            for (int j = i + 2; j < Math.Min(insList.Count, i + 20); j++)
                            {
                                if (insList[j] == brTarget) break;
                                if (insList[j].Operand is MethodReference mr2 && mr2.Name == "InitializeGems")
                                {
                                    containsIdx = i;
                                    initGemsIdx = j;
                                    skipTarget = brTarget;
                                    break;
                                }
                            }
                        }
                    }
                    if (containsIdx >= 0) break;
                }

                if (containsIdx < 0 || initGemsIdx < 0 || skipTarget == null)
                {
                    logWarn?.Invoke("[ItemController] 未匹配到 _cachedAttributes.Contains -> InitializeGems 指令指纹，跳过。");
                    return false;
                }

                // 从 containsIdx 往前找 `ldarg.0; ldfld _cachedAttributes` 作为本块起点，提取 AttributeType 加载序列
                int blockStartIdx = -1;
                for (int i = containsIdx - 1; i >= Math.Max(0, containsIdx - 8); i--)
                {
                    if (insList[i].OpCode == OpCodes.Ldfld && insList[i].Operand is FieldReference fr && fr.Name == "_cachedAttributes"
                        && i - 1 >= 0 && insList[i - 1].OpCode == OpCodes.Ldarg_0)
                    {
                        blockStartIdx = i - 1;
                        break;
                    }
                }

                if (blockStartIdx < 0)
                {
                    logWarn?.Invoke("[ItemController] 未定位到 _cachedAttributes 加载起点，跳过。");
                    return false;
                }

                var attrLoadTemplate = new List<Instruction>();
                for (int i = blockStartIdx + 2; i < containsIdx; i++)
                {
                    attrLoadTemplate.Add(CloneInstruction(insList[i]));
                }
                if (attrLoadTemplate.Count == 0)
                {
                    logWarn?.Invoke("[ItemController] AttributeType 加载序列为空，跳过。");
                    return false;
                }

                if (fVisibleGems.FieldType is not GenericInstanceType dictGit || dictGit.GenericArguments.Count < 1)
                {
                    logWarn?.Invoke("[ItemController] visibleCardGems 字段非预期泛型字典类型，跳过。");
                    return false;
                }
                var attrTypeRef = dictGit.GenericArguments[0];
                if (attrTypeRef.IsGenericParameter)
                {
                    logWarn?.Invoke("[ItemController] visibleCardGems 键类型解析为泛型形参，跳过。");
                    return false;
                }

                // 放宽 CardGemGroupBase.visibleCardGems 为 protected internal (FamORAssem)，
                // 保持子类 protected 访问兼容同时允许同程序集 ItemController 合法读取
                if (fVisibleGems.IsFamily || fVisibleGems.IsPrivate)
                {
                    fVisibleGems.Attributes = (fVisibleGems.Attributes & ~FieldAttributes.FieldAccessMask) | FieldAttributes.FamORAssem;
                }

                ExpandShortBranches(mAttrChanged.Body);

                // 在 ItemController 注入私有静态辅助方法：int __bzPerfGetGemKind(int attrValue)
                // 0 = 非 Gem 属性, 1 = 7种数值宝石属性, 2 = Lifesteal (25)
                var mGetGemKind = EnsureGemKindHelperMethod(itemType, module);

                var vAttr = new VariableDefinition(attrTypeRef);
                var vKind = new VariableDefinition(module.TypeSystem.Int32);
                mAttrChanged.Body.Variables.Add(vAttr);
                mAttrChanged.Body.Variables.Add(vKind);
                mAttrChanged.Body.InitLocals = true;

                var il = mAttrChanged.Body.GetILProcessor();

                // 记录原块边界节点：[anchor .. brTrueIns] 为原 `if (!_cachedAttributes.Contains(...))` 判断，
                // 紧随其后 [afterBrTrue .. initGemsIns] 为原 `GemController.InitializeGems(...)` 调用
                var anchor = insList[blockStartIdx];
                var brTrueIns = insList[containsIdx + 1];
                var afterBrTrue = brTrueIns.Next;

                // 在 anchor 前插入新逻辑：
                //   var attr = evt.Update.AttributeType;
                //   int kind = __bzPerfGetGemKind((int)attr);
                //   if (kind == 0) goto skipTarget;
                //   if (GemController == null) goto skipTarget;
                //   if (kind == 2) goto afterBrTrue; // Lifesteal 0<->1 双向放行 InitializeGems()
                //   if (GemController.visibleCardGems != null && GemController.visibleCardGems.ContainsKey(attr)) goto skipTarget;
                //   // fallthrough to afterBrTrue (GemController.InitializeGems())
                var firstInserted = attrLoadTemplate[0];
                foreach (var cloned in attrLoadTemplate)
                {
                    il.InsertBefore(anchor, cloned);
                }
                il.InsertBefore(anchor, il.Create(OpCodes.Stloc, vAttr));

                il.InsertBefore(anchor, il.Create(OpCodes.Ldloc, vAttr));
                il.InsertBefore(anchor, il.Create(OpCodes.Call, mGetGemKind));
                il.InsertBefore(anchor, il.Create(OpCodes.Stloc, vKind));

                il.InsertBefore(anchor, il.Create(OpCodes.Ldloc, vKind));
                il.InsertBefore(anchor, il.Create(OpCodes.Brfalse, skipTarget));

                // if (this.GemController == null) goto skipTarget;
                il.InsertBefore(anchor, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(anchor, il.Create(OpCodes.Ldfld, fGemController));
                il.InsertBefore(anchor, il.Create(OpCodes.Ldnull));
                il.InsertBefore(anchor, il.Create(OpCodes.Call, mObjNeq));
                il.InsertBefore(anchor, il.Create(OpCodes.Brfalse, skipTarget));

                // if (kind == 2) goto afterBrTrue; (Lifesteal 始终执行 InitializeGems)
                il.InsertBefore(anchor, il.Create(OpCodes.Ldloc, vKind));
                il.InsertBefore(anchor, il.Create(OpCodes.Ldc_I4_2));
                il.InsertBefore(anchor, il.Create(OpCodes.Beq, afterBrTrue));

                // if (GemController.visibleCardGems != null && GemController.visibleCardGems.ContainsKey(attr)) goto skipTarget;
                il.InsertBefore(anchor, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(anchor, il.Create(OpCodes.Ldfld, fGemController));
                il.InsertBefore(anchor, il.Create(OpCodes.Ldfld, fVisibleGems));
                il.InsertBefore(anchor, il.Create(OpCodes.Brfalse, afterBrTrue));

                il.InsertBefore(anchor, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(anchor, il.Create(OpCodes.Ldfld, fGemController));
                il.InsertBefore(anchor, il.Create(OpCodes.Ldfld, fVisibleGems));
                il.InsertBefore(anchor, il.Create(OpCodes.Ldloc, vAttr));
                il.InsertBefore(anchor, il.Create(OpCodes.Callvirt, mDictContainsKey));
                il.InsertBefore(anchor, il.Create(OpCodes.Brtrue, skipTarget));

                // 重定向原方法上游指向 anchor 的任何跳转指令到 firstInserted
                RetargetBranches(mAttrChanged.Body, anchor, firstInserted, excludeRangeStart: firstInserted, excludeRangeEndExclusive: anchor);

                // 移除原 [anchor .. brTrueIns] 的 `_cachedAttributes.Contains(...)` 分支，
                // 让上述检查直接顺序落入原 `GemController.InitializeGems(...)` (afterBrTrue)
                var toRemove = new List<Instruction>();
                for (var cur = anchor; cur != null && cur != afterBrTrue; cur = cur.Next)
                {
                    toRemove.Add(cur);
                }
                foreach (var rm in toRemove)
                {
                    il.Remove(rm);
                }

                logInfo?.Invoke("[ItemController] 已改写 OnCardAttributeChanged（基于 visibleCardGems.ContainsKey 单一真相源 + Lifesteal 双向放行，零污染 _cachedAttributes）。");
                return true;
            }
            catch (Exception ex)
            {
                logWarn?.Invoke($"[ItemController] 改写异常已熔断跳过: {ex.Message}");
                return false;
            }
        }

        private static MethodDefinition EnsureGemKindHelperMethod(TypeDefinition itemType, ModuleDefinition module)
        {
            const string helperName = "__bzPerfGetGemKind";
            var existing = itemType.Methods.FirstOrDefault(m => m.Name == helperName);
            if (existing != null) return existing;

            var m = new MethodDefinition(
                helperName,
                MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig,
                module.TypeSystem.Int32);
            m.Parameters.Add(new ParameterDefinition("attr", ParameterAttributes.None, module.TypeSystem.Int32));

            var il = m.Body.GetILProcessor();

            // 7 种数值 Gem 返回 1：Burn=18, Poison=20, Damage=27, Heal=29, Joy=31, Shield=34, Regen=56
            // Lifesteal=25 返回 2（双向变色始终放行）
            // 其余全部返回 0（跳过 InitializeGems）
            var lblRet1 = il.Create(OpCodes.Ldc_I4_1);
            var lblRet2 = il.Create(OpCodes.Ldc_I4_2);

            int[] numericGems = { 18, 20, 27, 29, 31, 34, 56 };
            for (int i = 0; i < numericGems.Length; i++)
            {
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldc_I4, numericGems[i]);
                il.Emit(OpCodes.Beq, lblRet1);
            }

            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4, 25); // Lifesteal
            il.Emit(OpCodes.Beq, lblRet2);

            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);

            il.Append(lblRet1);
            il.Emit(OpCodes.Ret);

            il.Append(lblRet2);
            il.Emit(OpCodes.Ret);

            itemType.Methods.Add(m);
            return m;
        }

        // =========================================================================
        // 6. TheBazaarRuntime.dll :: ItemVisualsController.ShowEnchantment
        //    缓存上次应用于当前 materialInstance 的附魔状态（__bzPerfLastEnchantment），
        //    跳过重复 17 次 Material.DisableKeyword；并在 SetCardFrameMaterial /
        //    ClearEnchantmentKeywords / Cleanup 全部 3 处重置缓存为 0 杜绝池化残留
        // =========================================================================

        private static bool TryPatchItemVisualsEnchantmentCache(
            ModuleDefinition module,
            FieldDefinition fLastEnchant,
            Action<string> logInfo,
            Action<string> logWarn)
        {
            try
            {
                var visualsType = FindType(module, "TheBazaar.Game.CardFrames.ItemVisualsController");
                var shaderVarsType = FindType(module, "TheBazaar.Utilities.Shaders.CardArtShaderVariables");
                if (visualsType == null || shaderVarsType == null)
                {
                    logWarn?.Invoke("[ItemVisuals] 未找到 ItemVisualsController/CardArtShaderVariables，跳过。");
                    return false;
                }

                var fMat = FindField(visualsType, "materialInstance", "UnityEngine.Material");
                var mShow = visualsType.Methods.FirstOrDefault(m =>
                    m.Name == "ShowEnchantment" && m.HasBody && m.Parameters.Count == 1
                    && m.Parameters[0].ParameterType.FullName.Contains("EEnchantmentType"));
                var mClear = visualsType.Methods.FirstOrDefault(m =>
                    m.Name == "ClearEnchantmentKeywords" && m.HasBody && m.Parameters.Count == 0);
                var mCleanup = visualsType.Methods.FirstOrDefault(m =>
                    m.Name == "Cleanup" && m.HasBody && m.Parameters.Count == 0);
                var mSetMat = visualsType.Methods.FirstOrDefault(m =>
                    m.Name == "SetCardFrameMaterial" && m.HasBody && m.Parameters.Count == 3);
                var mApply = shaderVarsType.Methods.FirstOrDefault(m =>
                    m.Name == "ApplyEnchantment" && m.HasBody && m.Parameters.Count == 2);

                if (fMat == null || mShow == null || mClear == null || mCleanup == null || mSetMat == null || mApply == null)
                {
                    logWarn?.Invoke("[ItemVisuals] 缺失目标方法或字段，跳过。");
                    return false;
                }

                // 从原程序集已有方法提取精确 Nullable<EEnchantmentType> 和 Object.op_Implicit 引用
                var mHasValue = FindCalledMethod(mApply, "get_HasValue", 0);
                var mGetValue = FindCalledMethod(mApply, "get_Value", 0);
                var mObjImplicit = FindCalledMethod(mSetMat, "op_Implicit", 1, "UnityEngine.Object");
                if (mHasValue == null || mGetValue == null || mObjImplicit == null)
                {
                    logWarn?.Invoke("[ItemVisuals] 缺失 Nullable<EEnchantmentType> 或 Object.op_Implicit 引用，跳过。");
                    return false;
                }

                // 1) 在全部 3 处材质更换/清除/回池入口重置 __bzPerfLastEnchantment = 0
                PrependResetIntField(mSetMat, fLastEnchant);
                PrependResetIntField(mClear, fLastEnchant);
                PrependResetIntField(mCleanup, fLastEnchant);

                // 2) 在 ShowEnchantment(EEnchantmentType? enchantmentType) 开头注入早退缓存：
                //    int code = enchantmentType.HasValue ? ((int)enchantmentType.Value + 2) : 1;
                //    bool hasMat = (bool)this.materialInstance;
                //    if (hasMat && this.__bzPerfLastEnchantment == code) return;
                //    this.__bzPerfLastEnchantment = hasMat ? code : 0;
                var body = mShow.Body;
                ExpandShortBranches(body);
                var first = body.Instructions[0];
                var il = body.GetILProcessor();

                var vCode = new VariableDefinition(module.TypeSystem.Int32);
                var vHasMat = new VariableDefinition(module.TypeSystem.Boolean);
                body.Variables.Add(vCode);
                body.Variables.Add(vHasMat);
                body.InitLocals = true;

                var lblNoValue = il.Create(OpCodes.Ldc_I4_1);
                var lblStoreCode = il.Create(OpCodes.Stloc, vCode);
                var lblProceed = il.Create(OpCodes.Ldarg_0);
                var lblStoreZero = il.Create(OpCodes.Ldc_I4_0);
                var lblStoreField = il.Create(OpCodes.Stfld, fLastEnchant);

                // code = enchantmentType.HasValue ? ((int)enchantmentType.Value + 2) : 1;
                il.InsertBefore(first, il.Create(OpCodes.Ldarga_S, mShow.Parameters[0]));
                il.InsertBefore(first, il.Create(OpCodes.Call, mHasValue));
                il.InsertBefore(first, il.Create(OpCodes.Brfalse, lblNoValue));
                il.InsertBefore(first, il.Create(OpCodes.Ldarga_S, mShow.Parameters[0]));
                il.InsertBefore(first, il.Create(OpCodes.Call, mGetValue));
                il.InsertBefore(first, il.Create(OpCodes.Ldc_I4_2));
                il.InsertBefore(first, il.Create(OpCodes.Add));
                il.InsertBefore(first, il.Create(OpCodes.Br, lblStoreCode));
                il.InsertBefore(first, lblNoValue);
                il.InsertBefore(first, lblStoreCode);

                // hasMat = (bool)this.materialInstance;
                il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(first, il.Create(OpCodes.Ldfld, fMat));
                il.InsertBefore(first, il.Create(OpCodes.Call, mObjImplicit));
                il.InsertBefore(first, il.Create(OpCodes.Stloc, vHasMat));

                // if (hasMat && this.__bzPerfLastEnchantment == code) return;
                il.InsertBefore(first, il.Create(OpCodes.Ldloc, vHasMat));
                il.InsertBefore(first, il.Create(OpCodes.Brfalse, lblProceed));
                il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(first, il.Create(OpCodes.Ldfld, fLastEnchant));
                il.InsertBefore(first, il.Create(OpCodes.Ldloc, vCode));
                il.InsertBefore(first, il.Create(OpCodes.Bne_Un, lblProceed));
                il.InsertBefore(first, il.Create(OpCodes.Ret));

                // this.__bzPerfLastEnchantment = hasMat ? code : 0;
                il.InsertBefore(first, lblProceed); // ldarg.0
                il.InsertBefore(first, il.Create(OpCodes.Ldloc, vHasMat));
                il.InsertBefore(first, il.Create(OpCodes.Brfalse, lblStoreZero));
                il.InsertBefore(first, il.Create(OpCodes.Ldloc, vCode));
                il.InsertBefore(first, il.Create(OpCodes.Br, lblStoreField));
                il.InsertBefore(first, lblStoreZero);
                il.InsertBefore(first, lblStoreField);

                logInfo?.Invoke("[ItemVisuals] 已改写 ShowEnchantment 并挂接 3 处池化/材质重置点。");
                return true;
            }
            catch (Exception ex)
            {
                logWarn?.Invoke($"[ItemVisuals] 改写异常已熔断跳过: {ex.Message}");
                return false;
            }
        }

        // =========================================================================
        // 公共 Cecil 辅助工具
        // =========================================================================

        private static void PrependResetIntField(MethodDefinition method, FieldDefinition field)
        {
            ExpandShortBranches(method.Body);
            var first = method.Body.Instructions[0];
            var il = method.Body.GetILProcessor();
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldc_I4_0));
            il.InsertBefore(first, il.Create(OpCodes.Stfld, field));
        }

        /// <summary>将方法体内所有短分支指令展开为长分支，避免插入 IL 指令后超出 ±127 字节范围。</summary>
        private static void ExpandShortBranches(MethodBody body)
        {
            if (body == null) return;
            foreach (var ins in body.Instructions)
            {
                if (ins.OpCode == OpCodes.Br_S) ins.OpCode = OpCodes.Br;
                else if (ins.OpCode == OpCodes.Brfalse_S) ins.OpCode = OpCodes.Brfalse;
                else if (ins.OpCode == OpCodes.Brtrue_S) ins.OpCode = OpCodes.Brtrue;
                else if (ins.OpCode == OpCodes.Beq_S) ins.OpCode = OpCodes.Beq;
                else if (ins.OpCode == OpCodes.Bge_S) ins.OpCode = OpCodes.Bge;
                else if (ins.OpCode == OpCodes.Bgt_S) ins.OpCode = OpCodes.Bgt;
                else if (ins.OpCode == OpCodes.Ble_S) ins.OpCode = OpCodes.Ble;
                else if (ins.OpCode == OpCodes.Blt_S) ins.OpCode = OpCodes.Blt;
                else if (ins.OpCode == OpCodes.Bne_Un_S) ins.OpCode = OpCodes.Bne_Un;
                else if (ins.OpCode == OpCodes.Bge_Un_S) ins.OpCode = OpCodes.Bge_Un;
                else if (ins.OpCode == OpCodes.Bgt_Un_S) ins.OpCode = OpCodes.Bgt_Un;
                else if (ins.OpCode == OpCodes.Ble_Un_S) ins.OpCode = OpCodes.Ble_Un;
                else if (ins.OpCode == OpCodes.Blt_Un_S) ins.OpCode = OpCodes.Blt_Un;
                else if (ins.OpCode == OpCodes.Leave_S) ins.OpCode = OpCodes.Leave;
            }
        }

        /// <summary>重定向方法体内（排除指定插入区间外）所有指向 oldTarget 的分支目标与异常处理边界至 newTarget。</summary>
        private static void RetargetBranches(
            MethodBody body,
            Instruction oldTarget,
            Instruction newTarget,
            Instruction excludeRangeStart = null,
            Instruction excludeRangeEndExclusive = null)
        {
            bool insideExcluded = false;
            foreach (var ins in body.Instructions)
            {
                if (excludeRangeStart != null && ins == excludeRangeStart) insideExcluded = true;
                if (excludeRangeEndExclusive != null && ins == excludeRangeEndExclusive) insideExcluded = false;
                if (insideExcluded) continue;

                if (ins.Operand is Instruction target && target == oldTarget)
                {
                    ins.Operand = newTarget;
                }
                else if (ins.Operand is Instruction[] targets)
                {
                    for (int i = 0; i < targets.Length; i++)
                    {
                        if (targets[i] == oldTarget) targets[i] = newTarget;
                    }
                }
            }

            foreach (var eh in body.ExceptionHandlers)
            {
                if (eh.TryStart == oldTarget) eh.TryStart = newTarget;
                if (eh.TryEnd == oldTarget) eh.TryEnd = newTarget;
                if (eh.HandlerStart == oldTarget) eh.HandlerStart = newTarget;
                if (eh.HandlerEnd == oldTarget) eh.HandlerEnd = newTarget;
                if (eh.FilterStart == oldTarget) eh.FilterStart = newTarget;
            }
        }

        private static TypeDefinition FindType(ModuleDefinition module, string fullName)
        {
            return module.Types.FirstOrDefault(t => t.FullName == fullName);
        }

        private static FieldDefinition FindField(TypeDefinition type, string name, string expectedTypeFullName = null)
        {
            return type.Fields.FirstOrDefault(f =>
                f.Name == name && (expectedTypeFullName == null || f.FieldType.FullName == expectedTypeFullName));
        }

        private static MethodReference FindCalledMethod(
            MethodDefinition method,
            string name,
            int paramCount,
            string declaringTypeFullName = null)
        {
            if (method == null || !method.HasBody) return null;
            foreach (var ins in method.Body.Instructions)
            {
                if (ins.Operand is MethodReference mr
                    && mr.Name == name
                    && mr.Parameters.Count == paramCount
                    && (declaringTypeFullName == null || mr.DeclaringType.FullName == declaringTypeFullName))
                {
                    return mr;
                }
            }
            return null;
        }

        private static MethodReference FindCalledMethodInType(
            TypeDefinition type,
            string name,
            int paramCount,
            string declaringTypeFullName = null)
        {
            foreach (var m in type.Methods)
            {
                var found = FindCalledMethod(m, name, paramCount, declaringTypeFullName);
                if (found != null) return found;
            }
            return null;
        }

        private static MethodReference FindOrCreateMethodRef(
            ModuleDefinition module,
            TypeReference declaringType,
            string name,
            TypeReference returnType,
            bool hasThis)
        {
            foreach (var member in module.GetMemberReferences())
            {
                if (member is MethodReference mr
                    && mr.Name == name
                    && mr.Parameters.Count == 0
                    && mr.HasThis == hasThis
                    && mr.DeclaringType.FullName == declaringType.FullName)
                {
                    return mr;
                }
            }

            return new MethodReference(name, returnType, declaringType)
            {
                HasThis = hasThis
            };
        }

        private static Instruction CloneInstruction(Instruction ins)
        {
            if (ins.Operand == null) return Instruction.Create(ins.OpCode);
            return ins.Operand switch
            {
                MethodReference mr => Instruction.Create(ins.OpCode, mr),
                FieldReference fr => Instruction.Create(ins.OpCode, fr),
                TypeReference tr => Instruction.Create(ins.OpCode, tr),
                ParameterDefinition pd => Instruction.Create(ins.OpCode, pd),
                VariableDefinition vd => Instruction.Create(ins.OpCode, vd),
                string s => Instruction.Create(ins.OpCode, s),
                int i => Instruction.Create(ins.OpCode, i),
                sbyte sb => Instruction.Create(ins.OpCode, sb),
                byte b => Instruction.Create(ins.OpCode, b),
                long l => Instruction.Create(ins.OpCode, l),
                float f => Instruction.Create(ins.OpCode, f),
                double d => Instruction.Create(ins.OpCode, d),
                _ => throw new NotSupportedException($"Unsupported operand type in CloneInstruction: {ins.Operand.GetType().FullName}")
            };
        }
    }
}
