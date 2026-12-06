using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using FMOD;
using FMOD.Studio;
using FMODUnity;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace BazaarLauncher;

/// <summary>
/// 游戏内无损音频录制器（方案 A · FMOD 2.x DSP_PROCESS_CALLBACK 升级版）：
/// 通过 FMODUnity.RuntimeManager.CoreSystem.getMasterChannelGroup 在主总线挂入自定义透传 DSP，
/// 使用 FMOD 2.x 现代 PROCESS_QUERY / PROCESS_PERFORM 回调确保拿到真实声道数与块长度，
/// 在音频混音线程零 GC 拷贝采样至无锁 SPSC 环形缓冲，由后台线程异步落盘为 32-bit IEEE Float WAV。
/// 回调委托以静态只读字段永久保持强引用，避免 Native 回调期间被 GC 回收导致崩溃。
/// </summary>
internal static class AudioRecorder
{
    // 2^20 = 1,048,576 floats ≈ 4 MB（48kHz 立体声下可缓冲 ~10.9 秒，抗磁盘抖动零丢帧）
    private const int RingCapacity = 1 << 20;
    private const int RingMask = RingCapacity - 1;

    // 音频线程专用预分配暂存区（零 GC 分配）
    private static readonly float[] _callbackScratch = new float[65536];
    private static readonly float[] _ring = new float[RingCapacity];

    // 强引用委托，严禁在 DSP 存活期间被 GC 回收
    private static readonly DSP_PROCESS_CALLBACK _processCallback = OnDspProcess;

    private static readonly object _lifecycleLock = new();

    private static volatile bool _isRecording;
    private static volatile int _capturing;
    private static volatile bool _stopRequested;

    private static long _writePos;
    private static long _readPos;
    private static long _droppedSamples;
    private static long _callbackCount;
    private static long _activeCallbacks;
    private static long _idleCallbacks;
    private static int _actualChannels;
    private static int _firstBlockLength;
    private static int _firstInChannels;
    private static float _peakAbs;

    private static DSP _dsp;
    private static ChannelGroup _masterGroup;
    private static bool _dspAttached;
    private static uint _sdkVersionUsed;
    private static string _dspPosition = "head";

    private static System.Threading.Thread _writerThread;
    private static AutoResetEvent _dataSignal;
    private static string _outputPath = string.Empty;
    private static int _sampleRate = 48000;
    private static int _fallbackChannels = 2;
    private static long _samplesWritten;
    private static long _bytesWritten;
    private static string _writerError;
    private static long _startedTimestamp;

    internal static object HandleCommand(JObject req)
    {
        string action = ((string)req?["action"] ?? (string)req?["cmd"] ?? "status").Trim().ToLowerInvariant();
        return action switch
        {
            "start" => Start((string)req?["path"], (string)req?["position"], (bool?)req?["forceUnmute"] ?? true),
            "stop" => Stop(),
            "status" => GetStatus(),
            "diag" => GetDiagnostics(),
            "unmute" => ForceUnmuteNow(),
            _ => new { ok = false, op = "audiorec", error = "unknown audiorec action: " + action + " (expected start|stop|status|diag|unmute)" }
        };
    }

    internal static object ForceUnmuteNow()
    {
        try
        {
            if (!SafeIsFmodInitialized())
                return new { ok = false, op = "audiorec", error = "FMOD not initialized" };

            try { Application.runInBackground = true; } catch { }
            try { RuntimeManager.MuteAllEvents(false); } catch { }
            try { RuntimeManager.PauseAllEvents(false); } catch { }
            try { RuntimeManager.CoreSystem.mixerResume(); } catch { }

            try
            {
                if (RuntimeManager.StudioSystem.getBus("bus:/", out Bus bus) == RESULT.OK)
                {
                    bus.setMute(false);
                    bus.setPaused(false);
                }
            }
            catch { }

            try
            {
                if (RuntimeManager.CoreSystem.getMasterChannelGroup(out ChannelGroup cg) == RESULT.OK && cg.hasHandle())
                {
                    cg.setMute(false);
                    cg.setPaused(false);
                }
            }
            catch { }

            return new { ok = true, op = "audiorec", action = "unmute", diag = GetDiagnostics() };
        }
        catch (Exception ex)
        {
            return new { ok = false, op = "audiorec", error = ex.GetType().Name + ": " + ex.Message };
        }
    }

