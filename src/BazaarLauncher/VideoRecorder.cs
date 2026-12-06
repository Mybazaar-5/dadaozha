using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Newtonsoft.Json.Linq;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

namespace BazaarLauncher;

/// <summary>
/// 进程内视频录制器（协同 GameDriver 与 AudioRecorder）：
///   - mode="gfxcapture"：由游戏进程自身在相同 Desktop 下拉起 ffmpeg，直接绑定本进程窗口 HWND 录制（解决跨虚拟桌面看不到窗口的问题）；
///   - mode="readback"：基于 Unity WaitForEndOfFrame + ScreenCapture.CaptureScreenshotIntoRenderTexture + AsyncGPUReadback，
///     配合 8 帧预分配缓冲池与墙钟 CFR 60fps 帧槽对齐，直接推流给 ffmpeg stdin（零桌面/焦点/边框依赖，100% 原生分辨率无损画质）。
/// </summary>
internal static class VideoRecorder
{
    private const int PoolSize = 8;
    private const int RtPoolSize = 3;

    private sealed class FramePacket
    {
        public byte[] Buffer;
        public int ByteCount;
        public long CaptureTicks;
    }

    private static readonly object _lock = new();

    private static volatile bool _isRecording;
    private static volatile bool _stopRequested;
    private static string _mode = "gfxcapture";
    private static string _outputPath = string.Empty;
    private static string _ffmpegPath = "ffmpeg";
    private static string _encoder = "libx264";
    private static int _targetFps = 60;
    private static int _width;
    private static int _height;
    private static bool _vflip;
    private static long _startedTicks;
    private static long _capturedFrames;
    private static long _writtenFrames;
    private static long _droppedFrames;
    private static long _duplicatedFrames;
    private static string _lastError;
    private static string _ffmpegStderrTail = string.Empty;

    private static Process _ffmpegProc;
    private static System.Threading.Thread _pipeThread;
    private static AutoResetEvent _frameSignal;
    private static readonly ConcurrentQueue<FramePacket> _readyQueue = new();
    private static readonly ConcurrentQueue<byte[]> _freeBuffers = new();
    private static RenderTexture[] _rtPool;
    private static int _rtCursor;
    private static int _inFlightReadbacks;
    private static Coroutine _captureCoroutine;

