// ─────────────────────────────────────────────────────────────
// 📦 MemoryPackMessageSerializer — MemoryPack 二进制序列化器
// ─────────────────────────────────────────────────────────────
// AOT 路径：泛型 API 与 T3-05 注册的编译期委托均走源码生成 Formatter；
// 非泛型入口只接受已注册编解码委托的描述符，未注册时显式失败。
// 与 JsonMessageSerializer 并行，通过 DI 切换。
// ─────────────────────────────────────────────────────────────

using MemoryPack;
using System.Diagnostics.CodeAnalysis;

namespace PalDDD.Serialization.MemoryPack;

/// <summary>
/// MemoryPack 二进制消息序列化器。<br/>
/// 泛型路径无反射、配合 <c>[MemoryPackable]</c> 源生成器可 AOT 工作，比 JSON 快 3-5x、payload 小 2-4x；
/// 非泛型 <c>object</c> 重载经注册表编译期委托服务，不做运行时类型查找。<br/>
/// 通过 <c>AddPalMemoryPackSerialization()</c> 注册，替换默认 JSON 序列化器。
/// </summary>
/// <remarks>
/// ⚠️ v65 P3（AOT 声明勘正）：本类型所在包 <c>IsAotCompatible=false</c>（csproj）——本类
/// <b>不声明整包 NativeAOT 兼容</b>（源生成器全链路验证未完成，见 P0 硬约束 #3）。上文"泛型路径
/// 可 AOT 工作"指该路径无反射调用，不等同于本类的 AOT 兼容性承诺；原摘要"（整类）AOT 兼容、
/// 零反射"与非泛型路径的反射事实及包级设置矛盾，已收窄。
/// 📐 与 JsonMessageSerializer 互斥注册（均为 IMessageSerializer Singleton）。
/// 💡 泛型路径使用 <c>MemoryPackSerializer.Serialize&lt;T&gt;()</c>，编译时类型安全。
/// 💡 非泛型路径使用注册时捕获的泛型委托；没有对应委托时显式失败，
/// 不回退到运行时 Type 查找（2026-10-21 勘正：旧运行时路径无 descriptor 回退；
/// T3-05 后该路径已整体改为注册表委托）。
/// <para>
/// 📐 <b>契约（八轮评审 P2 修复）</b>：传入非 null <see cref="MessageDescriptor"/> 时，
/// 其 <c>ContentType</c> 必须为 <see cref="ContentTypes.MemoryPack"/>，否则抛
/// <see cref="InvalidOperationException"/>——ContentType 断链（如沿用 Json 默认值）会让
/// 消费方按错误格式解析 payload，入口显式校验将失败提前到序列化时刻。
/// 注册 descriptor 时需显式传 <c>contentType: ContentTypes.MemoryPack</c>。
/// </para>
/// <para>
/// T3-05（2026-12-14）：非泛型入口改由 <see cref="IMemoryPackMessageCodecRegistry"/>
/// 的编译期泛型委托服务；未注册描述符显式失败，不回退到运行时 Type 路径。
/// </para>
/// </remarks>
public sealed class MemoryPackMessageSerializer : IMessageSerializer
{
    private readonly IMemoryPackMessageCodecRegistry? _codecs;

    public MemoryPackMessageSerializer()
    {
    }

    public MemoryPackMessageSerializer(IMemoryPackMessageCodecRegistry codecs)
    {
        ArgumentNullException.ThrowIfNull(codecs);
        _codecs = codecs;
    }

    /// <inheritdoc />
    public string ContentType => ContentTypes.MemoryPack;

    /// <inheritdoc />
    public ReadOnlyMemory<byte> Serialize<TMessage>(TMessage message, MessageDescriptor? descriptor = null)
    {
        // v41 P3（对齐 Json 姊妹 v25 C7）：补 null 守卫——null 引用消息交给 MemoryPack 会静默
        // 产出 nil 载荷（反序列化得 null，错误远离序列化点），现入口抛 ArgumentNullException。
        // TMessage 为值类型时 ThrowIfNull 为 no-op（JIT 消除）
        ArgumentNullException.ThrowIfNull(message);

        // P3 修复（八轮评审）：泛型路径 descriptor 可选——非 null 时校验 ContentType 断链
        if (descriptor is not null)
        {
            ValidateDescriptorContentType(descriptor);
            // R11 F5：泛型路径补 ClrType 守卫（对齐 JSON 姊妹）——原实现只校验
            // ContentType，错误 descriptor 会静默序列化错误对象类型。
            ValidateDescriptorClrType<TMessage>(descriptor);
        }

        return MemoryPackSerializer.Serialize(message);
    }

    /// <inheritdoc />
    /// <remarks>
    /// T3-05：非泛型路径经注册表编译期委托；未注册描述符显式失败，
    /// 不回退到运行时 Type 查找（AOT 裁剪下该回退无法提供 Formatter 保留）。
    /// </remarks>
    public ReadOnlyMemory<byte> Serialize(object message, MessageDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(descriptor);
        ValidateDescriptorContentType(descriptor);
        var codecs = RequireCodecs(descriptor);
        return codecs.Serialize(message);
    }