    internal static object GetDiagnostics()
    {
        bool fmodInit = SafeIsFmodInitialized();
        if (!fmodInit)
        {
            return new { ok = true, fmodInitialized = false, isFocused = Application.isFocused, runInBackground = Application.runInBackground };
        }

        FMOD.System core = RuntimeManager.CoreSystem;
        core.getOutput(out OUTPUTTYPE outType);
        core.getDriver(out int driverIdx);
        core.getNumDrivers(out int numDrivers);
        string driverName = string.Empty;
        int drvRate = 0;
        SPEAKERMODE drvMode = SPEAKERMODE.DEFAULT;
        int drvCh = 0;
        try
        {
            if (numDrivers > 0 && driverIdx >= 0)
                core.getDriverInfo(driverIdx, out driverName, 128, out _, out drvRate, out drvMode, out drvCh);
        }
        catch { }

        core.getSoftwareFormat(out int sr, out SPEAKERMODE swMode, out int rawSpeakers);
        core.getDSPBufferSize(out uint dspBufLen, out int dspNumBufs);
        core.getChannelsPlaying(out int chAll, out int chReal);

        float busVol = -1f, busFinalVol = -1f;
        bool busMute = false, busPaused = false;
        string busResStr = "N/A";
        try
        {
            RESULT br = RuntimeManager.StudioSystem.getBus("bus:/", out Bus masterBus);
            busResStr = br.ToString();
            if (br == RESULT.OK)
            {
                masterBus.getVolume(out busVol, out busFinalVol);
                masterBus.getMute(out busMute);
                masterBus.getPaused(out busPaused);
            }
        }
        catch (Exception ex) { busResStr = ex.Message; }

        float cgVol = -1f, cgAud = -1f;
        bool cgMute = false, cgPaused = false, cgPlaying = false;
        int cgNumDsps = -1, cgNumGroups = -1, cgNumCh = -1;
        try
        {
            if (core.getMasterChannelGroup(out ChannelGroup cg) == RESULT.OK && cg.hasHandle())
            {
                cg.getVolume(out cgVol);
                cg.getAudibility(out cgAud);
                cg.getMute(out cgMute);
                cg.getPaused(out cgPaused);
                cg.isPlaying(out cgPlaying);
                cg.getNumDSPs(out cgNumDsps);
                cg.getNumGroups(out cgNumGroups);
                cg.getNumChannels(out cgNumCh);
            }
        }
        catch { }

        bool rmMuted = false;
        try { rmMuted = RuntimeManager.IsMuted; } catch { }

        return new
        {
            ok = true,
            fmodInitialized = true,
            isFocused = Application.isFocused,
            runInBackground = Application.runInBackground,
            runtimeManagerIsMuted = rmMuted,
            outputType = outType.ToString(),
            driverIdx,
            numDrivers,
            driverName,
            driverRate = drvRate,
            driverSpeakerMode = drvMode.ToString(),
            driverChannels = drvCh,
            softwareSampleRate = sr,
            softwareSpeakerMode = swMode.ToString(),
            softwareRawSpeakers = rawSpeakers,
            dspBufferLength = dspBufLen,
            dspNumBuffers = dspNumBufs,
            channelsPlayingAll = chAll,
            channelsPlayingReal = chReal,
            studioMasterBus = new { result = busResStr, volume = busVol, finalVolume = busFinalVol, mute = busMute, paused = busPaused },
            coreMasterGroup = new { volume = cgVol, audibility = cgAud, mute = cgMute, paused = cgPaused, playing = cgPlaying, numDsps = cgNumDsps, numGroups = cgNumGroups, numChannels = cgNumCh },
            lastCaptureStats = new
            {
                firstBlockLength = Volatile.Read(ref _firstBlockLength),
                firstInChannels = Volatile.Read(ref _firstInChannels),
                callbackCount = Volatile.Read(ref _callbackCount),
                activeCallbacks = Volatile.Read(ref _activeCallbacks),
                idleCallbacks = Volatile.Read(ref _idleCallbacks),
                peakAbs = Math.Round(_peakAbs, 6)
            }
        };
    }

