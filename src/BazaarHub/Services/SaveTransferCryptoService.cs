using System.Buffers.Binary;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BazaarHub.Services;

/// <summary>
/// 口令传存档（发送端）结果。
/// </summary>
public sealed class SaveTransferSendResult
{
    public bool Ok { get; init; }
    public string FullCode { get; init; } = string.Empty;
    public string TransferCode { get; init; } = string.Empty;
    public string Pin { get; init; } = string.Empty;
    public string ExpiresAtUtc { get; init; } = string.Empty;
    public long EncryptedSizeBytes { get; init; }
    public string Message { get; init; } = string.Empty;
}

/// <summary>
/// 口令传存档（接收端）结果。
/// </summary>
public sealed class SaveTransferReceiveResult
{
    public bool Ok { get; init; }
    public string OutputZipPath { get; init; } = string.Empty;
    public string TransferCode { get; init; } = string.Empty;
    public string SourcePlatform { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;
}

/// <summary>
/// 端到端加密口令传存档服务（严格遵循 BZSAVE1 二进制封包协议，PC ↔ 安卓 100% 字节级互通）：
/// - Bytes [0..8)      : ASCII "BZSAVE1\0" (8 bytes)
/// - Bytes [8..12)     : big-endian uint32 iterations (100000)
/// - Bytes [12..28)    : 16 bytes random salt
/// - Bytes [28..40)    : 12 bytes random nonce
/// - Bytes [40..end-16): AES-256-GCM ciphertext
/// - Bytes [end-16..end): 16 bytes GCM authentication tag
/// - AAD               : ASCII "BZSAVE1" (7 bytes)
/// - Key               : PBKDF2-HMAC-SHA256(UTF8(pin.Trim()), salt, iterations, 32)
/// 安全铁律：6 位数字 PIN 仅在本地生成与解密，绝不传输至服务端。
/// </summary>
public static class SaveTransferCryptoService
{
    public const int DefaultPbkdf2Iterations = 100_000;
    public const int MinAllowedIterations = 10_000;
    public const int MaxAllowedIterations = 5_000_000;
    public const int MagicSizeBytes = 8;
    public const int IterationsFieldBytes = 4;
    public const int SaltSizeBytes = 16;
    public const int NonceSizeBytes = 12;
    public const int TagSizeBytes = 16;
    public const int KeySizeBytes = 32;
    public const int HeaderSizeBytes = MagicSizeBytes + IterationsFieldBytes + SaltSizeBytes + NonceSizeBytes; // 40
    public const int MinEnvelopeSizeBytes = HeaderSizeBytes + TagSizeBytes; // 56
    public const long MaxTransferFileBytes = 128L * 1024 * 1024;

    private static readonly byte[] MagicBytes = { (byte)'B', (byte)'Z', (byte)'S', (byte)'A', (byte)'V', (byte)'E', (byte)'1', 0x00 };
    private static readonly byte[] AadBytes = { (byte)'B', (byte)'Z', (byte)'S', (byte)'A', (byte)'V', (byte)'E', (byte)'1' };

    private static readonly HashSet<string> ContentHeaderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Content-Type",
        "Content-Disposition",
        "Content-Encoding",
        "Content-Language",
        "Content-MD5",
        "Expires",
        "Last-Modified"
    };

    /// <summary>
    /// 生成本地 6 位随机数字口令（绝不发送给服务端）。
    /// </summary>
    public static string GeneratePin()
        => RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");

