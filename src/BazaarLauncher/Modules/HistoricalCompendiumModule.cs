using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using BazaarGameShared.Domain.Core.Types;
using BazaarLauncher.Core;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace BazaarLauncher.Modules.Historical;

/// <summary>
/// PC 端「历史图鉴」全屏嵌入式总控模块：
/// - 统一承接主菜单原生按钮、选英雄页按钮、导航抽屉、局内 ESC 暂停栏与 GameDriver 入口；
/// - 接入 BazaarNativeSkin 原版暖棕皮革与金框皮肤资产，并支持本地缺失 historical_cards.pack 时自动从服务端下载加载；
/// - 严格执行 L3-1 死人开关：打开时向原版 InputManager.Context 推入 InputContext.Modal，
///   在 Close / Shutdown / SceneChanged / OnDisable / OnDestroy 与隐身异常态 6 处无条件归还句柄，绝不锁死输入；
/// - 4 级 ESC 退出栈：搜索框失焦 -> 关闭大版本/已启用抽屉 -> 关闭居中预览弹窗回纯卡墙 -> 关闭图鉴；
/// - 空闲零轮询：按键宿主 MonoBehaviour 仅在图鉴打开期间 enabled = true，关闭即休眠 0 CPU。
/// </summary>
internal sealed class HistoricalCompendiumModule
{
    public static HistoricalCompendiumModule Instance { get; private set; }
    public static bool IsOpen => Instance != null && Instance._isOpen;

    public int EnabledCount => _store?.EnabledCount ?? 0;

    private sealed class CompendiumHostBehaviour : MonoBehaviour
    {
        public HistoricalCompendiumModule Owner;

        private void Update()
        {
            Owner?.TickWhileOpen();
        }

        private void OnDisable()
        {
            // 若对象意外失活仍持有模态输入句柄，立即执行 L3-1 死人开关归还
            Owner?.ReleaseModalInputIfOrphaned("host_disabled");
        }

        private void OnDestroy()
        {
            Owner?.ReleaseModalInputContext("host_destroyed");
        }
    }

    // ── InputManager / Data.SelectedHero / 新旧键盘反射缓存 ──────────────────
    private static bool _inputReflectionInit;
    private static MethodInfo _servicesGetMethod;
    private static Type _inputMgrType;
    private static PropertyInfo _inputMgrContextProp;
    private static MethodInfo _contextPushMethod;
    private static object _modalContextEnumVal;
    private static PropertyInfo _dataSelectedHeroProp;

    private static bool _keyDelegatesInit;
    private static Func<object> _getKeyboardCurrent;
    private static Func<object, object> _getKeyLeftBracket;
    private static Func<object, object> _getKeyRightBracket;
    private static Func<object, object> _getKeyLeftArrow;
    private static Func<object, object> _getKeyRightArrow;
    private static Func<object, object> _getKeyUpArrow;
    private static Func<object, object> _getKeyDownArrow;
    private static Func<object, bool> _getButtonPressed;
    private static bool _legacyInputDisabled;

    // ── 运行时实例状态 ────────────────────────────────────────────────────────
    private readonly HistoricalCardIndexStore _store;
    private readonly HistoricalPreviewThumbPipeline _thumbs;
    private GameObject _hostGo;
    private CompendiumHostBehaviour _hostBehaviour;
    private HistoricalCompendiumView _view;

    private IDisposable _modalInputHandle;
    private bool _isOpen;
    private bool _sceneHooked;
    private bool _disposed;
    private int _lastEscConsumedFrame = -1;
    private bool _packDownloadInFlight;
    private string _pendingInitialCardOrQuery;
    private bool _pendingOpenInspect;

    private HistoricalCompendiumModule()
    {
        _store = HistoricalCardIndexStore.Instance;
        _thumbs = HistoricalPreviewThumbPipeline.Instance;
    }

    public static void EnsureInstalled(SafeHarmonyPatcher _)
    {
        if (Instance != null && !Instance._disposed) return;

        var inst = new HistoricalCompendiumModule();
        inst.Initialize();
        Instance = inst;
    }

    public static void Shutdown()
    {
        var inst = Instance;
        Instance = null;
        if (inst == null) return;
        inst.Dispose();
    }

    private void Initialize()
    {
        _store.LocalSandboxDetector = IsLocalSandboxRunActive;
        _store.SelectionsChanged += HandleSelectionsChanged;

        if (!_sceneHooked)
        {
            SceneManager.activeSceneChanged += OnActiveSceneChanged;
            _sceneHooked = true;
        }

        EnsureHostBehaviour();

        // 预热原版皮肤管理器（零报错降级）
        try
        {
            BazaarNativeSkin.EnsureInitialized();
        }
        catch (Exception ex)
        {
            DiagLog.SwallowOnce("HistoricalCompendiumModule.InitSkin", ex);
        }

        // 轻量延迟预加载索引状态（读历史配置以便主界面/选英雄页立刻显示「已启用 N 张」角标）
        try
        {
            _store.EnsureLoaded();
            NativeMenuEmbedModule.Instance?.RefreshHistoryEntryBadges(_store.EnabledCount);
        }
        catch (Exception ex)
        {
            DiagLog.SwallowOnce("HistoricalCompendiumModule.InitPreload", ex);
        }
    }

