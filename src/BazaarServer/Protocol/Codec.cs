using System.Reflection;
using BazaarGameShared;
using BazaarGameShared.Infra.Commands;
using BazaarGameShared.Infra.Messages;
using BazaarGameShared.TempoNet.Models;
using BazaarGameShared.TempoNet.Responses;
using MessagePack;
using MessagePack.Formatters;
using MessagePack.Resolvers;

namespace BazaarServer.Protocol;

/// <summary>
/// S20 / S21 双版本 CompleteRunResult 线协议兼容格式化器：
/// - S20 旧版缺少 [Key(6)] 导致默认序列化器在下标 6 写入 nil，S21 PTR 客户端反序列化非空 int GemsEarned 时会直接抛异常；
/// - 本格式化器在序列化时始终向 8 元数组下标 6 写入整型值（S21 读 GemsEarned，S20 写 0），S20 客户端走 default: reader.Skip()、S21 客户端读 0，实现 100% 双向兼容；
/// - 反序列化时若下标 6 为 nil 则安全按 0 读取，避免回放/旧包反序列化失败。
/// </summary>
internal sealed class CompleteRunResultCompatFormatter : IMessagePackFormatter<CompleteRunResult?>
{
    public static readonly CompleteRunResultCompatFormatter Instance = new();
    private static readonly PropertyInfo? GemsEarnedProp =
        typeof(CompleteRunResult).GetProperty("GemsEarned", BindingFlags.Public | BindingFlags.Instance);

    public void Serialize(ref MessagePackWriter writer, CompleteRunResult? value, MessagePackSerializerOptions options)
    {
        if (value == null)
        {
            writer.WriteNil();
            return;
        }

        var resolver = options.Resolver;
        int gemsEarned = GemsEarnedProp?.GetValue(value) is int g ? g : 0;

        writer.WriteArrayHeader(8);
        resolver.GetFormatterWithVerify<IReadOnlyList<Chest>>().Serialize(ref writer, value.Chests, options);
        writer.Write(value.ChestCount);
        resolver.GetFormatterWithVerify<IReadOnlyList<int>>().Serialize(ref writer, value.CompletedDailyChallengeIds, options);
        resolver.GetFormatterWithVerify<IReadOnlyList<int>>().Serialize(ref writer, value.CompletedWeeklyChallengeIds, options);
        resolver.GetFormatterWithVerify<IReadOnlyCollection<int>>().Serialize(ref writer, value.SeasonRankRewards, options);
        writer.Write(value.XpEarned);
        writer.Write(gemsEarned);
        resolver.GetFormatterWithVerify<TournamentEndRunPayload?>().Serialize(ref writer, value.TournamentEndRun, options);
    }

    public CompleteRunResult? Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
    {
        if (reader.TryReadNil())
            return null;

        options.Security.DepthStep(ref reader);
        try
        {
            int count = reader.ReadArrayHeader();
            var resolver = options.Resolver;
            var result = new CompleteRunResult();

            for (int i = 0; i < count; i++)
            {
                switch (i)
                {
                    case 0:
                        result.Chests = resolver.GetFormatterWithVerify<IReadOnlyList<Chest>>().Deserialize(ref reader, options)
                            ?? Array.Empty<Chest>();
                        break;
                    case 1:
                        result.ChestCount = reader.ReadInt32();
                        break;
                    case 2:
                        result.CompletedDailyChallengeIds = resolver.GetFormatterWithVerify<IReadOnlyList<int>>().Deserialize(ref reader, options)
                            ?? Array.Empty<int>();
                        break;
                    case 3:
                        result.CompletedWeeklyChallengeIds = resolver.GetFormatterWithVerify<IReadOnlyList<int>>().Deserialize(ref reader, options)
                            ?? Array.Empty<int>();
                        break;
                    case 4:
                        result.SeasonRankRewards = resolver.GetFormatterWithVerify<IReadOnlyCollection<int>>().Deserialize(ref reader, options)
                            ?? Array.Empty<int>();
                        break;
                    case 5:
                        result.XpEarned = reader.ReadInt32();
                        break;
                    case 6:
                        int gems = reader.TryReadNil() ? 0 : reader.ReadInt32();
                        if (GemsEarnedProp != null && GemsEarnedProp.CanWrite)
                            GemsEarnedProp.SetValue(result, gems);
                        break;
                    case 7:
                        result.TournamentEndRun = resolver.GetFormatterWithVerify<TournamentEndRunPayload?>().Deserialize(ref reader, options);
                        break;
                    default:
                        reader.Skip();
                        break;
                }
            }
            return result;
        }
        finally
        {
            reader.Depth--;
        }
    }
}

/// <summary>
/// 与客户端逐字节对齐的 MessagePack 编解码器（含反序列化安全防护与 S20/S21 CompleteRunResult 双向兼容）。
/// - 序列化基于客户端自带的 MessagePackConfig.Options（Lz4BlockArray + 1024 阈值），并前置 CompleteRunResultCompatFormatter；
/// - 反序列化启用包体长度上限、UntrustedData 深度与哈希冲突防护，防范畸形包与 LZ4 膨胀攻击。
/// </summary>
public static class Codec
{
    private static readonly IFormatterResolver CompatResolver = CompositeResolver.Create(
        new IMessagePackFormatter[] { CompleteRunResultCompatFormatter.Instance },
        new[] { MessagePackConfig.Options.Resolver });