    internal static object GetStatus()
    {
        lock (_lifecycleLock)
        {
            int ch = Volatile.Read(ref _actualChannels);
            if (ch <= 0) ch = _fallbackChannels;
            long samples = Volatile.Read(ref _samplesWritten);
            long frames = ch > 0 ? samples / ch : 0;
            double durationSec = _sampleRate > 0 ? (double)frames / _sampleRate : 0.0;
            double wallSec = _isRecording && _startedTimestamp > 0
                ? (Stopwatch.GetTimestamp() - _startedTimestamp) / (double)Stopwatch.Frequency
                : durationSec;
            float peak = _peakAbs;
            double peakDb = peak > 1e-9f ? 20.0 * Math.Log10(peak) : -180.0;

            return new
            {
                ok = true,
                op = "audiorec",
                recording = _isRecording,
                path = _outputPath,
                sampleRate = _sampleRate,
                channels = ch,
                totalFrames = frames,
                durationSec = Math.Round(durationSec, 4),
                wallElapsedSec = Math.Round(wallSec, 4),
                bytesWritten = Volatile.Read(ref _bytesWritten),
                peakAbs = Math.Round(peak, 6),
                peakDb = Math.Round(peakDb, 2),
                droppedSamples = Volatile.Read(ref _droppedSamples),
                callbackCount = Volatile.Read(ref _callbackCount),
                activeCallbacks = Volatile.Read(ref _activeCallbacks),
                idleCallbacks = Volatile.Read(ref _idleCallbacks),
                firstBlockLength = Volatile.Read(ref _firstBlockLength),
                firstInChannels = Volatile.Read(ref _firstInChannels),
                sdkVersionUsed = _sdkVersionUsed,
                position = _dspPosition,
                writerError = _writerError,
                fmodInitialized = SafeIsFmodInitialized()
            };
        }
    }

