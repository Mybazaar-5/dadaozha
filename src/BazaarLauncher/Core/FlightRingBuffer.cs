using System;
using System.Collections.Generic;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Text;
using BepInEx;

namespace BazaarLauncher.Core;

/// <summary>
/// Layer 3 PC 端 64KB MemoryMappedFile 抗崩溃飞行记录环（全程后台静默落盘，无额外局内 UI）：
/// - 落盘路径：<c>BepInEx/config/bazaar_flight_ring.bin</c>（固定 64KB，OS 页缓存级持久，进程强杀/Native 崩溃不丢最后 1 毫秒现场）；
/// - 启动最早冻结保护：首次初始化时，若上一局环内存在未清理记录，先将其冻结归档为 <c>prev_crash_bundle_*.json</c>（滚动保留最新 3 份），防止重启覆盖崩溃现场；
/// - 统一供 <see cref="ClientLifecycleTruth"/> 与 <see cref="PcDiagnosticsBundler"/> 读写。
/// </summary>
internal static class FlightRingBuffer
{
    public const int TotalBytes = 64 * 1024;
    public const int HeaderBytes = 64;
    public const int DataBytes = TotalBytes - HeaderBytes;
    private const uint Magic = 0x52465A42; // "BZFR"
    private const uint FormatVersion = 1;
    private const int MaxRetainedFrozenFiles = 3;

    private static readonly object Sync = new();
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    private static bool _initialized;
    private static string _ringFilePath;
    private static string _configDir;
    private static MemoryMappedFile _mmf;
    private static MemoryMappedViewAccessor _view;
    private static uint _writeCursor;
    private static uint _totalWritten;
    private static uint _seq;
    private static string _lastFrozenPath;