    // ── Win32 窗口枚举（仅查本进程在当前 Desktop 的窗口） ─────────────────────

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder sb, int maxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder sb, int maxCount);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT r);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out RECT r);

    internal static object HandleCommand(JObject req)
    {
        string action = ((string)req?["action"] ?? (string)req?["cmd"] ?? "status").Trim().ToLowerInvariant();
        return action switch
        {
            "start" => Start(req),
            "stop" => Stop(),
            "status" => GetStatus(),
            "diag" => GetDiagnostics(),
            _ => new { ok = false, op = "videorec", error = "unknown videorec action: " + action }
        };
    }

    internal static object GetDiagnostics()
    {
        var wins = EnumOwnWindows(out IntPtr bestHwnd);
        return new
        {
            ok = true,
            op = "videorec",
            pid = Process.GetCurrentProcess().Id,
            screenWidth = Screen.width,
            screenHeight = Screen.height,
            fullScreenMode = Screen.fullScreenMode.ToString(),
            bestHwnd = $"0x{bestHwnd.ToInt64():X}",
            bestHwndDec = bestHwnd.ToInt64(),
            windows = wins
        };
    }

    internal static object GetStatus()
    {
        lock (_lock)
        {
            double wallSec = _isRecording && _startedTicks > 0
                ? (Stopwatch.GetTimestamp() - _startedTicks) / (double)Stopwatch.Frequency
                : 0.0;
            bool procAlive = false;
            try { procAlive = _ffmpegProc != null && !_ffmpegProc.HasExited; } catch { }

            return new
            {
                ok = true,
                op = "videorec",
                recording = _isRecording,
                mode = _mode,
                path = _outputPath,
                width = _width,
                height = _height,
                targetFps = _targetFps,
                encoder = _encoder,
                vflip = _vflip,
                wallElapsedSec = Math.Round(wallSec, 4),
                capturedFrames = Volatile.Read(ref _capturedFrames),
                writtenFrames = Volatile.Read(ref _writtenFrames),
                droppedFrames = Volatile.Read(ref _droppedFrames),
                duplicatedFrames = Volatile.Read(ref _duplicatedFrames),
                inFlightReadbacks = Volatile.Read(ref _inFlightReadbacks),
                ffmpegAlive = procAlive,
                error = _lastError
            };
        }
    }

    internal static object Start(JObject req)
    {
        lock (_lock)
        {
            if (_isRecording)
                return new { ok = false, op = "videorec", error = "already recording to: " + _outputPath };

            string requestedPath = (string)req?["path"];
            if (string.IsNullOrWhiteSpace(requestedPath))
                return new { ok = false, op = "videorec", error = "path is required" };

            string resolvedPath = Path.GetFullPath(requestedPath.Trim());
            try
            {
                string dir = Path.GetDirectoryName(resolvedPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            }
            catch (Exception ex)
            {
                return new { ok = false, op = "videorec", error = "mkdir failed: " + ex.Message };
            }

            string mode = ((string)req?["mode"] ?? "gfxcapture").Trim().ToLowerInvariant();
            string ffPath = (string)req?["ffmpegPath"];
            _ffmpegPath = string.IsNullOrWhiteSpace(ffPath) ? "ffmpeg" : ffPath.Trim();
            _targetFps = Math.Clamp((int?)req?["fps"] ?? 60, 15, 120);
            _encoder = ((string)req?["encoder"] ?? "libx264").Trim().ToLowerInvariant();
            int crf = Math.Clamp((int?)req?["crf"] ?? 12, 0, 35);
            string preset = ((string)req?["preset"] ?? (_encoder == "libx264" ? "ultrafast" : "speed")).Trim();
            _vflip = (bool?)req?["vflip"] ?? false;
            _outputPath = resolvedPath;
            _mode = mode;
            _width = Screen.width;
            _height = Screen.height;
            _lastError = null;
            _ffmpegStderrTail = string.Empty;
            _stopRequested = false;
            Volatile.Write(ref _capturedFrames, 0);
            Volatile.Write(ref _writtenFrames, 0);
            Volatile.Write(ref _droppedFrames, 0);
            Volatile.Write(ref _duplicatedFrames, 0);
            Volatile.Write(ref _inFlightReadbacks, 0);

            if (mode == "gfxcapture")
            {
                return StartGfxCaptureLocked(resolvedPath, crf, preset);
            }
            if (mode == "readback")
            {
                return StartReadbackLocked(resolvedPath, crf, preset);
            }
            return new { ok = false, op = "videorec", error = "unknown mode: " + mode + " (expected gfxcapture|readback)" };
        }
    }

    private static object StartGfxCaptureLocked(string outPath, int crf, string preset)
    {
        EnumOwnWindows(out IntPtr bestHwnd);
        string srcSpec = bestHwnd != IntPtr.Zero
            ? $"gfxcapture=hwnd={bestHwnd.ToInt64()}:max_framerate={_targetFps}:capture_cursor=0,hwdownload,format=bgra"
            : $"gfxcapture=window_exe=TheBazaar.exe:max_framerate={_targetFps}:capture_cursor=0,hwdownload,format=bgra";

        string encArgs = BuildEncoderArgs(_encoder, crf, preset);
        string args = $"-y -hide_banner -f lavfi -i \"{srcSpec}\" {encArgs} -pix_fmt yuv420p \"{outPath}\"";

        if (!LaunchFfmpegLocked(args, redirectStdin: true, out string launchErr))
        {
            return new { ok = false, op = "videorec", error = launchErr };
        }

        _startedTicks = Stopwatch.GetTimestamp();
        _isRecording = true;

        BazaarLauncherPlugin.Log?.LogInfo($"[VideoRec] gfxcapture 已启动 -> {outPath} (hwnd=0x{bestHwnd.ToInt64():X}, fps={_targetFps}, enc={_encoder})");
        return new
        {
            ok = true,
            op = "videorec",
            action = "start",
            mode = "gfxcapture",
            path = outPath,
            hwnd = $"0x{bestHwnd.ToInt64():X}",
            width = _width,
            height = _height,
            targetFps = _targetFps,
            encoder = _encoder
        };
    }

    private static object StartReadbackLocked(string outPath, int crf, string preset)
    {
        if (GameDriver.Instance == null)
            return new { ok = false, op = "videorec", error = "GameDriver MonoBehaviour unavailable" };

        int w = Screen.width;
        int h = Screen.height;
        if (w <= 0 || h <= 0)
            return new { ok = false, op = "videorec", error = $"invalid Screen dimensions {w}x{h}" };

        _width = w;
        _height = h;
        int frameBytes = checked(w * h * 4);

        while (_readyQueue.TryDequeue(out _)) { }
        while (_freeBuffers.TryDequeue(out _)) { }
        for (int i = 0; i < PoolSize; i++)
        {
            _freeBuffers.Enqueue(new byte[frameBytes]);
        }

        ReleaseRtPoolLocked();
        _rtPool = new RenderTexture[RtPoolSize];
        for (int i = 0; i < RtPoolSize; i++)
        {
            var rt = new RenderTexture(w, h, 0, RenderTextureFormat.ARGB32)
            {
                name = $"BazaarVideoRecRT_{i}",
                hideFlags = HideFlags.HideAndDontSave
            };
            rt.Create();
            _rtPool[i] = rt;
        }
        _rtCursor = 0;

        string vf = _vflip ? "-vf vflip " : string.Empty;
        string encArgs = BuildEncoderArgs(_encoder, crf, preset);
        string args = $"-y -hide_banner -f rawvideo -pix_fmt rgba -s {w}x{h} -r {_targetFps} -i pipe:0 {vf}{encArgs} -pix_fmt yuv420p \"{outPath}\"";

        if (!LaunchFfmpegLocked(args, redirectStdin: true, out string launchErr))
        {
            ReleaseRtPoolLocked();
            while (_freeBuffers.TryDequeue(out _)) { }
            return new { ok = false, op = "videorec", error = launchErr };
        }

        _frameSignal?.Dispose();
        _frameSignal = new AutoResetEvent(false);

        _startedTicks = Stopwatch.GetTimestamp();
        _isRecording = true;

        _pipeThread = new System.Threading.Thread(ReadbackPipeLoop)
        {
            Name = "BazaarVideoRecPipe",
            IsBackground = true,
            Priority = System.Threading.ThreadPriority.AboveNormal
        };
        _pipeThread.Start();

        _captureCoroutine = GameDriver.Instance.StartCoroutine(CaptureEndOfFrameLoop());

        BazaarLauncherPlugin.Log?.LogInfo($"[VideoRec] readback 已启动 -> {outPath} ({w}x{h}@{_targetFps}fps, enc={_encoder}, vflip={_vflip})");
        return new
        {
            ok = true,
            op = "videorec",
            action = "start",
            mode = "readback",
            path = outPath,
            width = w,
            height = h,
            targetFps = _targetFps,
            encoder = _encoder,
            vflip = _vflip
        };
    }

    internal sealed class PendingStopState
    {
        public System.Threading.Thread PipeThread;
        public AutoResetEvent Signal;
        public Process FfmpegProc;
        public string Mode;
        public string OutputPath;
        public int Width;
        public int Height;
        public int TargetFps;
        public long StartedTicks;
    }

    internal static object Stop()
    {
        var pending = BeginStopOnMain();
        if (pending == null)
            return new { ok = false, op = "videorec", error = "not recording" };
        return FinalizeStopOffMain(pending);
    }

    /// <summary>第一阶段（必须在 Unity 主线程执行，耗时 <1ms）：停协程、释放 RT、摘除句柄。</summary>
    internal static PendingStopState BeginStopOnMain()
    {
        lock (_lock)
        {
            if (!_isRecording)
                return null;

            _stopRequested = true;
            _isRecording = false;

            if (_captureCoroutine != null && GameDriver.Instance != null)
            {
                try { GameDriver.Instance.StopCoroutine(_captureCoroutine); } catch { }
                _captureCoroutine = null;
            }

            var st = new PendingStopState
            {
                PipeThread = _pipeThread,
                Signal = _frameSignal,
                FfmpegProc = _ffmpegProc,
                Mode = _mode,
                OutputPath = _outputPath,
                Width = _width,
                Height = _height,
                TargetFps = _targetFps,
                StartedTicks = _startedTicks,
            };

            _pipeThread = null;
            _frameSignal = null;
            _ffmpegProc = null;

            ReleaseRtPoolLocked();
            return st;
        }
    }

    /// <summary>第二阶段（在后台线程执行，绝不阻塞 Unity 主线程）：排空管道并等 ffmpeg 写完 MP4 moov atom。</summary>
    internal static object FinalizeStopOffMain(PendingStopState st)
    {
        if (st == null)
            return new { ok = false, op = "videorec", error = "not recording" };

        if (st.Mode == "readback")
        {
            try { st.Signal?.Set(); } catch { }
            try { st.PipeThread?.Join(12000); } catch { }
            try { st.Signal?.Dispose(); } catch { }
        }
        else if (st.Mode == "gfxcapture")
        {
            try
            {
                if (st.FfmpegProc != null && !st.FfmpegProc.HasExited)
                {
                    st.FfmpegProc.StandardInput.Write("q");
                    st.FfmpegProc.StandardInput.Flush();
                    st.FfmpegProc.StandardInput.Close();
                }
            }
            catch { }
        }

        int exitCode = -1;
        bool exited = true;
        if (st.FfmpegProc != null)
        {
            try
            {
                exited = st.FfmpegProc.WaitForExit(15000);
                if (!exited)
                {
                    try { st.FfmpegProc.Kill(); } catch { }
                }
                else
                {
                    exitCode = st.FfmpegProc.ExitCode;
                }
            }
            catch (Exception ex) { _lastError ??= ex.Message; }
            try { st.FfmpegProc.Dispose(); } catch { }
        }

        while (_readyQueue.TryDequeue(out _)) { }
        while (_freeBuffers.TryDequeue(out _)) { }

        double wallSec = st.StartedTicks > 0
            ? (Stopwatch.GetTimestamp() - st.StartedTicks) / (double)Stopwatch.Frequency
            : 0.0;
        long fileSize = 0;
        try { if (File.Exists(st.OutputPath)) fileSize = new FileInfo(st.OutputPath).Length; } catch { }

        BazaarLauncherPlugin.Log?.LogInfo(
            $"[VideoRec] 停止录制 ({st.Mode}) -> {st.OutputPath} | wall={wallSec:F2}s, exit={exitCode}, bytes={fileSize}, cap={_capturedFrames}, written={_writtenFrames}, dup={_duplicatedFrames}, drop={_droppedFrames}");

        return new
        {
            ok = exited && exitCode == 0 && fileSize > 0 && string.IsNullOrEmpty(_lastError),
            op = "videorec",
            action = "stop",
            mode = st.Mode,
            path = st.OutputPath,
            width = st.Width,
            height = st.Height,
            targetFps = st.TargetFps,
            wallElapsedSec = Math.Round(wallSec, 4),
            capturedFrames = Volatile.Read(ref _capturedFrames),
            writtenFrames = Volatile.Read(ref _writtenFrames),
            duplicatedFrames = Volatile.Read(ref _duplicatedFrames),
            droppedFrames = Volatile.Read(ref _droppedFrames),
            fileSizeBytes = fileSize,
            ffmpegExitCode = exitCode,
            ffmpegExited = exited,
            error = _lastError,
            ffmpegStderrTail = _ffmpegStderrTail
        };
    }

    internal static void ForceStopIfRunning()
    {
        try
        {
            if (_isRecording) Stop();
        }
        catch { }
    }

    private static IEnumerator CaptureEndOfFrameLoop()
    {
        var waitEof = new WaitForEndOfFrame();
        while (_isRecording && !_stopRequested)
        {
            yield return waitEof;
            if (!_isRecording || _stopRequested) yield break;
            if (_rtPool == null || _rtPool.Length == 0) yield break;

            if (Volatile.Read(ref _inFlightReadbacks) >= RtPoolSize)
            {
                Interlocked.Increment(ref _droppedFrames);
                continue;
            }

            RenderTexture rt = _rtPool[_rtCursor % _rtPool.Length];
            _rtCursor++;
            if (rt == null) continue;

            try
            {
                long capTicks = Stopwatch.GetTimestamp();
                ScreenCapture.CaptureScreenshotIntoRenderTexture(rt);
                Interlocked.Increment(ref _inFlightReadbacks);
                AsyncGPUReadback.Request(rt, 0, TextureFormat.RGBA32, req => OnReadbackCompleted(req, capTicks));
            }
            catch (Exception ex)
            {
                Interlocked.Decrement(ref _inFlightReadbacks);
                _lastError = ex.Message;
            }
        }
    }

    private static void OnReadbackCompleted(AsyncGPUReadbackRequest req, long capTicks)
    {
        Interlocked.Decrement(ref _inFlightReadbacks);
        if (!_isRecording || _stopRequested) return;
        if (req.hasError)
        {
            Interlocked.Increment(ref _droppedFrames);
            return;
        }

        if (!_freeBuffers.TryDequeue(out byte[] buf))
        {
            Interlocked.Increment(ref _droppedFrames);
            return;
        }

        try
        {
            NativeArray<byte> data = req.GetData<byte>();
            int len = Math.Min(data.Length, buf.Length);
            NativeArray<byte>.Copy(data, buf, len);
            _readyQueue.Enqueue(new FramePacket { Buffer = buf, ByteCount = len, CaptureTicks = capTicks });
            Interlocked.Increment(ref _capturedFrames);
            try { _frameSignal?.Set(); } catch { }
        }
        catch (Exception ex)
        {
            _freeBuffers.Enqueue(buf);
            _lastError = ex.Message;
        }
    }

    private static void ReadbackPipeLoop()
    {
        byte[] lastFrameCopy = null;
        int lastFrameLen = 0;
        long written = 0;
        double ticksPerFrame = Stopwatch.Frequency / (double)_targetFps;

        try
        {
            Stream stdin = _ffmpegProc.StandardInput.BaseStream;

            while (true)
            {
                if (_readyQueue.TryDequeue(out FramePacket pkt))
                {
                    if (lastFrameCopy == null || lastFrameCopy.Length < pkt.ByteCount)
                        lastFrameCopy = new byte[pkt.ByteCount];

                    long targetSlot = Math.Max(written + 1, (long)Math.Round((pkt.CaptureTicks - _startedTicks) / ticksPerFrame));
                    // 限制单次补帧最多 15 帧防瞬时卡顿写爆
                    long gap = Math.Min(targetSlot - written, 15);
                    if (gap > 1 && lastFrameLen > 0)
                    {
                        for (long g = 1; g < gap; g++)
                        {
                            stdin.Write(lastFrameCopy, 0, lastFrameLen);
                            written++;
                            Interlocked.Increment(ref _duplicatedFrames);
                        }
                    }

                    stdin.Write(pkt.Buffer, 0, pkt.ByteCount);
                    written++;
                    Volatile.Write(ref _writtenFrames, written);

                    Buffer.BlockCopy(pkt.Buffer, 0, lastFrameCopy, 0, pkt.ByteCount);
                    lastFrameLen = pkt.ByteCount;
                    _freeBuffers.Enqueue(pkt.Buffer);
                    continue;
                }

                if (_stopRequested && _readyQueue.IsEmpty)
                {
                    break;
                }

                _frameSignal?.WaitOne(15);
            }

            stdin.Flush();
            stdin.Close();
        }
        catch (Exception ex)
        {
            _lastError = ex.GetType().Name + ": " + ex.Message;
            BazaarLauncherPlugin.Log?.LogError("[VideoRec] Pipe 写入异常: " + ex);
        }
    }

    private static bool LaunchFfmpegLocked(string arguments, bool redirectStdin, out string error)
    {
        error = null;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = _ffmpegPath,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = redirectStdin,
                RedirectStandardOutput = false,
                RedirectStandardError = true
            };
            var proc = new Process { StartInfo = psi };
            var stderrSb = new StringBuilder();
            proc.ErrorDataReceived += (_, e) =>
            {
                if (e.Data == null) return;
                lock (stderrSb)
                {
                    if (stderrSb.Length > 4000) stderrSb.Remove(0, stderrSb.Length - 2000);
                    stderrSb.AppendLine(e.Data);
                    _ffmpegStderrTail = stderrSb.ToString();
                }
            };
            if (!proc.Start())
            {
                error = "failed to start ffmpeg process";
                return false;
            }
            proc.BeginErrorReadLine();
            _ffmpegProc = proc;
            return true;
        }
        catch (Exception ex)
        {
            error = "launch ffmpeg failed: " + ex.Message;
            return false;
        }
    }

    private static string BuildEncoderArgs(string enc, int crf, string preset)
    {
        if (enc == "h264_amf")
        {
            return $"-c:v h264_amf -quality speed -rc cqp -qp_i {crf} -qp_p {crf}";
        }
        return $"-c:v libx264 -preset {preset} -crf {crf}";
    }

    private static void ReleaseRtPoolLocked()
    {
        if (_rtPool == null) return;
        for (int i = 0; i < _rtPool.Length; i++)
        {
            try
            {
                if (_rtPool[i] != null)
                {
                    _rtPool[i].Release();
                    UnityEngine.Object.Destroy(_rtPool[i]);
                }
            }
            catch { }
        }
        _rtPool = null;
    }

    private static List<object> EnumOwnWindows(out IntPtr bestHwnd)
    {
        uint myPid = (uint)Process.GetCurrentProcess().Id;
        var list = new List<object>();
        IntPtr best = IntPtr.Zero;
        int bestArea = -1;

        EnumWindows((h, _) =>
        {
            GetWindowThreadProcessId(h, out uint pid);
            if (pid != myPid) return true;
            var title = new StringBuilder(256); GetWindowText(h, title, 256);
            var cls = new StringBuilder(256); GetClassName(h, cls, 256);
            bool vis = IsWindowVisible(h);
            bool min = IsIconic(h);
            GetWindowRect(h, out RECT wr);
            GetClientRect(h, out RECT cr);
            int cw = cr.Right - cr.Left;
            int ch = cr.Bottom - cr.Top;
            list.Add(new
            {
                hwnd = $"0x{h.ToInt64():X}",
                visible = vis,
                minimized = min,
                title = title.ToString(),
                className = cls.ToString(),
                winSize = $"{wr.Right - wr.Left}x{wr.Bottom - wr.Top}",
                clientSize = $"{cw}x{ch}"
            });
            if (vis && !min && (cls.ToString() == "UnityWndClass" || cw * ch > bestArea))
            {
                best = h;
                bestArea = cw * ch;
            }
            return true;
        }, IntPtr.Zero);

        bestHwnd = best;
        return list;
    }
}