    internal static object Start(string requestedPath, string position = null, bool forceUnmute = true)
    {
        lock (_lifecycleLock)
        {
            if (_isRecording)
            {
                return new
                {
                    ok = false,
                    op = "audiorec",
                    error = "already recording to: " + _outputPath,
                    path = _outputPath
                };
            }

            if (!SafeIsFmodInitialized())
            {
                return new { ok = false, op = "audiorec", error = "FMOD RuntimeManager is not initialized yet" };
            }

            if (forceUnmute)
            {
                ForceUnmuteNow();
            }

            string resolvedPath = ResolveOutputPath(requestedPath);
            try
            {
                string dir = Path.GetDirectoryName(resolvedPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            }
            catch (Exception ex)
            {
                return new { ok = false, op = "audiorec", error = "failed to create output directory: " + ex.Message };
            }

            FMOD.System core = RuntimeManager.CoreSystem;
            RESULT fmtRes = core.getSoftwareFormat(out int sr, out SPEAKERMODE speakerMode, out int rawSpeakers);
            if (fmtRes != RESULT.OK || sr <= 0)
            {
                sr = 48000;
            }
            _sampleRate = sr;
            _fallbackChannels = InferChannels(speakerMode, rawSpeakers);

            RESULT masterRes = core.getMasterChannelGroup(out ChannelGroup master);
            if (masterRes != RESULT.OK || !master.hasHandle())
            {
                return new { ok = false, op = "audiorec", error = $"getMasterChannelGroup failed: {masterRes}" };
            }

            // 创建现代 FMOD 2.x 透传 DSP（使用 process 回调，同时兼容 PROCESS_QUERY 与 PROCESS_PERFORM）
            byte[] nameBuf = new byte[32];
            byte[] nameBytes = Encoding.ASCII.GetBytes("BazaarAudioRec");
            Buffer.BlockCopy(nameBytes, 0, nameBuf, 0, Math.Min(nameBytes.Length, 31));

            DSP createdDsp = default;
            RESULT createRes = RESULT.ERR_INTERNAL;
            uint usedSdk = 0;
            uint[] sdkCandidates = { 110u, 0u };
            foreach (uint sdkVer in sdkCandidates)
            {
                var desc = new DSP_DESCRIPTION
                {
                    pluginsdkversion = sdkVer,
                    name = nameBuf,
                    version = 0x00010000u,
                    numinputbuffers = 1,
                    numoutputbuffers = 1,
                    process = _processCallback
                };
                createRes = core.createDSP(ref desc, out createdDsp);
                if (createRes == RESULT.OK && createdDsp.hasHandle())
                {
                    usedSdk = sdkVer;
                    break;
                }
            }

            if (createRes != RESULT.OK || !createdDsp.hasHandle())
            {
                return new { ok = false, op = "audiorec", error = $"createDSP failed: {createRes}" };
            }

            // 重置无锁环形缓冲与统计状态
            Volatile.Write(ref _writePos, 0);
            Volatile.Write(ref _readPos, 0);
            Volatile.Write(ref _droppedSamples, 0);
            Volatile.Write(ref _callbackCount, 0);
            Volatile.Write(ref _activeCallbacks, 0);
            Volatile.Write(ref _idleCallbacks, 0);
            Volatile.Write(ref _actualChannels, 0);
            Volatile.Write(ref _firstBlockLength, 0);
            Volatile.Write(ref _firstInChannels, 0);
            Volatile.Write(ref _samplesWritten, 0);
            Volatile.Write(ref _bytesWritten, 0);
            _peakAbs = 0f;
            _writerError = null;
            _stopRequested = false;
            _outputPath = resolvedPath;
            _sdkVersionUsed = usedSdk;

            string posNorm = string.Equals(position?.Trim(), "tail", StringComparison.OrdinalIgnoreCase) ? "tail" : "head";
            _dspPosition = posNorm;
            int dspIndex = posNorm == "tail" ? CHANNELCONTROL_DSP_INDEX.TAIL : CHANNELCONTROL_DSP_INDEX.HEAD;

            _dataSignal?.Dispose();
            _dataSignal = new AutoResetEvent(false);

            // 启动后台写盘线程
            _writerThread = new System.Threading.Thread(WriterLoop)
            {
                Name = "BazaarAudioRecWriter",
                IsBackground = true,
                Priority = System.Threading.ThreadPriority.AboveNormal
            };
            _writerThread.Start(resolvedPath);

            // 先开启采集标志，再挂入主总线 DSP（HEAD = 索引 0，主总线末端输出前，忠实捕获最终混音）
            _startedTimestamp = Stopwatch.GetTimestamp();
            _capturing = 1;

            RESULT addRes = master.addDSP(dspIndex, createdDsp);
            if (addRes != RESULT.OK)
            {
                _capturing = 0;
                _stopRequested = true;
                try { _dataSignal?.Set(); } catch { }
                try { _writerThread?.Join(1500); } catch { }
                try { createdDsp.release(); } catch { }
                _writerThread = null;
                return new { ok = false, op = "audiorec", error = $"master.addDSP({posNorm}) failed: {addRes}" };
            }

            _masterGroup = master;
            _dsp = createdDsp;
            _dspAttached = true;
            _isRecording = true;

            BazaarLauncherPlugin.Log?.LogInfo(
                $"[AudioRec] 开始录制游戏原声 -> {resolvedPath} (sr={_sampleRate}, speakerMode={speakerMode}, pos={posNorm}, sdkVer={usedSdk})");

            return new
            {
                ok = true,
                op = "audiorec",
                action = "start",
                recording = true,
                path = resolvedPath,
                sampleRate = _sampleRate,
                expectedChannels = _fallbackChannels,
                speakerMode = speakerMode.ToString(),
                position = posNorm,
                sdkVersionUsed = usedSdk
            };
        }
    }