    /// <summary>
    /// 容错解析完整迁移口令（支持大小写、首尾与中间空格、全角字符、全角/中英文横线、以及 12 位无横线连写）。
    /// </summary>
    public static bool TryParseFullTransferCode(
        string? rawInput,
        out string transferCode,
        out string pin,
        out string errorMessage)
    {
        transferCode = string.Empty;
        pin = string.Empty;
        errorMessage = string.Empty;

        if (string.IsNullOrWhiteSpace(rawInput))
        {
            errorMessage = "请输入对方分享的 12 位口令（例如 K7M9P4-482916）。";
            return false;
        }

        // 统一归一化：去空白、全角转半角、多种横线统一为 '-'
        var sb = new StringBuilder(rawInput.Length);
        foreach (char rawChar in rawInput)
        {
            if (char.IsWhiteSpace(rawChar) || rawChar == '\u200B' || rawChar == '\uFEFF')
                continue;

            char c = NormalizeFullWidthAscii(rawChar);
            if (c is '-' or '－' or '—' or '–' or '―' or '−' or '_' or '·')
            {
                sb.Append('-');
            }
            else
            {
                sb.Append(char.ToUpperInvariant(c));
            }
        }

        string cleaned = sb.ToString().Trim('-');
        if (string.IsNullOrEmpty(cleaned))
        {
            errorMessage = "口令为空，请重新输入（例如 K7M9P4-482916）。";
            return false;
        }

        string codePart;
        string pinPart;

        int dashIdx = cleaned.IndexOf('-');
        if (dashIdx >= 0)
        {
            string[] parts = cleaned.Split('-', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2)
            {
                errorMessage = "口令格式不正确，请核对完整口令（例如 K7M9P4-482916）。";
                return false;
            }
            codePart = parts[0];
            pinPart = parts[1];
        }
        else if (cleaned.Length >= 10 && cleaned.Length <= 22)
        {
            // 无横线连写容错：末尾 6 位作为数字口令，前面作为提取码
            codePart = cleaned[..^6];
            pinPart = cleaned[^6..];
        }
        else
        {
            errorMessage = "口令长度不对，请核对完整口令（例如 K7M9P4-482916）。";
            return false;
        }

        if (codePart.Length < 4 || codePart.Length > 16 || !AllAsciiAlphaNumeric(codePart))
        {
            errorMessage = "口令前半段格式不正确，请检查是否多输或漏输了字符。";
            return false;
        }

        if (pinPart.Length != 6 || !AllAsciiDigits(pinPart))
        {
            errorMessage = "口令后半段必须是 6 位数字，请重新核对。";
            return false;
        }

        transferCode = codePart;
        pin = pinPart;
        return true;
    }