    public static void InitializeAtStartup()
    {
        lock (Sync)
        {
            if (_initialized) return;
            _initialized = true;
            try
            {
                _configDir = !string.IsNullOrWhiteSpace(Paths.ConfigPath)
                    ? Paths.ConfigPath
                    : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "BepInEx", "config");
                Directory.CreateDirectory(_configDir);
                _ringFilePath = Path.Combine(_configDir, "bazaar_flight_ring.bin");

                // 1. 启动最早冻结上一局现场，防止本次启动覆写崩溃前最后记录
                FreezePreviousSessionLocked();

                // 2. 创建/映射 64KB 抗崩溃飞行环
                using (var fs = new FileStream(_ringFilePath, FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite))
                {
                    fs.SetLength(TotalBytes);
                }

                _mmf = MemoryMappedFile.CreateFromFile(_ringFilePath, FileMode.Open, null, TotalBytes, MemoryMappedFileAccess.ReadWrite);
                _view = _mmf.CreateViewAccessor(0, TotalBytes, MemoryMappedFileAccess.ReadWrite);
                _writeCursor = 0;
                _totalWritten = 0;
                _seq = 0;

                WriteHeaderLocked();
                RecordLocked("STARTUP", $"pid={System.Diagnostics.Process.GetCurrentProcess().Id}");
            }
            catch
            {
                // Mmap 初始化失败绝不阻塞游戏启动
            }
        }
    }

    public static void Record(string tag, string detail)
    {
        if (!_initialized) InitializeAtStartup();
        lock (Sync)
        {
            RecordLocked(tag, detail);
        }
    }

    public static string ReadTailText(int maxChars = 12000)
    {
        lock (Sync)
        {
            if (_view == null || _totalWritten == 0) return string.Empty;
            try
            {
                int validLen = (int)Math.Min(_totalWritten, (uint)DataBytes);
                byte[] buf = new byte[validLen];
                if (_totalWritten < (uint)DataBytes)
                {
                    _view.ReadArray(HeaderBytes, buf, 0, validLen);
                }
                else
                {
                    int tailLen = DataBytes - (int)_writeCursor;
                    _view.ReadArray(HeaderBytes + (int)_writeCursor, buf, 0, tailLen);
                    if (_writeCursor > 0)
                        _view.ReadArray(HeaderBytes, buf, tailLen, (int)_writeCursor);
                }

                string text = Utf8NoBom.GetString(buf);
                int firstNl = _totalWritten >= (uint)DataBytes ? text.IndexOf('\n') : -1;
                if (firstNl >= 0 && firstNl + 1 < text.Length)
                    text = text.Substring(firstNl + 1);
                if (text.Length > maxChars)
                    text = text.Substring(text.Length - maxChars);
                return text.Trim();
            }
            catch
            {
                return string.Empty;
            }
        }
    }

    public static string ReadLatestFrozenSessionSummary(int maxChars = 6000)
    {
        lock (Sync)
        {
            try
            {
                string path = _lastFrozenPath;
                if (string.IsNullOrEmpty(path) || !File.Exists(path))
                {
                    if (string.IsNullOrEmpty(_configDir) || !Directory.Exists(_configDir)) return string.Empty;
                    path = Directory.GetFiles(_configDir, "prev_crash_bundle_*.json")
                        .OrderByDescending(File.GetLastWriteTimeUtc)
                        .FirstOrDefault();
                }
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return string.Empty;
                string txt = File.ReadAllText(path, Utf8NoBom);
                if (txt.Length > maxChars) txt = txt.Substring(txt.Length - maxChars);
                return txt;
            }
            catch
            {
                return string.Empty;
            }
        }
    }

    private static void FreezePreviousSessionLocked()
    {
        try
        {
            if (!File.Exists(_ringFilePath)) return;
            byte[] raw = File.ReadAllBytes(_ringFilePath);
            if (raw.Length < TotalBytes) return;

            uint magic = BitConverter.ToUInt32(raw, 0);
            uint cursor = BitConverter.ToUInt32(raw, 8);
            uint totalWritten = BitConverter.ToUInt32(raw, 12);
            if (magic != Magic || totalWritten == 0) return;

            int validLen = (int)Math.Min(totalWritten, (uint)DataBytes);
            byte[] ordered = new byte[validLen];
            if (totalWritten < (uint)DataBytes)
            {
                Buffer.BlockCopy(raw, HeaderBytes, ordered, 0, validLen);
            }
            else
            {
                int safeCursor = (int)(cursor % (uint)DataBytes);
                int tailLen = DataBytes - safeCursor;
                Buffer.BlockCopy(raw, HeaderBytes + safeCursor, ordered, 0, tailLen);
                if (safeCursor > 0)
                    Buffer.BlockCopy(raw, HeaderBytes, ordered, tailLen, safeCursor);
            }

            string text = Utf8NoBom.GetString(ordered).Trim('\0', '\r', '\n');
            if (string.IsNullOrWhiteSpace(text)) return;

            string stamp = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss");
            string frozenPath = Path.Combine(_configDir, $"prev_crash_bundle_{stamp}.json");
            var lines = text.Split('\n').Where(l => !string.IsNullOrWhiteSpace(l)).ToArray();
            var sb = new StringBuilder();
            sb.Append("{\"frozenAtUtc\":\"").Append(DateTime.UtcNow.ToString("O")).Append("\",\"entryCount\":").Append(lines.Length).Append(",\"entries\":[\n");
            for (int i = 0; i < lines.Length; i++)
            {
                if (i > 0) sb.Append(",\n");
                sb.Append("  ").Append(EscapeJsonString(lines[i].Trim()));
            }
            sb.Append("\n]}\n");
            File.WriteAllText(frozenPath, sb.ToString(), Utf8NoBom);
            _lastFrozenPath = frozenPath;

            // 仅保留最新 3 份冻结快照
            var oldFiles = Directory.GetFiles(_configDir, "prev_crash_bundle_*.json")
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .Skip(MaxRetainedFrozenFiles)
                .ToList();
            foreach (string old in oldFiles)
            {
                try { File.Delete(old); } catch { }
            }
        }
        catch { }
    }

    private static void RecordLocked(string tag, string detail)
    {
        if (_view == null) return;
        try
        {
            _seq++;
            string cleanTag = string.IsNullOrWhiteSpace(tag) ? "EVT" : tag.Replace('\n', ' ').Replace('\r', ' ');
            string cleanDetail = string.IsNullOrWhiteSpace(detail) ? string.Empty : detail.Replace('\n', ' ').Replace('\r', ' ');
            if (cleanDetail.Length > 280) cleanDetail = cleanDetail.Substring(0, 280);
            string line = $"{{\"seq\":{_seq},\"ts\":\"{DateTime.UtcNow:HH:mm:ss.fff}\",\"tag\":{EscapeJsonString(cleanTag)},\"msg\":{EscapeJsonString(cleanDetail)}}}\n";
            byte[] bytes = Utf8NoBom.GetBytes(line);
            if (bytes.Length >= DataBytes) return;

            int firstChunk = Math.Min(bytes.Length, DataBytes - (int)_writeCursor);
            _view.WriteArray(HeaderBytes + (int)_writeCursor, bytes, 0, firstChunk);
            int remaining = bytes.Length - firstChunk;
            if (remaining > 0)
                _view.WriteArray(HeaderBytes, bytes, firstChunk, remaining);

            _writeCursor = (_writeCursor + (uint)bytes.Length) % (uint)DataBytes;
            _totalWritten = unchecked(_totalWritten + (uint)bytes.Length);
            if (_totalWritten > (uint)DataBytes * 2u)
                _totalWritten = (uint)DataBytes + _writeCursor;

            WriteHeaderLocked();
        }
        catch { }
    }

    private static void WriteHeaderLocked()
    {
        if (_view == null) return;
        _view.Write(0, Magic);
        _view.Write(4, FormatVersion);
        _view.Write(8, _writeCursor);
        _view.Write(12, _totalWritten);
        _view.Write(16, _seq);
        _view.Write(24, DateTime.UtcNow.Ticks);
    }

    private static string EscapeJsonString(string s)
    {
        var sb = new StringBuilder(s.Length + 2);
        sb.Append('"');
        foreach (char c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                    else sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
        return sb.ToString();
    }
}