    internal static object Stop()
    {
        lock (_lifecycleLock)
        {
            if (!_isRecording && !_dspAttached)
            {
                return new { ok = false, op = "audiorec", error = "not recording" };
            }

            // 1. 立即停止向环形缓冲压入新样本
            _capturing = 0;
            _stopRequested = true;
            try { _dataSignal?.Set(); } catch { }

            // 2. 先从主总线卸载并释放 DSP（保证不再触发新的回调）
            DetachAndReleaseDspLocked();

            // 3. 等待后台写盘线程把环形缓冲剩余采样刷完并回填 WAV 头
            bool joined = true;
            if (_writerThread != null)
            {
                joined = _writerThread.Join(5000);
                _writerThread = null;
            }

            _dataSignal?.Dispose();
            _dataSignal = null;
            _isRecording = false;

            int ch = Volatile.Read(ref _actualChannels);
            if (ch <= 0) ch = _fallbackChannels;
            long samples = Volatile.Read(ref _samplesWritten);
            long frames = ch > 0 ? samples / ch : 0;
            double durationSec = _sampleRate > 0 ? (double)frames / _sampleRate : 0.0;
            double wallSec = _startedTimestamp > 0
                ? (Stopwatch.GetTimestamp() - _startedTimestamp) / (double)Stopwatch.Frequency
                : 0.0;
            float peak = _peakAbs;
            double peakDb = peak > 1e-9f ? 20.0 * Math.Log10(peak) : -180.0;
            long dropped = Volatile.Read(ref _droppedSamples);
            long callbacks = Volatile.Read(ref _callbackCount);
            long activeCb = Volatile.Read(ref _activeCallbacks);
            long idleCb = Volatile.Read(ref _idleCallbacks);
            long bytes = Volatile.Read(ref _bytesWritten);

            BazaarLauncherPlugin.Log?.LogInfo(
                $"[AudioRec] 停止录制 -> {_outputPath} | {durationSec:F2}s ({frames} frames, {ch}ch@{_sampleRate}Hz, peak={peakDb:F1}dB, dropped={dropped}, cb={callbacks}, active={activeCb}, idle={idleCb})");

            return new
            {
                ok = string.IsNullOrEmpty(_writerError) && joined,
                op = "audiorec",
                action = "stop",
                recording = false,
                path = _outputPath,
                sampleRate = _sampleRate,
                channels = ch,
                totalFrames = frames,
                durationSec = Math.Round(durationSec, 4),
                wallElapsedSec = Math.Round(wallSec, 4),
                bytesWritten = bytes,
                peakAbs = Math.Round(peak, 6),
                peakDb = Math.Round(peakDb, 2),
                droppedSamples = dropped,
                callbackCount = callbacks,
                activeCallbacks = activeCb,
                idleCallbacks = idleCb,
                firstBlockLength = Volatile.Read(ref _firstBlockLength),
                firstInChannels = Volatile.Read(ref _firstInChannels),
                sdkVersionUsed = _sdkVersionUsed,
                position = _dspPosition,
                writerJoined = joined,
                error = _writerError
            };
        }
    }

    internal static void ForceStopIfRunning()
    {
        try
        {
            if (_isRecording || _dspAttached)
            {
                Stop();
            }
        }
        catch { }
    }

    private static void DetachAndReleaseDspLocked()
    {
        if (_dspAttached)
        {
            try
            {
                if (_masterGroup.hasHandle() && _dsp.hasHandle())
                {
                    _masterGroup.removeDSP(_dsp);
                }
            }
            catch { }

            try
            {
                if (_dsp.hasHandle())
                {
                    _dsp.release();
                    _dsp.clearHandle();
                }
            }
            catch { }

            _masterGroup.clearHandle();
            _dspAttached = false;
        }
    }

