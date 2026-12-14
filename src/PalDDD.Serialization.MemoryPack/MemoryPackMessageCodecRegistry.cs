// ─────────────────────────────────────────────────────────────
// MemoryPackMessageCodecRegistry — 非泛型编解码委托注册表
// ─────────────────────────────────────────────────────────────
// T3-05（2026-12-14）：非泛型入口不再用 MemoryPackSerializer.Serialize(Type, object)
// / Deserialize(Type, payload) 的运行时 Formatter 查找；改为目录注册时捕获的
// 编译期泛型委托（Serialize<T>(T) / Deserialize<T>(ReadOnlySpan<byte>)）。
// 未注册的描述符走非泛型入口时显式失败，不静默回退到运行时 Type 路径。
// ─────────────────────────────────────────────────────────────

using MemoryPack;
using System.Buffers;
using System.Collections.Frozen;

namespace PalDDD.Serialization.MemoryPack;

/// <summary>消息的 MemoryPack 编解码委托（编译期泛型捕获，无运行时 Formatter 查找）。</summary>
public sealed record MemoryPackMessageCodecs(
    Func<object, ReadOnlyMemory<byte>> Serialize,
    Action<object, IBufferWriter<byte>> SerializeToWriter,
    Func<ReadOnlySpan<byte>, object?> DeserializeGeneric,
    Func<ReadOnlySpan<byte>, object?> DeserializeNonGeneric);

/// <summary>按描述符查找已注册的 MemoryPack 编解码委托。</summary>
public interface IMemoryPackMessageCodecRegistry
{
    /// <summary>尝试获取描述符对应的编解码委托。</summary>
    bool TryGet(MessageDescriptor descriptor, out MemoryPackMessageCodecs codecs);
}

/// <summary>MemoryPack 编解码委托的编译期捕获工厂。</summary>
public static class MemoryPackMessageCodecsFactory
{
    /// <summary>
    /// 捕获 <typeparamref name="TMessage"/> 的编译期泛型委托。
    /// 非泛型适配时校验运行时实例确为 <typeparamref name="TMessage"/>，避免
    /// 描述符错配时把错误对象交给泛型 Formatter。
    /// </summary>
    public static MemoryPackMessageCodecs Create<TMessage>()
    {
        return new MemoryPackMessageCodecs(
            Serialize: message => MemoryPackSerializer.Serialize(Require<TMessage>(message)),
            SerializeToWriter: (message, destination) =>
            {
                var typed = Require<TMessage>(message);
                var writer = destination;
                try
                {
                    MemoryPackSerializer.Serialize<TMessage, System.Buffers.IBufferWriter<byte>>(in writer, in typed, null);
                }
                catch (MemoryPackSerializationException ex)
                {
                    throw new InvalidOperationException(
                        $"MemoryPack serialization failed for type '{typeof(TMessage).FullName}'.", ex);
                }
            },
            DeserializeGeneric: DeserializeChecked,
            DeserializeNonGeneric: DeserializeChecked);

        static object? DeserializeChecked(ReadOnlySpan<byte> payload)
        {
            try
            {
                return MemoryPackSerializer.Deserialize<TMessage>(payload);
            }
#pragma warning disable S1696 // MemoryPack 对空/截断载荷抛 NRE，此处收口为 MemoryPackSerializationException
            catch (NullReferenceException ex)
            {
                throw new MemoryPackSerializationException("MemoryPack payload is empty or truncated.", ex);
            }
#pragma warning restore S1696
        }
    }

    private static TMessage Require<TMessage>(object message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message is TMessage typed)
            return typed;

        throw new ArgumentException(
            $"MemoryPack message must be '{typeof(TMessage).FullName}', got '{message.GetType().FullName}'.",
            nameof(message));
    }
}

/// <summary>
/// MemoryPack 编解码注册表构建器：由 <c>AddPalMemoryPackSerialization</c>
/// 的同一配置回调通过扩展方法记录类型已知处的泛型委托。
/// </summary>
public sealed class MemoryPackMessageCodecRegistryBuilder
{
    private readonly List<(MessageDescriptor Descriptor, MemoryPackMessageCodecs Codecs)> _entries = [];

    /// <summary>记录一个消息描述符的编译期泛型编解码委托。</summary>
    public MemoryPackMessageCodecRegistryBuilder Add(MessageDescriptor descriptor, MemoryPackMessageCodecs codecs)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(codecs);
        _entries.Add((descriptor, codecs));
        return this;
    }

    /// <summary>构建不可变注册表。</summary>
    public IMemoryPackMessageCodecRegistry Build() => new MemoryPackMessageCodecRegistry(_entries);
}

/// <summary>MemoryPack 编解码注册扩展方法。</summary>
public static class MemoryPackMessageCodecRegistryBuilderExtensions
{
    /// <summary>捕获并记录 <typeparamref name="TMessage"/> 的编译期泛型委托。</summary>
    public static MemoryPackMessageCodecRegistryBuilder AddMemoryPack<TMessage>(
        this MemoryPackMessageCodecRegistryBuilder builder,
        MessageDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(descriptor);
        return builder.Add(descriptor, MemoryPackMessageCodecsFactory.Create<TMessage>());
    }
}

/// <summary>
/// MemoryPack 配对注册表实现：由同一配置回调记录委托，构建期冻结。
/// </summary>
internal sealed class MemoryPackMessageCodecRegistry : IMemoryPackMessageCodecRegistry
{
    private readonly FrozenDictionary<MessageDescriptor, MemoryPackMessageCodecs> _codecs;

    internal MemoryPackMessageCodecRegistry(IReadOnlyList<(MessageDescriptor Descriptor, MemoryPackMessageCodecs Codecs)> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        _codecs = entries.ToFrozenDictionary(
            e => e.Descriptor,
            e => e.Codecs,
            MessageDescriptor.NameAndVersionComparer);
    }

    /// <inheritdoc />
    public bool TryGet(MessageDescriptor descriptor, out MemoryPackMessageCodecs codecs)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        return _codecs.TryGetValue(descriptor, out codecs!);
    }
}