    /// <inheritdoc />
    /// <remarks>T3-05：经注册表泛型委托直写。历史：1.22.0 的 (Type, writer, object)
    /// 重载基于 1.21.4 的误判，已勘正；本路径现用泛型 (TMessage, writer) 重载。</remarks>
    public void Serialize(object message, MessageDescriptor descriptor, System.Buffers.IBufferWriter<byte> destination)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(destination);
        ValidateDescriptorContentType(descriptor);
        RequireCodecs(descriptor).SerializeToWriter(message, destination);
    }

    /// <inheritdoc />
#pragma warning disable S4136 // 泛型重载紧跟 DAM 标注说明，非泛型实现按序列化/反序列化分组放置
    public object? Deserialize(ReadOnlySpan<byte> payload, MessageDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ValidateDescriptorContentType(descriptor);
        return RequireCodecs(descriptor).DeserializeNonGeneric(payload);
    }
#pragma warning restore S4136

    private MemoryPackMessageCodecs RequireCodecs(MessageDescriptor descriptor)
    {
        if (_codecs is null || !_codecs.TryGet(descriptor, out var codecs))
        {
            throw new InvalidOperationException(
                $"MemoryPack codecs for descriptor '{descriptor.Name}' v{descriptor.SchemaVersion} " +
                "are not registered. Register the message with AddMemoryPack<TMessage>() " +
                "through AddPalMemoryPackSerialization so a compiled generic delegate is captured.");
        }

        return codecs;
    }

    /// <inheritdoc />
    // P3 修复（二十一轮）：DAM 标注位置勘正——[return: DynamicallyAccessedMembers] 标注在
    // 返回值上无效（返回的 TMessage? 实例不作为反射目标，trimmer 对返回值不追踪成员保留），
    // 移到类型参数声明：TMessage 流入 MemoryPack 的运行时 Formatter 解析路径，其构造函数
    // 成员须被 trimmer 保留，意图声明在泛型参数上才被 ILLink 消费。
    public TMessage? Deserialize<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.NonPublicConstructors)] TMessage>(
        ReadOnlySpan<byte> payload, MessageDescriptor descriptor)
    {
        // v39 P3：补 null 守卫（对齐姊妹非泛型 Deserialize 同款）——原 null descriptor
        // 静默放行（ContentType 校验被 if 跳过、反序列化本体不使用 descriptor 照常成功），
        // 与接口契约（descriptor 必传）不符，null 应入口快速失败
        ArgumentNullException.ThrowIfNull(descriptor);
        // P3 修复（八轮评审）：ContentType 断链入口校验——descriptor 未参与反序列化本体，
        // 但传入错误 descriptor 应尽早暴露（v39 P3 起 null 已由上方守卫排除）
        ValidateDescriptorContentType(descriptor);
        // R11 F5：泛型反序列化同样校验 CLR 类型（对齐 JSON 姊妹）。
        ValidateDescriptorClrType<TMessage>(descriptor);

        return MemoryPackSerializer.Deserialize<TMessage>(payload);
    }

    /// <inheritdoc />
    /// <remarks>
    /// MemoryPackSerializer.Serialize 返回独立 byte[]；命中整段数组时直接交还，
    /// 避免 Outbox 持久化边界的第二次整载荷复制。
    /// </remarks>
    public byte[] SerializeToArray(object message, MessageDescriptor descriptor)
    {
        var payload = Serialize(message, descriptor);
        if (System.Runtime.InteropServices.MemoryMarshal.TryGetArray(payload, out var segment)
            && segment.Array is { } array
            && segment.Offset == 0
            && segment.Count == array.Length)
            return array;
        return payload.ToArray();
    }

    /// <summary>R11 F5：泛型路径的 descriptor.ClrType 必须与 TMessage 一致。</summary>
    private static void ValidateDescriptorClrType<TMessage>(MessageDescriptor descriptor)
    {
        if (descriptor.ClrType != typeof(TMessage))
            throw new ArgumentException(
                $"The descriptor is registered for CLR type '{descriptor.ClrType.FullName}' " +
                $"but the generic message type is '{typeof(TMessage).FullName}'. Pass a " +
                "descriptor registered for the generic type.",
                nameof(descriptor));
    }

    /// <summary>
    /// 校验 descriptor 的 ContentType 与本序列化器匹配——不匹配时抛
    /// <see cref="InvalidOperationException"/>，将"注册时漏传 contentType"的断链
    /// 失败从"消费方解析失败"提前到"序列化入口"。
    /// </summary>
    private static void ValidateDescriptorContentType(MessageDescriptor descriptor)
    {
        if (descriptor.ContentType != ContentTypes.MemoryPack)
            throw new InvalidOperationException(
                $"MessageDescriptor '{descriptor.Name}' was registered with ContentType " +
                $"'{descriptor.ContentType}', but MemoryPackMessageSerializer requires " +
                $"'{ContentTypes.MemoryPack}'. Pass contentType: ContentTypes.MemoryPack " +
                "when creating the MessageDescriptor.");
    }
}