    /// <summary>
    /// FMOD 2.x 混音线程实时回调（DSP_PROCESS_CALLBACK）：
    /// - PROCESS_QUERY：声明原样透传输入声道数与扬声器布局，始终返回 OK 确保静音期也维持时间轴连续；
    /// - PROCESS_PERFORM：零 GC 分配透传 inbuffer → outbuffer，并无锁压入 SPSC 环形缓冲。
    /// </summary>
    private static RESULT OnDspProcess(
        ref DSP_STATE dspState,
        uint length,
        ref DSP_BUFFER_ARRAY inbufferarray,
        ref DSP_BUFFER_ARRAY outbufferarray,
        bool inputsidle,
        DSP_PROCESS_OPERATION op)
    {
        if (op == DSP_PROCESS_OPERATION.PROCESS_QUERY)
        {
            if (inbufferarray.numbuffers > 0 && outbufferarray.numbuffers > 0)
            {
                outbufferarray.speakermode = inbufferarray.speakermode;
                if (inbufferarray.buffernumchannels != IntPtr.Zero && outbufferarray.buffernumchannels != IntPtr.Zero)
                {
                    int inCh = Marshal.ReadInt32(inbufferarray.buffernumchannels);
                    if (inCh > 0) Marshal.WriteInt32(outbufferarray.buffernumchannels, inCh);
                }
                if (inbufferarray.bufferchannelmask != IntPtr.Zero && outbufferarray.bufferchannelmask != IntPtr.Zero)
                {
                    int inMask = Marshal.ReadInt32(inbufferarray.bufferchannelmask);
                    Marshal.WriteInt32(outbufferarray.bufferchannelmask, inMask);
                }
            }
            // 返回 OK（而不是 ERR_DSP_SILENCE），保证即使静音帧也持续按时钟推进输出，不破坏音画时间轴！
            return RESULT.OK;
        }

        if (length == 0 || inbufferarray.numbuffers <= 0 || outbufferarray.numbuffers <= 0)
        {
            return RESULT.OK;
        }

        int inchannels = inbufferarray.buffernumchannels != IntPtr.Zero
            ? Marshal.ReadInt32(inbufferarray.buffernumchannels)
            : _fallbackChannels;
        if (inchannels <= 0) inchannels = _fallbackChannels;

        IntPtr inbuffer = inbufferarray.buffers != IntPtr.Zero ? Marshal.ReadIntPtr(inbufferarray.buffers) : IntPtr.Zero;
        IntPtr outbuffer = outbufferarray.buffers != IntPtr.Zero ? Marshal.ReadIntPtr(outbufferarray.buffers) : IntPtr.Zero;
        if (inbuffer == IntPtr.Zero || outbuffer == IntPtr.Zero)
        {
            return RESULT.OK;
        }

        int totalSamples = unchecked((int)length * inchannels);
        if (totalSamples <= 0)
        {
            return RESULT.OK;
        }

        bool capture = _capturing != 0;
        int recordedCh = 0;
        if (capture)
        {
            if (Volatile.Read(ref _firstBlockLength) == 0)
            {
                Interlocked.CompareExchange(ref _firstBlockLength, (int)length, 0);
                Interlocked.CompareExchange(ref _firstInChannels, inchannels, 0);
            }
            recordedCh = Volatile.Read(ref _actualChannels);
            if (recordedCh == 0)
            {
                int prev = Interlocked.CompareExchange(ref _actualChannels, inchannels, 0);
                recordedCh = prev == 0 ? inchannels : prev;
            }
        }

        int scratchCap = _callbackScratch.Length;
        int offset = 0;
        bool wroteAny = false;

        while (offset < totalSamples)
        {
            int chunk = totalSamples - offset;
            if (chunk > scratchCap) chunk = scratchCap;

            int byteOffset = offset * sizeof(float);
            Marshal.Copy(IntPtr.Add(inbuffer, byteOffset), _callbackScratch, 0, chunk);
            Marshal.Copy(_callbackScratch, 0, IntPtr.Add(outbuffer, byteOffset), chunk);

            if (capture && recordedCh == inchannels)
            {
                float localPeak = _peakAbs;
                for (int i = 0; i < chunk; i++)
                {
                    float a = _callbackScratch[i];
                    if (a < 0f) a = -a;
                    if (a > localPeak) localPeak = a;
                }
                _peakAbs = localPeak;

                long w = Volatile.Read(ref _writePos);
                long r = Volatile.Read(ref _readPos);
                long free = RingCapacity - (w - r);
                int toWrite = free >= chunk ? chunk : (int)Math.Max(0, free);

                if (toWrite > 0)
                {
                    int idx = (int)(w & RingMask);
                    int firstPart = Math.Min(toWrite, RingCapacity - idx);
                    Array.Copy(_callbackScratch, 0, _ring, idx, firstPart);
                    int secondPart = toWrite - firstPart;
                    if (secondPart > 0)
                    {
                        Array.Copy(_callbackScratch, firstPart, _ring, 0, secondPart);
                    }
                    Volatile.Write(ref _writePos, w + toWrite);
                    wroteAny = true;
                }

                if (toWrite < chunk)
                {
                    Interlocked.Add(ref _droppedSamples, chunk - toWrite);
                }
            }

            offset += chunk;
        }

        if (capture)
        {
            Interlocked.Increment(ref _callbackCount);
            if (inputsidle) Interlocked.Increment(ref _idleCallbacks);
            else Interlocked.Increment(ref _activeCallbacks);

            if (wroteAny)
            {
                try { _dataSignal?.Set(); } catch { }
            }
        }

        return RESULT.OK;
    }