    /// <summary>
    /// 使用 BZSAVE1 协议加密内存字节。
    /// </summary>
    public static byte[] EncryptBytes(
        ReadOnlySpan<byte> plaintext,
        string pin,
        int iterations = DefaultPbkdf2Iterations)
    {
        if (string.IsNullOrWhiteSpace(pin))
            throw new ArgumentException("口令不能为空。", nameof(pin));
        if (iterations < MinAllowedIterations || iterations > MaxAllowedIterations)
            throw new ArgumentOutOfRangeException(nameof(iterations), "加密轮数超出允许范围。");

        byte[] output = new byte[HeaderSizeBytes + plaintext.Length + TagSizeBytes];
        Span<byte> outSpan = output;

        // [0..8) Magic "BZSAVE1\0"
        MagicBytes.CopyTo(outSpan[..MagicSizeBytes]);
        // [8..12) big-endian uint32 iterations
        BinaryPrimitives.WriteUInt32BigEndian(outSpan.Slice(MagicSizeBytes, IterationsFieldBytes), (uint)iterations);

        // [12..28) salt, [28..40) nonce
        Span<byte> salt = outSpan.Slice(MagicSizeBytes + IterationsFieldBytes, SaltSizeBytes);
        Span<byte> nonce = outSpan.Slice(MagicSizeBytes + IterationsFieldBytes + SaltSizeBytes, NonceSizeBytes);
        RandomNumberGenerator.Fill(salt);
        RandomNumberGenerator.Fill(nonce);

        Span<byte> ciphertext = outSpan.Slice(HeaderSizeBytes, plaintext.Length);
        Span<byte> tag = outSpan.Slice(HeaderSizeBytes + plaintext.Length, TagSizeBytes);

        byte[] passwordBytes = Encoding.UTF8.GetBytes(pin.Trim());
        byte[] key = Rfc2898DeriveBytes.Pbkdf2(
            (ReadOnlySpan<byte>)passwordBytes,
            (ReadOnlySpan<byte>)salt,
            iterations,
            HashAlgorithmName.SHA256,
            KeySizeBytes);
        try
        {
            using var aes = new AesGcm(key, TagSizeBytes);
            aes.Encrypt(
                (ReadOnlySpan<byte>)nonce,
                plaintext,
                ciphertext,
                tag,
                AadBytes.AsSpan());
            return output;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passwordBytes);
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>
    /// 使用 BZSAVE1 协议解密内存密文；口令错误或文件被篡改时返回 false 及友好提示。
    /// </summary>
    public static bool TryDecryptBytes(
        ReadOnlySpan<byte> envelope,
        string pin,
        out byte[] plaintext,
        out string errorMessage)
    {
        plaintext = Array.Empty<byte>();
        errorMessage = string.Empty;

        if (string.IsNullOrWhiteSpace(pin) || envelope.Length < MinEnvelopeSizeBytes)
        {
            errorMessage = "口令不正确或文件已损坏。";
            return false;
        }

        if (!envelope[..MagicSizeBytes].SequenceEqual(MagicBytes))
        {
            errorMessage = "口令不正确或文件已损坏。";
            return false;
        }

        uint rawIterations = BinaryPrimitives.ReadUInt32BigEndian(envelope.Slice(MagicSizeBytes, IterationsFieldBytes));
        if (rawIterations < MinAllowedIterations || rawIterations > MaxAllowedIterations)
        {
            errorMessage = "口令不正确或文件已损坏。";
            return false;
        }

        ReadOnlySpan<byte> salt = envelope.Slice(MagicSizeBytes + IterationsFieldBytes, SaltSizeBytes);
        ReadOnlySpan<byte> nonce = envelope.Slice(MagicSizeBytes + IterationsFieldBytes + SaltSizeBytes, NonceSizeBytes);
        int cipherLen = envelope.Length - HeaderSizeBytes - TagSizeBytes;
        ReadOnlySpan<byte> ciphertext = envelope.Slice(HeaderSizeBytes, cipherLen);
        ReadOnlySpan<byte> tag = envelope.Slice(HeaderSizeBytes + cipherLen, TagSizeBytes);

        byte[] passwordBytes = Encoding.UTF8.GetBytes(pin.Trim());
        byte[] key = Rfc2898DeriveBytes.Pbkdf2(
            (ReadOnlySpan<byte>)passwordBytes,
            salt,
            (int)rawIterations,
            HashAlgorithmName.SHA256,
            KeySizeBytes);
        byte[] decrypted = new byte[cipherLen];

        try
        {
            using var aes = new AesGcm(key, TagSizeBytes);
            aes.Decrypt(nonce, ciphertext, tag, decrypted.AsSpan(), AadBytes.AsSpan());
            plaintext = decrypted;
            return true;
        }
        catch (CryptographicException)
        {
            CryptographicOperations.ZeroMemory(decrypted);
            errorMessage = "口令不正确或文件已损坏。";
            return false;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passwordBytes);
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>
    /// 加密本地源文件至目标密文文件，并返回密文字节长度与小写 SHA-256。
    /// </summary>
    public static (long EncryptedSizeBytes, string Sha256Hex) EncryptFileToFile(
        string sourceFilePath,
        string destinationEncPath,
        string pin,
        int iterations = DefaultPbkdf2Iterations)
    {
        if (string.IsNullOrWhiteSpace(sourceFilePath) || !File.Exists(sourceFilePath))
            throw new FileNotFoundException("待发送的存档文件不存在。", sourceFilePath);

        var fi = new FileInfo(sourceFilePath);
        if (fi.Length == 0)
            throw new InvalidDataException("存档文件为空，无法发送。");
        if (fi.Length > MaxTransferFileBytes)
            throw new InvalidDataException($"存档文件过大（{UpdateSyncService.FormatBytes(fi.Length)}），超出单次口令传档上限（{UpdateSyncService.FormatBytes(MaxTransferFileBytes)}）。");

        byte[] plainBytes = File.ReadAllBytes(sourceFilePath);
        byte[] encBytes = EncryptBytes(plainBytes, pin, iterations);

        string? outDir = Path.GetDirectoryName(Path.GetFullPath(destinationEncPath));
        if (!string.IsNullOrWhiteSpace(outDir))
            Directory.CreateDirectory(outDir);

        File.WriteAllBytes(destinationEncPath, encBytes);
        string shaHex = UpdateSyncService.ComputeBytesSha256(encBytes);
        return (encBytes.LongLength, shaHex);
    }

    /// <summary>
    /// 解密本地密文文件并原子写出到目标文件。
    /// </summary>
    public static (bool Ok, string ErrorMessage) DecryptFileToFile(
        string encryptedFilePath,
        string destinationFilePath,
        string pin)
    {
        if (string.IsNullOrWhiteSpace(encryptedFilePath) || !File.Exists(encryptedFilePath))
            return (false, "未能找到下载的存档文件，请重试。");

        var fi = new FileInfo(encryptedFilePath);
        if (fi.Length < MinEnvelopeSizeBytes || fi.Length > MaxTransferFileBytes + MinEnvelopeSizeBytes + 1024)
            return (false, "口令不正确或文件已损坏。");

        byte[] encBytes = File.ReadAllBytes(encryptedFilePath);
        if (!TryDecryptBytes(encBytes, pin, out byte[] plainBytes, out string err))
            return (false, err);

        AtomicFileWriter.WriteAllBytesAtomic(destinationFilePath, plainBytes);
        return (true, string.Empty);
    }

    /// <summary>
    /// 发送流程：本地生成 6 位数字口令并加密存档 → 申请上传地址 → 流式上传密文 → 通知完成 → 返回完整迁移口令。
    /// </summary>
    public static async Task<SaveTransferSendResult> SendSaveArchiveAsync(
        HttpClient http,
        string serverBase,
        string zipFilePath,
        string sourcePlatform = "pc",
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(http);

        string normalizedServer = LauncherConfigService.NormalizeServerUrl(serverBase);
        if (string.IsNullOrWhiteSpace(normalizedServer))
        {
            return FailSend("当前未连接到在线服务器，请先连接云端服务器后再使用口令传存档。");
        }

        if (string.IsNullOrWhiteSpace(zipFilePath) || !File.Exists(zipFilePath))
        {
            return FailSend("待上传的存档文件不存在，请重试。");
        }

        string pin = GeneratePin();
        string tempEncPath = Path.Combine(Path.GetTempPath(), $"bazaar_transfer_send_{Guid.NewGuid():N}.enc");

        try
        {
            // 1. 本地加密写出临时 .enc 并计算 SHA-256
            long encSize;
            string sha256Hex;
            try
            {
                (encSize, sha256Hex) = EncryptFileToFile(zipFilePath, tempEncPath, pin);
            }
            catch (Exception ex)
            {
                return FailSend($"准备存档文件失败：{ex.Message}");
            }

            // 2. 向服务端申请中转码与直传地址（绝不发送 pin）
            string initUrl = $"{normalizedServer}/api/oss/transfer/init";
            var initPayload = new
            {
                sizeBytes = encSize,
                sha256Hex,
                fileName = Path.GetFileName(zipFilePath),
                sourcePlatform = string.IsNullOrWhiteSpace(sourcePlatform) ? "pc" : sourcePlatform.Trim()
            };

            string transferCode;
            string uploadUrl;
            string expiresAtUtc;
            var extraHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            using (var initReq = new HttpRequestMessage(HttpMethod.Post, initUrl)
            {
                Content = new StringContent(JsonSerializer.Serialize(initPayload), Encoding.UTF8, "application/json")
            })
            using (HttpResponseMessage initResp = await http.SendAsync(initReq, ct))
            {
                string initBody = await initResp.Content.ReadAsStringAsync(ct);
                if (initResp.StatusCode == HttpStatusCode.NotFound || initResp.StatusCode == HttpStatusCode.ServiceUnavailable)
                {
                    return FailSend("当前服务器暂未开启口令传存档功能，请改用「导出存档」手动发送文件。");
                }
                if (!initResp.IsSuccessStatusCode)
                {
                    string reason = TryExtractErrorMessage(initBody);
                    return FailSend(string.IsNullOrWhiteSpace(reason)
                        ? $"申请上传存档失败（状态码 {(int)initResp.StatusCode}），请稍后重试。"
                        : $"申请上传存档失败：{reason}");
                }

                if (!TryParseInitResponse(initBody, out transferCode, out uploadUrl, out expiresAtUtc, extraHeaders, out string parseErr))
                {
                    return FailSend(parseErr);
                }
            }

            // 3. 使用 StreamContent 执行 PUT 流式上传密文
            await using (var encStream = new FileStream(tempEncPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true))
            using (var putReq = new HttpRequestMessage(HttpMethod.Put, uploadUrl))
            {
                var streamContent = new StreamContent(encStream, 81920);
                string contentType = "application/octet-stream";
                if (extraHeaders.TryGetValue("Content-Type", out string? signedContentType) &&
                    !string.IsNullOrWhiteSpace(signedContentType))
                {
                    contentType = signedContentType.Trim();
                }

                streamContent.Headers.ContentType = MediaTypeHeaderValue.TryParse(contentType, out MediaTypeHeaderValue? parsedMediaType)
                    ? parsedMediaType
                    : new MediaTypeHeaderValue("application/octet-stream");
                streamContent.Headers.ContentLength = encSize;
                putReq.Content = streamContent;

                foreach (var kv in extraHeaders)
                {
                    if (string.IsNullOrWhiteSpace(kv.Key) ||
                        string.Equals(kv.Key, "Content-Type", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(kv.Key, "Content-Length", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (ContentHeaderNames.Contains(kv.Key))
                    {
                        streamContent.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
                    }
                    else
                    {
                        putReq.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
                    }
                }

                using HttpResponseMessage putResp = await http.SendAsync(putReq, ct);
                if (!putResp.IsSuccessStatusCode)
                {
                    return FailSend($"上传存档文件失败（状态码 {(int)putResp.StatusCode}），请检查网络后重试。");
                }
            }

            // 4. 通知服务端上传完成（绝不发送 pin）
            string completeUrl = $"{normalizedServer}/api/oss/transfer/complete";
            using (var completeReq = new HttpRequestMessage(HttpMethod.Post, completeUrl)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { transferCode }), Encoding.UTF8, "application/json")
            })
            using (HttpResponseMessage completeResp = await http.SendAsync(completeReq, ct))
            {
                string completeBody = await completeResp.Content.ReadAsStringAsync(ct);
                if (!completeResp.IsSuccessStatusCode)
                {
                    string reason = TryExtractErrorMessage(completeBody);
                    return FailSend(string.IsNullOrWhiteSpace(reason)
                        ? $"确认存档上传失败（状态码 {(int)completeResp.StatusCode}），请重试。"
                        : $"确认存档上传失败：{reason}");
                }

                string updatedExpiry = TryExtractField(completeBody, "expiresAtUtc", "expiresAt");
                if (!string.IsNullOrWhiteSpace(updatedExpiry))
                {
                    expiresAtUtc = updatedExpiry;
                }
            }

            string cleanCode = transferCode.Trim().ToUpperInvariant();
            return new SaveTransferSendResult
            {
                Ok = true,
                FullCode = $"{cleanCode}-{pin}",
                TransferCode = cleanCode,
                Pin = pin,
                ExpiresAtUtc = expiresAtUtc,
                EncryptedSizeBytes = encSize,
                Message = "已加密上传，24 小时内有效，对方输入此口令即可直接导入并保留排位。"
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return FailSend($"发送存档时出现网络异常：{ex.Message}");
        }
        finally
        {
            TryDeleteQuietly(tempEncPath);
        }
    }

    /// <summary>
    /// 接收流程：本地拆分口令（PIN 绝不发给服务端）→ 获取下载地址 → 流式下载并校验完整度 → 本地解密写出目标 ZIP。
    /// </summary>
    public static async Task<SaveTransferReceiveResult> ReceiveSaveArchiveAsync(
        HttpClient http,
        string serverBase,
        string fullCode,
        string outputZipPath,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(http);

        if (!TryParseFullTransferCode(fullCode, out string transferCode, out string pin, out string parseErr))
        {
            return FailReceive(parseErr);
        }

        string normalizedServer = LauncherConfigService.NormalizeServerUrl(serverBase);
        if (string.IsNullOrWhiteSpace(normalizedServer))
        {
            return FailReceive("当前未连接到在线服务器，请先连接云端服务器后再使用口令接收存档。");
        }

        string tempEncPath = Path.Combine(Path.GetTempPath(), $"bazaar_transfer_recv_{Guid.NewGuid():N}.enc");

        try
        {
            // 1. 仅用 transferCode 查询下载地址（pin 留在本地）
            string metaUrl = $"{normalizedServer}/api/oss/transfer/{Uri.EscapeDataString(transferCode)}";
            string downloadUrl;
            string expectedSha256;
            string sourcePlatform;

            using (HttpResponseMessage metaResp = await http.GetAsync(metaUrl, ct))
            {
                string metaBody = await metaResp.Content.ReadAsStringAsync(ct);
                if (metaResp.StatusCode == HttpStatusCode.NotFound || metaResp.StatusCode == HttpStatusCode.Gone)
                {
                    return FailReceive("未找到该口令对应的存档，可能已超过 24 小时过期或口令填写有误。");
                }
                if (metaResp.StatusCode == HttpStatusCode.ServiceUnavailable)
                {
                    return FailReceive("当前服务器暂未开启口令传存档功能，请改用「导入存档」手动选择文件。");
                }
                if (!metaResp.IsSuccessStatusCode)
                {
                    string reason = TryExtractErrorMessage(metaBody);
                    return FailReceive(string.IsNullOrWhiteSpace(reason)
                        ? $"查询存档失败（状态码 {(int)metaResp.StatusCode}），请稍后重试。"
                        : $"查询存档失败：{reason}");
                }

                if (!TryParseDownloadMetaResponse(metaBody, out downloadUrl, out expectedSha256, out sourcePlatform, out string metaErr))
                {
                    return FailReceive(metaErr);
                }
            }

            // 2. 流式下载密文至临时文件并计算 SHA-256
            string actualSha256;
            using (HttpResponseMessage dlResp = await http.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                if (dlResp.StatusCode == HttpStatusCode.NotFound || dlResp.StatusCode == HttpStatusCode.Gone)
                {
                    return FailReceive("该存档文件已过期或已被清理，请让对方重新生成口令。");
                }
                if (!dlResp.IsSuccessStatusCode)
                {
                    return FailReceive($"下载存档文件失败（状态码 {(int)dlResp.StatusCode}），请重试。");
                }

                long maxEncBytes = MaxTransferFileBytes + MinEnvelopeSizeBytes + 1024;
                if (dlResp.Content.Headers.ContentLength is long contentLen && contentLen > maxEncBytes)
                {
                    return FailReceive("远端存档体积超出安全限制，已取消接收。");
                }

                long totalRead = 0;
                using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

                await using (Stream remoteStream = await dlResp.Content.ReadAsStreamAsync(ct))
                await using (var fs = new FileStream(tempEncPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                {
                    byte[] buffer = new byte[81920];
                    int read;
                    while ((read = await remoteStream.ReadAsync(buffer, ct)) > 0)
                    {
                        totalRead += read;
                        if (totalRead > maxEncBytes)
                        {
                            return FailReceive("下载文件体积超出安全限制，已取消接收。");
                        }
                        await fs.WriteAsync(buffer.AsMemory(0, read), ct);
                        hasher.AppendData(buffer, 0, read);
                    }
                    await fs.FlushAsync(ct);
                }

                actualSha256 = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
            }

            string normalizedExpected = UpdateSyncService.NormalizeSha256(expectedSha256);
            if (!string.IsNullOrEmpty(normalizedExpected) &&
                !string.Equals(actualSha256, normalizedExpected, StringComparison.OrdinalIgnoreCase))
            {
                return FailReceive("口令不正确或文件已损坏。");
            }

            // 3. 本地解密写出到 outputZipPath
            var (decryptOk, decryptErr) = DecryptFileToFile(tempEncPath, outputZipPath, pin);
            if (!decryptOk)
            {
                return FailReceive(string.IsNullOrWhiteSpace(decryptErr) ? "口令不正确或文件已损坏。" : decryptErr);
            }

            return new SaveTransferReceiveResult
            {
                Ok = true,
                OutputZipPath = Path.GetFullPath(outputZipPath),
                TransferCode = transferCode,
                SourcePlatform = sourcePlatform,
                Message = "存档已成功下载并解密，即将核对存档内容。"
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return FailReceive($"接收存档时出现网络异常：{ex.Message}");
        }
        finally
        {
            TryDeleteQuietly(tempEncPath);
        }
    }

    private static bool TryParseInitResponse(
        string json,
        out string transferCode,
        out string uploadUrl,
        out string expiresAtUtc,
        Dictionary<string, string> headers,
        out string errorMessage)
    {
        transferCode = string.Empty;
        uploadUrl = string.Empty;
        expiresAtUtc = string.Empty;
        errorMessage = string.Empty;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                errorMessage = "服务器返回的数据格式异常，请稍后重试。";
                return false;
            }

            if (TryGetBool(root, "ok", out bool ok) && !ok)
            {
                errorMessage = FirstNonEmpty(GetString(root, "message"), GetString(root, "error"), "服务器拒绝了本次上传请求。");
                return false;
            }

            transferCode = FirstNonEmpty(GetString(root, "transferCode"), GetString(root, "code"));
            uploadUrl = FirstNonEmpty(GetString(root, "uploadUrl"), GetString(root, "putUrl"), GetString(root, "url"));
            expiresAtUtc = FirstNonEmpty(GetString(root, "expiresAtUtc"), GetString(root, "expiresAt"));

            if (string.IsNullOrWhiteSpace(transferCode) || string.IsNullOrWhiteSpace(uploadUrl))
            {
                errorMessage = "服务器未返回有效的上传地址，请稍后重试。";
                return false;
            }

            if (!Uri.TryCreate(uploadUrl, UriKind.Absolute, out Uri? uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                errorMessage = "服务器返回的上传地址无效，已中止上传。";
                return false;
            }

            if ((TryGetObject(root, "headers", out JsonElement hdrEl) ||
                 TryGetObject(root, "uploadHeaders", out hdrEl)) &&
                hdrEl.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty prop in hdrEl.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        string val = prop.Value.GetString() ?? string.Empty;
                        if (!string.IsNullOrWhiteSpace(prop.Name))
                        {
                            headers[prop.Name] = val;
                        }
                    }
                }
            }

            return true;
        }
        catch
        {
            errorMessage = "无法解析服务器响应，请稍后重试。";
            return false;
        }
    }

    private static bool TryParseDownloadMetaResponse(
        string json,
        out string downloadUrl,
        out string sha256Hex,
        out string sourcePlatform,
        out string errorMessage)
    {
        downloadUrl = string.Empty;
        sha256Hex = string.Empty;
        sourcePlatform = string.Empty;
        errorMessage = string.Empty;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                errorMessage = "服务器返回的数据格式异常，请稍后重试。";
                return false;
            }

            if (TryGetBool(root, "ok", out bool ok) && !ok)
            {
                errorMessage = FirstNonEmpty(GetString(root, "message"), GetString(root, "error"), "未找到对应的存档记录。");
                return false;
            }

            downloadUrl = FirstNonEmpty(GetString(root, "downloadUrl"), GetString(root, "getUrl"), GetString(root, "url"));
            sha256Hex = FirstNonEmpty(GetString(root, "sha256Hex"), GetString(root, "sha256"));
            sourcePlatform = GetString(root, "sourcePlatform");

            if (string.IsNullOrWhiteSpace(downloadUrl) ||
                !Uri.TryCreate(downloadUrl, UriKind.Absolute, out Uri? uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                errorMessage = "未能获取到有效的存档下载地址，请核对口令后重试。";
                return false;
            }

            return true;
        }
        catch
        {
            errorMessage = "无法解析服务器响应，请稍后重试。";
            return false;
        }
    }

    private static string TryExtractErrorMessage(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return string.Empty;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                return FirstNonEmpty(GetString(doc.RootElement, "message"), GetString(doc.RootElement, "error"));
            }
        }
        catch
        {
            // 非 JSON 返回体忽略
        }
        return string.Empty;
    }