    private void EnsureHostBehaviour()
    {
        if (_hostBehaviour != null && _hostGo != null) return;
        _hostGo = new GameObject("BazaarHistoricalCompendiumHost");
        UnityEngine.Object.DontDestroyOnLoad(_hostGo);
        _hostBehaviour = _hostGo.AddComponent<CompendiumHostBehaviour>();
        _hostBehaviour.Owner = this;
        _hostBehaviour.enabled = false; // 空闲休眠，0 Update 消耗
    }

    private void EnsureViewCreated()
    {
        if (_view != null || _disposed) return;
        EnsureHostBehaviour();
        _view = new HistoricalCompendiumView(
            _hostBehaviour,
            _store,
            _thumbs,
            onRequestClose: Close,
            onRequestRetryPack: () => TriggerPackEnsureOrDownload(showToastOnFailure: true),
            resolveApplyHintText: ResolveApplyHintText);
    }

    // ── 对外打开 / 关闭接口 ──────────────────────────────────────────────────

    public void OpenFromMainMenu()
    {
        Open(heroMask: 0u, initialCardOrQuery: null, openInspectIfTarget: true);
    }

    public void OpenForCurrentSelectedHero()
    {
        uint mask = ResolveCurrentSelectedHeroMask();
        Open(heroMask: mask, initialCardOrQuery: null, openInspectIfTarget: true);
    }

    public void Open(uint? heroMask = null, string initialCardOrQuery = null, bool openInspectIfTarget = true)
    {
        if (_disposed) return;

        try
        {
            try
            {
                BazaarNativeSkin.EnsureInitialized();
                BazaarNativeSkin.EnsureRequested();
            }
            catch (Exception skinEx)
            {
                DiagLog.SwallowOnce("HistoricalCompendiumModule.OpenSkin", skinEx);
            }

            EnsureViewCreated();
            if (_view == null) return;

            bool wasOpen = _isOpen;
            _isOpen = true;
            if (!wasOpen)
            {
                AcquireModalInputContext();
            }

            if (_hostBehaviour != null)
            {
                _hostBehaviour.enabled = true;
            }

            bool packReady = _store.IsLoaded || _store.EnsureLoaded();
            if (packReady)
            {
                _pendingInitialCardOrQuery = null;
                _pendingOpenInspect = false;
                _view.Show(heroMask, initialCardOrQuery, openInspectIfTarget);
                HistoricalCompendiumView.PlayNativeClickSfx();
                NativeMenuEmbedModule.Instance?.RefreshHistoryEntryBadges(_store.EnabledCount);
                // 异步与服务端 /api/mods/history/selection 双向对齐（断网自动静默使用本地配置）
                _ = _store.SyncFromServerAsync();
            }
            else
            {
                // 本地缺失数据包：立即展示加载态并从服务端 GET /api/mods/history/pack 自动下载
                _pendingInitialCardOrQuery = initialCardOrQuery;
                _pendingOpenInspect = openInspectIfTarget;
                _view.Show(heroMask, initialTemplateIdOrQuery: null, openInspectIfTarget: false);
                HistoricalCompendiumView.PlayNativeClickSfx();
                TriggerPackEnsureOrDownload(showToastOnFailure: true);
            }
        }
        catch (Exception ex)
        {
            _isOpen = false;
            ReleaseModalInputContext("open_exception");
            if (_hostBehaviour != null) _hostBehaviour.enabled = false;
            BazaarLauncherPlugin.Log?.LogWarning("[HistoricalCompendium] 打开历史图鉴异常: " + ex);
        }
    }

    private void TriggerPackEnsureOrDownload(bool showToastOnFailure = true)
    {
        if (_disposed) return;

        if (_store.IsLoaded || _store.EnsureLoaded())
        {
            _packDownloadInFlight = false;
            _view?.SetPackLoadingState(isLoading: false, errorMessage: null);
            ApplyPendingInspectTargetIfAny();
            NativeMenuEmbedModule.Instance?.RefreshHistoryEntryBadges(_store.EnabledCount);
            _ = _store.SyncFromServerAsync();
            return;
        }

        _view?.SetPackLoadingState(isLoading: true, errorMessage: null);
        if (_packDownloadInFlight) return;
        _packDownloadInFlight = true;

        try
        {
            _store.EnsureLoadedOrDownloadAsync(
                serverBaseUrl: null,
                onCompleted: (ok, msg) => OnPackDownloadCompleted(ok, msg, showToastOnFailure));
        }
        catch (Exception ex)
        {
            _packDownloadInFlight = false;
            string errMsg = "历史版本资料包下载失败，请检查网络连接后重试";
            BazaarLauncherPlugin.Log?.LogWarning("[HistoricalCompendium] 发起历史资料包下载异常: " + ex.Message);
            _view?.SetPackLoadingState(isLoading: false, errorMessage: errMsg);
        }
    }