    /// <summary>后台写盘线程：持续将 SPSC 环形缓冲浮点采样落盘为 32-bit IEEE Float WAV。</summary>
    private static void WriterLoop(object stateObj)
    {
        string path = stateObj as string ?? string.Empty;
        const int HeaderSize = 56; // RIFF(12) + fmt(24) + fact(12) + data(8)
        float[] floatBuf = new float[32768];
        byte[] byteBuf = new byte[floatBuf.Length * sizeof(float)];
        long totalSamples = 0;

        try
        {
            using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, 65536);
            fs.Write(new byte[HeaderSize], 0, HeaderSize);

            while (true)
            {
                long r = Volatile.Read(ref _readPos);
                long w = Volatile.Read(ref _writePos);
                long avail = w - r;

                if (avail > 0)
                {
                    while (avail > 0)
                    {
                        int chunk = (int)Math.Min(avail, floatBuf.Length);
                        int idx = (int)(r & RingMask);
                        int firstPart = Math.Min(chunk, RingCapacity - idx);
                        Array.Copy(_ring, idx, floatBuf, 0, firstPart);
                        int secondPart = chunk - firstPart;
                        if (secondPart > 0)
                        {
                            Array.Copy(_ring, 0, floatBuf, firstPart, secondPart);
                        }

                        r += chunk;
                        Volatile.Write(ref _readPos, r);

                        int byteLen = chunk * sizeof(float);
                        Buffer.BlockCopy(floatBuf, 0, byteBuf, 0, byteLen);
                        fs.Write(byteBuf, 0, byteLen);
                        totalSamples += chunk;
                        Volatile.Write(ref _samplesWritten, totalSamples);
                        Volatile.Write(ref _bytesWritten, HeaderSize + totalSamples * sizeof(float));

                        avail -= chunk;
                    }
                    continue;
                }

                if (_stopRequested)
                {
                    if (Volatile.Read(ref _writePos) == Volatile.Read(ref _readPos))
                    {
                        break;
                    }
                    continue;
                }

                _dataSignal?.WaitOne(15);
            }

            int ch = Volatile.Read(ref _actualChannels);
            if (ch <= 0) ch = _fallbackChannels;
            int sr = _sampleRate > 0 ? _sampleRate : 48000;
            long dataBytesLong = totalSamples * sizeof(float);
            uint dataSize = dataBytesLong > uint.MaxValue ? uint.MaxValue : (uint)dataBytesLong;
            uint sampleFrames = ch > 0 ? (uint)Math.Min(uint.MaxValue, totalSamples / ch) : 0u;
            uint riffSize = (uint)Math.Min(uint.MaxValue, (HeaderSize - 8) + dataBytesLong);

            fs.Seek(0, SeekOrigin.Begin);
            using (var bw = new BinaryWriter(fs, Encoding.ASCII, leaveOpen: true))
            {
                bw.Write(Encoding.ASCII.GetBytes("RIFF"));
                bw.Write(riffSize);
                bw.Write(Encoding.ASCII.GetBytes("WAVE"));

                bw.Write(Encoding.ASCII.GetBytes("fmt "));
                bw.Write(16u);
                bw.Write((ushort)3); // WAVE_FORMAT_IEEE_FLOAT
                bw.Write((ushort)ch);
                bw.Write((uint)sr);
                bw.Write((uint)(sr * ch * 4));
                bw.Write((ushort)(ch * 4));
                bw.Write((ushort)32);

                bw.Write(Encoding.ASCII.GetBytes("fact"));
                bw.Write(4u);
                bw.Write(sampleFrames);

                bw.Write(Encoding.ASCII.GetBytes("data"));
                bw.Write(dataSize);
                bw.Flush();
            }

            fs.Flush(flushToDisk: true);
            Volatile.Write(ref _bytesWritten, HeaderSize + dataBytesLong);
        }
        catch (Exception ex)
        {
            _writerError = ex.GetType().Name + ": " + ex.Message;
            BazaarLauncherPlugin.Log?.LogError("[AudioRec] 后台写盘异常: " + ex);
        }
    }

    private static bool SafeIsFmodInitialized()
    {
        try { return RuntimeManager.IsInitialized; }
        catch { return false; }
    }

    private static int InferChannels(SPEAKERMODE mode, int rawSpeakers)
    {
        return mode switch
        {
            SPEAKERMODE.MONO => 1,
            SPEAKERMODE.STEREO => 2,
            SPEAKERMODE.QUAD => 4,
            SPEAKERMODE.SURROUND => 5,
            SPEAKERMODE._5POINT1 => 6,
            SPEAKERMODE._7POINT1 => 8,
            SPEAKERMODE._7POINT1POINT4 => 12,
            SPEAKERMODE.RAW when rawSpeakers > 0 => rawSpeakers,
            _ => 2
        };
    }

    private static string ResolveOutputPath(string requestedPath)
    {
        if (!string.IsNullOrWhiteSpace(requestedPath))
        {
            return Path.GetFullPath(requestedPath.Trim());
        }
        string baseDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "BazaarAudioRec");
        string fileName = $"bazaar_audio_{DateTime.Now:yyyyMMdd_HHmmss}.wav";
        return Path.Combine(baseDir, fileName);
    }
}