    private static string TryExtractField(string? body, params string[] names)
    {
        if (string.IsNullOrWhiteSpace(body)) return string.Empty;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (string name in names)
                {
                    string v = GetString(doc.RootElement, name);
                    if (!string.IsNullOrWhiteSpace(v))
                        return v;
                }
            }
        }
        catch
        {
            // 忽略非 JSON
        }
        return string.Empty;
    }

    private static char NormalizeFullWidthAscii(char c)
    {
        // 全角 ASCII（！..～）映射到标准半角（!..~）
        if (c >= '\uFF01' && c <= '\uFF5E')
            return (char)(c - 0xFEE0);
        return c;
    }

    private static bool AllAsciiAlphaNumeric(string s)
    {
        foreach (char c in s)
        {
            bool ok = (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9');
            if (!ok) return false;
        }
        return true;
    }

    private static bool AllAsciiDigits(string s)
    {
        foreach (char c in s)
        {
            if (c < '0' || c > '9') return false;
        }
        return true;
    }

    private static SaveTransferSendResult FailSend(string message) => new()
    {
        Ok = false,
        Message = message
    };

    private static SaveTransferReceiveResult FailReceive(string message) => new()
    {
        Ok = false,
        Message = message
    };

    private static void TryDeleteQuietly(string path)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // 忽略临时文件清理异常
        }
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty p in obj.EnumerateObject())
            {
                if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = p.Value;
                    return true;
                }
            }
        }
        value = default;
        return false;
    }

    private static bool TryGetObject(JsonElement obj, string name, out JsonElement value)
        => TryGetPropertyIgnoreCase(obj, name, out value) && value.ValueKind == JsonValueKind.Object;

    private static bool TryGetBool(JsonElement obj, string name, out bool value)
    {
        if (TryGetPropertyIgnoreCase(obj, name, out JsonElement el))
        {
            if (el.ValueKind == JsonValueKind.True) { value = true; return true; }
            if (el.ValueKind == JsonValueKind.False) { value = false; return true; }
        }
        value = false;
        return false;
    }

    private static string GetString(JsonElement obj, string name)
    {
        if (!TryGetPropertyIgnoreCase(obj, name, out JsonElement el))
            return string.Empty;
        if (el.ValueKind == JsonValueKind.String)
            return el.GetString() ?? string.Empty;
        if (el.ValueKind == JsonValueKind.Number)
            return el.GetRawText();
        return string.Empty;
    }

    private static string FirstNonEmpty(params string?[] values)
    {
        foreach (string? v in values)
        {
            if (!string.IsNullOrWhiteSpace(v))
                return v.Trim();
        }
        return string.Empty;
    }
}