    private void OnPackDownloadCompleted(bool ok, string msg, bool showToastOnFailure)
    {
        _packDownloadInFlight = false;
        if (_disposed) return;

        if (ok && _store.IsLoaded)
        {
            _view?.SetPackLoadingState(isLoading: false, errorMessage: null);
            ApplyPendingInspectTargetIfAny();
            NativeMenuEmbedModule.Instance?.RefreshHistoryEntryBadges(_store.EnabledCount);
            _ = _store.SyncFromServerAsync();
            if (_isOpen && _view != null && _view.IsVisible)
            {
                _view.ShowToast("历史版本图鉴已就绪", isError: false, durationSec: 2.2f);
            }
            return;
        }

        string userErr = string.IsNullOrWhiteSpace(msg)
            ? "历史版本资料包下载失败，请检查网络连接后重试"
            : msg;
        if (showToastOnFailure || (_isOpen && _view != null && _view.IsVisible))
        {
            // SetPackLoadingState 会在传入 errorMessage 时同时切出可重试失败面板与醒目 Toast
            _view?.SetPackLoadingState(isLoading: false, errorMessage: userErr);
        }
    }

    private void ApplyPendingInspectTargetIfAny()
    {
        string target = _pendingInitialCardOrQuery;
        bool openModal = _pendingOpenInspect;
        _pendingInitialCardOrQuery = null;
        _pendingOpenInspect = false;

        if (_isOpen && _view != null && _view.IsVisible && !string.IsNullOrWhiteSpace(target))
        {
            _view.SelectCardByTemplateIdOrQuery(target, openModal: openModal);
        }
    }

    public void Close()
    {
        if (!_isOpen && _modalInputHandle == null) return;

        _isOpen = false;
        _pendingInitialCardOrQuery = null;
        _pendingOpenInspect = false;
        try { _view?.Hide(); } catch { }
        if (_hostBehaviour != null)
        {
            _hostBehaviour.enabled = false;
        }
        ReleaseModalInputContext("close");
    }

    /// <summary>
    /// 4 级 ESC 退栈：
    /// 1) 若搜索输入框正在聚焦，先令搜索框失焦；
    /// 2) 若大版本预设或已启用清单抽屉展开，先收起抽屉；
    /// 3) 若居中卡牌检视弹窗正在打开，先丝滑收起弹窗回到纯卡墙；
    /// 4) 关闭历史图鉴全屏界面并无条件归还 InputContext.Modal。
    /// </summary>
    public bool TryConsumeEscape()
    {
        if (!_isOpen || _view == null || !_view.IsVisible) return false;

        int frame = Time.frameCount;
        if (_lastEscConsumedFrame == frame) return true;
        _lastEscConsumedFrame = frame;

        if (_view.IsSearchInputFocused)
        {
            _view.BlurSearchInput();
            return true;
        }

        if (_view.HasAnyDrawerOpen)
        {
            HistoricalCompendiumView.PlayNativeClickSfx();
            _view.CloseDrawers();
            return true;
        }

        if (_view.IsInspectModalOpen)
        {
            _view.CloseInspectionModal(playSound: true);
            return true;
        }

        HistoricalCompendiumView.PlayNativeClickSfx();
        Close();
        return true;
    }

    // ── 打开期间轻量快捷键 & L3-1 死人开关巡检（仅开窗时激活）─────────────────

    private void TickWhileOpen()
    {
        if (!_isOpen || _view == null || !_view.IsVisible)
        {
            // L3-1 死人开关兜底：视图已不可见却仍挂着模态输入句柄，立即自动脱困归还
            if (_modalInputHandle != null)
            {
                ReleaseModalInputContext("deadman_view_hidden");
            }
            _isOpen = false;
            if (_hostBehaviour != null) _hostBehaviour.enabled = false;
            return;
        }

        // 搜索框聚焦、抽屉展开或仅浏览纯卡墙时不拦截切版本/切卡快捷键
        if (_view.IsSearchInputFocused || _view.HasAnyDrawerOpen || !_view.IsInspectModalOpen) return;

        if (WasKeyPressed(KeyKind.LeftBracket) || WasKeyPressed(KeyKind.LeftArrow))
        {
            _view.StepRevision(-1);
        }
        else if (WasKeyPressed(KeyKind.RightBracket) || WasKeyPressed(KeyKind.RightArrow))
        {
            _view.StepRevision(+1);
        }
        else if (WasKeyPressed(KeyKind.UpArrow))
        {
            _view.StepCardSelection(-1);
        }
        else if (WasKeyPressed(KeyKind.DownArrow))
        {
            _view.StepCardSelection(+1);
        }
    }