    /// <summary>客户端单条命令请求体最大字节数（256 KB）。</summary>
    public const int MaxCommandPayloadBytes = 256 * 1024;

    /// <summary>单条服务端消息/回放反序列化最大字节数（16 MB，兼容无尽 150+ 技能超长回放与观战合并包）。</summary>
    public const int MaxMessagePayloadBytes = 16 * 1024 * 1024;

    /// <summary>与客户端对齐的编码选项（含 CompleteRunResult Key(6) 双向兼容）。</summary>
    public static readonly MessagePackSerializerOptions Options =
        MessagePackConfig.Options.WithResolver(CompatResolver);

    /// <summary>用于不可信网络输入的加固反序列化选项（含深度上限与抗碰撞哈希，专供 ReadCommand）。</summary>
    public static readonly MessagePackSerializerOptions UntrustedReadOptions =
        Options.WithSecurity(MessagePackSecurity.UntrustedData);

    /// <summary>
    /// 用于服务端已落盘/已签发消息（NetMessageCombatSim 回放恢复与观战合并）的安全反序列化选项：
    /// 保留 UntrustedData 最大嵌套深度防护，同时关闭 HashCollisionResistant（避免官方 CombatSimEventEffectAuraExecuted 内的 HashSet&lt;IEffectTarget&gt; 触发 TypeAccessException 导致断线重连/观战合包失败）。
    /// </summary>
    public static readonly MessagePackSerializerOptions ServerMessageReadOptions =
        Options.WithSecurity(MessagePackSecurity.UntrustedData.WithHashCollisionResistant(false));

    /// <summary>反序列化客户端指令（强制检查长度上限与反序列化安全边界）。</summary>
    public static INetCommand ReadCommand(byte[] body)
    {
        if (body == null || body.Length == 0)
            throw new InvalidDataException("指令数据包为空，无法解析。");

        if (body.Length > MaxCommandPayloadBytes)
            throw new InvalidDataException($"指令数据包体积超出限制（最大允许 {MaxCommandPayloadBytes / 1024} KB）。");

        try
        {
            var cmd = MessagePackSerializer.Deserialize<INetCommand>(body, UntrustedReadOptions);
            if (cmd == null)
                throw new InvalidDataException("指令数据包内容为空或结构不受支持。");
            return cmd;
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch (MessagePackSerializationException ex)
        {
            throw new InvalidDataException("指令数据包格式非法或超出安全嵌套深度限制。", ex);
        }
        catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or OverflowException or NotSupportedException)
        {
            throw new InvalidDataException("指令数据包已损坏或无法反序列化。", ex);
        }
    }

    /// <summary>安全尝试解析客户端指令，失败时返回可读中文错误信息。</summary>
    public static bool TryReadCommand(byte[]? body, out INetCommand? command, out string? errorZh)
    {
        command = null;
        errorZh = null;
        if (body == null || body.Length == 0)
        {
            errorZh = "指令数据包为空。";
            return false;
        }

        try
        {
            command = ReadCommand(body);
            return true;
        }
        catch (Exception ex)
        {
            errorZh = ex.Message;
            return false;
        }
    }

    /// <summary>反序列化服务端消息（用于观战帧合并与回放校验，受最大长度与 UntrustedData 保护）。</summary>
    public static INetMessage ReadMessage(byte[] body)
    {
        if (body == null || body.Length == 0)
            throw new InvalidDataException("消息数据包为空，无法解析。");

        if (body.Length > MaxMessagePayloadBytes)
            throw new InvalidDataException($"消息数据包体积超出限制（最大允许 {MaxMessagePayloadBytes / (1024 * 1024)} MB）。");

        try
        {
            var msg = MessagePackSerializer.Deserialize<INetMessage>(body, ServerMessageReadOptions);
            if (msg == null)
                throw new InvalidDataException("消息数据包内容为空。");
            return msg;
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidDataException("消息数据包格式异常或超出安全限制。", ex);
        }
    }

    public static byte[] WriteMessage(INetMessage message)
        => MessagePackSerializer.Serialize(message, Options);

    public static string ToJson(byte[] bytes)
    {
        if (bytes == null || bytes.Length == 0) return "<空数据包>";
        if (bytes.Length > MaxMessagePayloadBytes) return "<数据包过大，已跳过调试打印>";
        try { return MessagePackSerializer.ConvertToJson(bytes, UntrustedReadOptions); }
        catch (Exception ex) { return "<无法格式化消息: " + ex.Message + ">"; }
    }

    public static string ToJson(INetMessage message)
    {
        try { return MessagePackSerializer.ConvertToJson(WriteMessage(message), UntrustedReadOptions); }
        catch (Exception ex) { return "<无法格式化消息: " + ex.Message + ">"; }
    }
}