    private void OnActiveSceneChanged(Scene _, Scene __)
    {
        // 任何切场景行为立即安全收起并归还模态输入锁，防止跨场景锁键
        if (_isOpen || _modalInputHandle != null)
        {
            Close();
        }
    }

    private void HandleSelectionsChanged()
    {
        try
        {
            NativeMenuEmbedModule.Instance?.RefreshHistoryEntryBadges(_store.EnabledCount);
        }
        catch { }
    }

    private void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _isOpen = false;
        ReleaseModalInputContext("shutdown");

        try { _store.SelectionsChanged -= HandleSelectionsChanged; } catch { }
        if (_sceneHooked)
        {
            try { SceneManager.activeSceneChanged -= OnActiveSceneChanged; } catch { }
            _sceneHooked = false;
        }

        try { _view?.Dispose(); } catch { }
        _view = null;

        if (_hostGo != null)
        {
            try { UnityEngine.Object.Destroy(_hostGo); } catch { }
            _hostGo = null;
            _hostBehaviour = null;
        }
    }

    // ── InputContext.Modal 模态锁管理（L3-1 严守无泄漏）────────────────────────

    private void AcquireModalInputContext()
    {
        if (_modalInputHandle != null) return;
        EnsureInputReflection();
        if (_inputMgrType == null || _inputMgrContextProp == null || _contextPushMethod == null || _modalContextEnumVal == null)
            return;

        try
        {
            object inputMgr = ResolveServiceInstance(_inputMgrType);
            if (inputMgr == null) return;
            object ctxStack = _inputMgrContextProp.GetValue(inputMgr);
            if (ctxStack == null) return;

            if (_contextPushMethod.Invoke(ctxStack, new[] { _modalContextEnumVal }) is IDisposable handle)
            {
                _modalInputHandle = handle;
            }
        }
        catch (Exception ex)
        {
            DiagLog.SwallowOnce("HistoricalCompendium.PushModal", ex);
        }
    }

    private void ReleaseModalInputIfOrphaned(string reason)
    {
        if (!_isOpen || _view == null || !_view.IsVisible)
        {
            ReleaseModalInputContext(reason);
        }
    }

    private void ReleaseModalInputContext(string reason)
    {
        var handle = _modalInputHandle;
        _modalInputHandle = null;
        if (handle == null) return;

        try
        {
            handle.Dispose();
        }
        catch (Exception ex)
        {
            DiagLog.SwallowOnce("HistoricalCompendium.PopModal." + reason, ex);
        }
    }

    private static void EnsureInputReflection()
    {
        if (_inputReflectionInit) return;
        _inputReflectionInit = true;
        try
        {
            var servicesType = GameInspector.FindTypeSafe("TheBazaar.AppFramework.Services")
                ?? GameInspector.FindTypeSafe("Services");
            if (servicesType != null)
            {
                var methods = servicesType.GetMethods(BindingFlags.Public | BindingFlags.Static);
                for (int i = 0; i < methods.Length; i++)
                {
                    if (methods[i].Name == "Get" && methods[i].IsGenericMethodDefinition && methods[i].GetParameters().Length == 0)
                    {
                        _servicesGetMethod = methods[i];
                        break;
                    }
                }
            }

            _inputMgrType = GameInspector.FindTypeSafe("TheBazaar.Inputs.InputManager")
                ?? GameInspector.FindTypeSafe("InputManager");
            var ctxEnumType = GameInspector.FindTypeSafe("TheBazaar.Inputs.InputContext")
                ?? GameInspector.FindTypeSafe("InputContext");
            var stackType = GameInspector.FindTypeSafe("TheBazaar.Inputs.InputContextStack")
                ?? GameInspector.FindTypeSafe("InputContextStack");

            if (_inputMgrType != null)
            {
                _inputMgrContextProp = AccessTools.Property(_inputMgrType, "Context");
            }
            if (stackType != null && ctxEnumType != null)
            {
                _contextPushMethod = stackType.GetMethod("Push", new[] { ctxEnumType });
                _modalContextEnumVal = Enum.Parse(ctxEnumType, "Modal", ignoreCase: true);
            }

            var dataType = GameInspector.FindTypeSafe("TheBazaar.Data");
            if (dataType != null)
            {
                _dataSelectedHeroProp = AccessTools.Property(dataType, "SelectedHero");
            }
        }
        catch (Exception ex)
        {
            DiagLog.SwallowOnce("HistoricalCompendium.InputReflection", ex);
        }
    }

    private static object ResolveServiceInstance(Type serviceType)
    {
        if (serviceType == null || _servicesGetMethod == null) return null;
        try
        {
            return _servicesGetMethod.MakeGenericMethod(serviceType).Invoke(null, null);
        }
        catch
        {
            return null;
        }
    }

    private static uint ResolveCurrentSelectedHeroMask()
    {
        EnsureInputReflection();
        try
        {
            if (_dataSelectedHeroProp != null && _dataSelectedHeroProp.GetValue(null) is EHero selected)
            {
                return HistoricalCardIndexStore.GetHeroMaskBit(selected);
            }
        }
        catch { }
        return 0u;
    }

    private static bool IsLocalSandboxRunActive()
    {
        try
        {
            string sceneName = SceneManager.GetActiveScene().name ?? string.Empty;
            bool inRunScene = sceneName.IndexOf("MainMenu", StringComparison.OrdinalIgnoreCase) < 0
                && sceneName.IndexOf("Login", StringComparison.OrdinalIgnoreCase) < 0
                && sceneName.IndexOf("Bootstrap", StringComparison.OrdinalIgnoreCase) < 0
                && !string.IsNullOrEmpty(sceneName);
            if (!inRunScene) return false;

            var dataType = GameInspector.FindTypeSafe("TheBazaar.Data");
            object runObj = dataType != null ? AccessTools.Property(dataType, "Run")?.GetValue(null) : null;
            string modeId = runObj != null ? GameInspector.GetMember(runObj, "GameModeId")?.ToString() : null;
            return !string.IsNullOrEmpty(modeId) && modeId.IndexOf("Sandbox", StringComparison.OrdinalIgnoreCase) >= 0;
        }
        catch
        {
            return false;
        }
    }

    private static string ResolveApplyHintText()
    {
        try
        {
            var store = HistoricalCardIndexStore.Instance;
            if (store.LastAppliedToActiveRun)
            {
                return "已在当前沙盒局立即生效";
            }
            if (store.IsServerSandboxRun || IsLocalSandboxRunActive())
            {
                return "沙盒模式改动立即生效";
            }

            string sceneName = SceneManager.GetActiveScene().name ?? string.Empty;
            bool inRunScene = sceneName.IndexOf("MainMenu", StringComparison.OrdinalIgnoreCase) < 0
                && sceneName.IndexOf("Login", StringComparison.OrdinalIgnoreCase) < 0
                && sceneName.IndexOf("Bootstrap", StringComparison.OrdinalIgnoreCase) < 0
                && !string.IsNullOrEmpty(sceneName);

            if (inRunScene)
            {
                return "本局卡池已锁定，改动将在下局生效";
            }
        }
        catch { }
        return "配置自动保存，下局开战生效";
    }

    // ── 新旧双 InputSystem 按键读取（零编译期 Unity.InputSystem 依赖）──────────

    private enum KeyKind
    {
        LeftBracket,
        RightBracket,
        LeftArrow,
        RightArrow,
        UpArrow,
        DownArrow,
    }

    private static bool WasKeyPressed(KeyKind kind)
    {
        EnsureKeyDelegates();
        if (_getKeyboardCurrent != null && _getButtonPressed != null)
        {
            try
            {
                object kb = _getKeyboardCurrent();
                if (kb != null)
                {
                    object ctrl = kind switch
                    {
                        KeyKind.LeftBracket => _getKeyLeftBracket?.Invoke(kb),
                        KeyKind.RightBracket => _getKeyRightBracket?.Invoke(kb),
                        KeyKind.LeftArrow => _getKeyLeftArrow?.Invoke(kb),
                        KeyKind.RightArrow => _getKeyRightArrow?.Invoke(kb),
                        KeyKind.UpArrow => _getKeyUpArrow?.Invoke(kb),
                        KeyKind.DownArrow => _getKeyDownArrow?.Invoke(kb),
                        _ => null,
                    };
                    if (ctrl != null) return _getButtonPressed(ctrl);
                }
            }
            catch { }
        }

        if (!_legacyInputDisabled)
        {
            try
            {
                KeyCode code = kind switch
                {
                    KeyKind.LeftBracket => KeyCode.LeftBracket,
                    KeyKind.RightBracket => KeyCode.RightBracket,
                    KeyKind.LeftArrow => KeyCode.LeftArrow,
                    KeyKind.RightArrow => KeyCode.RightArrow,
                    KeyKind.UpArrow => KeyCode.UpArrow,
                    KeyKind.DownArrow => KeyCode.DownArrow,
                    _ => KeyCode.None,
                };
                return code != KeyCode.None && Input.GetKeyDown(code);
            }
            catch (InvalidOperationException)
            {
                _legacyInputDisabled = true;
            }
            catch { }
        }
        return false;
    }

    private static void EnsureKeyDelegates()
    {
        if (_keyDelegatesInit) return;
        _keyDelegatesInit = true;
        try
        {
            var kbType = AccessTools.TypeByName("UnityEngine.InputSystem.Keyboard");
            var btnType = AccessTools.TypeByName("UnityEngine.InputSystem.Controls.ButtonControl");
            if (kbType == null || btnType == null) return;

            var curProp = kbType.GetProperty("current", BindingFlags.Public | BindingFlags.Static);
            var pressedProp = btnType.GetProperty("wasPressedThisFrame", BindingFlags.Public | BindingFlags.Instance);
            if (curProp == null || pressedProp == null) return;

            _getKeyboardCurrent = Expression.Lambda<Func<object>>(
                Expression.Convert(Expression.Property(null, curProp), typeof(object))).Compile();

            var pBtn = Expression.Parameter(typeof(object), "btn");
            _getButtonPressed = Expression.Lambda<Func<object, bool>>(
                Expression.Property(Expression.Convert(pBtn, btnType), pressedProp), pBtn).Compile();

            _getKeyLeftBracket = CompileKeyGetter(kbType, "leftBracketKey");
            _getKeyRightBracket = CompileKeyGetter(kbType, "rightBracketKey");
            _getKeyLeftArrow = CompileKeyGetter(kbType, "leftArrowKey");
            _getKeyRightArrow = CompileKeyGetter(kbType, "rightArrowKey");
            _getKeyUpArrow = CompileKeyGetter(kbType, "upArrowKey");
            _getKeyDownArrow = CompileKeyGetter(kbType, "downArrowKey");
        }
        catch { }
    }

    private static Func<object, object> CompileKeyGetter(Type kbType, string propName)
    {
        var prop = kbType.GetProperty(propName, BindingFlags.Public | BindingFlags.Instance);
        if (prop == null) return null;
        var pKb = Expression.Parameter(typeof(object), "kb");
        return Expression.Lambda<Func<object, object>>(
            Expression.Convert(Expression.Property(Expression.Convert(pKb, kbType), prop), typeof(object)), pKb).Compile();
    }

    // ── GameDriver 无焦点自动化接口（op="openhistory"）───────────────────────

    public static object HandleDriverCommand(JObject req)
    {
        EnsureInstalled(null);
        var inst = Instance;
        if (inst == null || inst._disposed)
        {
            return new { ok = false, op = "openhistory", error = "HistoricalCompendiumModule 未初始化" };
        }

        string action = (req?["action"]?.ToString() ?? "open").Trim().ToLowerInvariant();
        string hero = req?["hero"]?.ToString();
        string query = req?["query"]?.ToString();
        string card = req?["card"]?.ToString() ?? req?["templateId"]?.ToString();
        string version = req?["version"]?.ToString();
        string tier = req?["tier"]?.ToString();
        string enchant = req?["enchant"]?.ToString() ?? req?["enchantment"]?.ToString();

        switch (action)
        {
            case "open":
            {
                uint? mask = null;
                if (!string.IsNullOrWhiteSpace(hero))
                {
                    mask = hero.Equals("All", StringComparison.OrdinalIgnoreCase) || hero == "全部"
                        ? 0u
                        : HistoricalCardIndexStore.GetHeroMaskBit(hero);
                }

                bool explicitInspectVal = false;
                bool hasExplicitInspect = req?["inspect"] != null && bool.TryParse(req["inspect"].ToString(), out explicitInspectVal);
                bool hasInspectArgs = !string.IsNullOrWhiteSpace(card)
                    || !string.IsNullOrWhiteSpace(version)
                    || !string.IsNullOrWhiteSpace(tier)
                    || !string.IsNullOrWhiteSpace(enchant)
                    || req?["compare"] != null;
                bool wantInspect = hasExplicitInspect ? explicitInspectVal : hasInspectArgs;

                inst.Open(mask, initialCardOrQuery: null, openInspectIfTarget: false);

                if (req?["category"] != null && int.TryParse(req["category"].ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int catVal))
                {
                    inst._view?.SetCategoryFilter(catVal);
                }
                if (req?["onlyChanged"] != null && bool.TryParse(req["onlyChanged"].ToString(), out bool onlyChg))
                {
                    inst._view?.SetOnlyChangedFilter(onlyChg);
                }
                if (!string.IsNullOrWhiteSpace(query)) inst._view?.SetSearchQuery(query);

                if (wantInspect)
                {
                    if (!string.IsNullOrWhiteSpace(card))
                    {
                        inst._view?.SelectCardByTemplateIdOrQuery(card, openModal: true);
                    }
                    else
                    {
                        inst._view?.OpenInspectionModalForFirstOrSelected(query);
                    }

                    if (!string.IsNullOrWhiteSpace(version)) inst._view?.SelectRevisionByTagOrIndex(version);
                    if (!string.IsNullOrWhiteSpace(tier)) inst._view?.SelectTierByName(tier);
                    if (!string.IsNullOrWhiteSpace(enchant)) inst._view?.SelectEnchantmentByName(enchant);
                    if (req?["compare"] != null && bool.TryParse(req["compare"].ToString(), out bool cmp))
                    {
                        inst._view?.SetCompareMode(cmp);
                    }
                }
                else
                {
                    inst._view?.CloseInspectionModal(playSound: false);
                }

                return BuildDriverResponse(inst, action, ok: true);
            }
            case "inspect":
            {
                EnsureOpenForDriver(inst);
                bool opened;
                if (!string.IsNullOrWhiteSpace(card))
                {
                    opened = inst._view != null && inst._view.SelectCardByTemplateIdOrQuery(card, openModal: true);
                }
                else
                {
                    opened = inst._view != null && inst._view.OpenInspectionModalForFirstOrSelected(query);
                }

                if (opened)
                {
                    if (!string.IsNullOrWhiteSpace(version)) inst._view?.SelectRevisionByTagOrIndex(version);
                    if (!string.IsNullOrWhiteSpace(tier)) inst._view?.SelectTierByName(tier);
                    if (!string.IsNullOrWhiteSpace(enchant)) inst._view?.SelectEnchantmentByName(enchant);
                    if (req?["compare"] != null && bool.TryParse(req["compare"].ToString(), out bool cmp))
                    {
                        inst._view?.SetCompareMode(cmp);
                    }
                }
                return BuildDriverResponse(inst, action, ok: opened, extraNote: opened ? null : ("未找到可预览卡牌: " + (card ?? query ?? string.Empty)));
            }
            case "closeinspect":
            case "closemodal":
            {
                EnsureOpenForDriver(inst);
                inst._view?.CloseInspectionModal(playSound: false);
                return BuildDriverResponse(inst, action, ok: true);
            }
            case "close":
            {
                inst.Close();
                return BuildDriverResponse(inst, action, ok: true);
            }
            case "hero":
            {
                EnsureOpenForDriver(inst);
                inst._view?.SetHeroFilter(hero ?? "All");
                return BuildDriverResponse(inst, action, ok: true);
            }
            case "search":
            {
                EnsureOpenForDriver(inst);
                inst._view?.SetSearchQuery(query ?? string.Empty);
                return BuildDriverResponse(inst, action, ok: true);
            }
            case "select":
            {
                EnsureOpenForDriver(inst);
                string target = !string.IsNullOrWhiteSpace(card) ? card : query;
                bool openModal = !(req?["inspect"] != null && bool.TryParse(req["inspect"].ToString(), out bool explicitOpen) && !explicitOpen);
                bool matched = inst._view != null && inst._view.SelectCardByTemplateIdOrQuery(target, openModal: openModal);
                return BuildDriverResponse(inst, action, ok: matched, extraNote: matched ? null : ("未找到卡牌: " + target));
            }
            case "version":
            {
                EnsureInspectModalOpenForDriver(inst, card, query);
                bool matched = inst._view != null && inst._view.SelectRevisionByTagOrIndex(version);
                return BuildDriverResponse(inst, action, ok: matched, extraNote: matched ? null : ("未找到版本: " + version));
            }
            case "tier":
            {
                EnsureInspectModalOpenForDriver(inst, card, query);
                bool matched = inst._view != null && inst._view.SelectTierByName(tier);
                return BuildDriverResponse(inst, action, ok: matched);
            }
            case "enchant":
            {
                EnsureInspectModalOpenForDriver(inst, card, query);
                bool matched = inst._view != null && inst._view.SelectEnchantmentByName(enchant);
                return BuildDriverResponse(inst, action, ok: matched);
            }
            case "compare":
            {
                EnsureInspectModalOpenForDriver(inst, card, query);
                bool next = req?["enabled"] != null && bool.TryParse(req["enabled"].ToString(), out bool explicitVal)
                    ? explicitVal
                    : !(inst._view?.IsCompareMode ?? false);
                inst._view?.SetCompareMode(next);
                return BuildDriverResponse(inst, action, ok: true);
            }
            case "toggleenable":
            case "enable":
            case "restore":
            {
                EnsureInspectModalOpenForDriver(inst, card, query);
                inst._view?.ToggleEnableCurrentRevision();
                return BuildDriverResponse(inst, action, ok: true);
            }
            case "preset":
            {
                EnsureOpenForDriver(inst);
                if (!string.IsNullOrWhiteSpace(version))
                {
                    uint scopeMask = !string.IsNullOrWhiteSpace(hero) ? HistoricalCardIndexStore.GetHeroMaskBit(hero) : 0u;
                    inst._store.ApplyPreset(version, scopeMask);
                }
                return BuildDriverResponse(inst, action, ok: true);
            }
            case "clearall":
            {
                inst._store.ClearAllSelections();
                return BuildDriverResponse(inst, action, ok: true);
            }
            case "sync":
            {
                _ = inst._store.SyncFromServerAsync();
                return BuildDriverResponse(inst, action, ok: true);
            }
            case "retry":
            case "download":
            {
                EnsureOpenForDriver(inst);
                inst.TriggerPackEnsureOrDownload(showToastOnFailure: true);
                return BuildDriverResponse(inst, action, ok: true);
            }
            case "scrollbench":
            {
                EnsureOpenForDriver(inst);
                inst._view?.CloseDrawers();
                inst._view?.CloseInspectionModal(playSound: false);
                int steps = 32;
                if (req?["steps"] != null && int.TryParse(req["steps"].ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedSteps))
                {
                    steps = Mathf.Clamp(parsedSteps, 4, 200);
                }

                // 全库无筛选压测：从顶到底再回顶模拟极速甩屏
                inst._view?.SetHeroFilter("All");
                inst._view?.SetSearchQuery(string.Empty);

                var sw = Stopwatch.StartNew();
                double maxStepMs = 0.0;
                var stepSw = new Stopwatch();
                int half = Mathf.Max(2, steps / 2);
                for (int i = 0; i <= half; i++)
                {
                    float y = (float)i / half;
                    stepSw.Restart();
                    inst._view?.SetNormalizedScrollY(y);
                    stepSw.Stop();
                    if (stepSw.Elapsed.TotalMilliseconds > maxStepMs) maxStepMs = stepSw.Elapsed.TotalMilliseconds;
                }
                for (int i = half - 1; i >= 0; i--)
                {
                    float y = (float)i / half;
                    stepSw.Restart();
                    inst._view?.SetNormalizedScrollY(y);
                    stepSw.Stop();
                    if (stepSw.Elapsed.TotalMilliseconds > maxStepMs) maxStepMs = stepSw.Elapsed.TotalMilliseconds;
                }
                sw.Stop();

                var resp = BuildDriverResponseMap(inst, action, ok: true, extraNote: null);
                resp["benchSteps"] = steps;
                resp["benchTotalMs"] = Math.Round(sw.Elapsed.TotalMilliseconds, 3);
                resp["benchMaxStepMs"] = Math.Round(maxStepMs, 3);
                return resp;
            }
            case "status":
            {
                return BuildDriverResponse(inst, action, ok: true);
            }
            default:
                return new { ok = false, op = "openhistory", error = "未知 action: " + action };
        }
    }

    private static void EnsureOpenForDriver(HistoricalCompendiumModule inst)
    {
        if (!inst._isOpen)
        {
            inst.Open(heroMask: 0u, initialCardOrQuery: null, openInspectIfTarget: false);
        }
    }

    private static void EnsureInspectModalOpenForDriver(HistoricalCompendiumModule inst, string card, string query)
    {
        EnsureOpenForDriver(inst);
        if (inst._view == null) return;
        if (!string.IsNullOrWhiteSpace(card))
        {
            inst._view.SelectCardByTemplateIdOrQuery(card, openModal: true);
            return;
        }
        if (!inst._view.IsInspectModalOpen)
        {
            inst._view.OpenInspectionModalForFirstOrSelected(query);
        }
    }

    private static object BuildDriverResponse(HistoricalCompendiumModule inst, string action, bool ok, string extraNote = null)
    {
        return BuildDriverResponseMap(inst, action, ok, extraNote);
    }

    private static Dictionary<string, object> BuildDriverResponseMap(HistoricalCompendiumModule inst, string action, bool ok, string extraNote)
    {
        var map = inst._view != null
            ? inst._view.BuildTelemetrySnapshot()
            : new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["visible"] = false,
                ["indexLoaded"] = inst._store.IsLoaded,
                ["totalCards"] = inst._store.Entries?.Length ?? 0,
                ["enabledCount"] = inst._store.EnabledCount,
            };

        map["ok"] = ok;
        map["op"] = "openhistory";
        map["action"] = action;
        map["modalLocked"] = inst._modalInputHandle != null;
        map["inspectModalOpen"] = inst._view?.IsInspectModalOpen ?? false;
        map["isDownloadingPack"] = inst._store.IsDownloadingPack || inst._packDownloadInFlight;
        map["skinGeneration"] = BazaarNativeSkin.Generation;
        map["hasNativeFrame"] = BazaarNativeSkin.HasNativeFrame;
        map["hasNativeBrownPlate"] = BazaarNativeSkin.HasNativeBrownPlate;
        map["serverSynced"] = inst._store.ServerSynced;
        map["isSandboxRun"] = inst._store.IsServerSandboxRun || IsLocalSandboxRunActive();
        map["lastAppliedToActiveRun"] = inst._store.LastAppliedToActiveRun;
        map["activePresetId"] = inst._store.ActivePresetId ?? string.Empty;
        map["packPath"] = inst._store.ResolvedPackPath ?? string.Empty;
        if (!string.IsNullOrEmpty(inst._store.LastLoadError))
        {
            map["loadError"] = inst._store.LastLoadError;
        }
        if (!string.IsNullOrEmpty(extraNote))
        {
            map["error"] = extraNote;
        }

        // 附带主菜单与选英雄页 1:1 克隆按钮挂点实况（便于自动化校验图 1 / 图 2）
        var entryStatus = NativeMenuEmbedModule.Instance?.GetHistoryEntryButtonStatus();
        if (entryStatus.HasValue)
        {
            map["mainMenuEntryFound"] = entryStatus.Value.MainMenuFound;
            map["mainMenuEntryActive"] = entryStatus.Value.MainMenuActive;
            map["heroSelectEntryFound"] = entryStatus.Value.HeroSelectFound;
            map["heroSelectEntryActive"] = entryStatus.Value.HeroSelectActive;
        }

        return map;
    }
}
