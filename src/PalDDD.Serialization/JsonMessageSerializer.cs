// ─────────────────────────────────────────────────────────────
// 📝 JsonMessageSerializer — JSON 序列化实现（JsonTypeInfo 强类型）
// ─────────────────────────────────────────────────────────────
using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace PalDDD.Serialization.Json;

// ─────────────────────────────────────────────────────────────
// JSON 消息序列化器 — AOT-first，支持 GetTypeInfo<T>() 强类型路径 + 池化 Writer
// ─────────────────────────────────────────────────────────────

/// <summary>
/// System.Text.Json 消息序列化器，AOT 兼容，零反射。<br/>
/// 支持通过 <see cref="JsonSerializerOptions"/> 注入实现 .NET 11 的强类型
/// <c>GetTypeInfo&lt;T&gt;()</c> 路径，消除值类型序列化的装箱开销。<br/>
/// 通过 <c>Utf8JsonWriter.Reset(IBufferWriter&lt;byte&gt;)</c> 复用 Writer，减少热路径分配。
/// </summary>
/// <remarks>
/// ⚠️ <b>重入限制（v27 P3 声明；v29 P3 勘正）</b>：ThreadStatic 池（<c>_tlsWriter</c>/<c>_tlsBufferWriter</c>）
/// 非重入安全——自定义 JsonConverter.Write 内回调同线程 <c>Serialize</c> 会清空外层缓冲
/// （入口 <c>bufferWriter.Clear()</c> + <c>writer.Reset()</c> 使外层已写内容丢失）。
/// v29 勘正：池字段为 static [ThreadStatic]（挂线程不挂实例），"使用独立实例"无法规避——
/// 同线程嵌套序列化共用同一 TLS 池，跨实例不隔离；唯一规避路径是避开 converter 内回调
/// （嵌套值先物化再进入外层序列化）。多态信封等嵌套场景受此约束。
/// </remarks>
public sealed class JsonMessageSerializer : IMessageSerializer
{
    private readonly IMessageCatalog _messageCatalog;
    private readonly JsonSerializerOptions? _options;

#pragma warning disable S2696 // ThreadStatic 池刻意跨实例/线程复用（类头重入声明）
    // ThreadLocal Writer 池 — 每线程最多缓存一个 Utf8JsonWriter 和 ArrayBufferWriter
    // 权衡（八轮评审 P3）：过大数据（如 MB 级 payload）后 TLS 持峰值容量不缩——
    // ArrayBufferWriter 内部缓冲按历史峰值保留，线程退出才回收；线程池长驻线程
    // 数 × 峰值容量即最坏驻留。可接受（消息负载量级有界），如需回收改 ArrayPool 租借。
    // P3 修复（十七轮）· 并存声明：本池与 JsonLinesEventWriter 的 ThreadStatic 池
    // 是两套独立实现（两套池并存，每线程最坏 2×(writer+buffer) 峰值驻留）——
    // 合并需抽出公共 Writer 池抽象，现权衡保留两套。
    [ThreadStatic]
    private static Utf8JsonWriter? _tlsWriter;

    [ThreadStatic]
    private static ArrayBufferWriter<byte>? _tlsBufferWriter;

    [ThreadStatic]
    private static int _poolDepth;

    /// <summary>
    /// T3-18：线程内池重入守卫。类头与各处 P3 声明已记录「自定义 JsonConverter.Write
    /// 内同线程回调 Serialize 会清空外层缓冲并产出截断 JSON」，但此前只有注释没有防线。
    /// 深度 &gt; 1 立即显式失败，把静默数据损坏变成可定位异常（成本：一次 int 自增）。
    /// </summary>
#pragma warning disable S1144, S2325, S3010, S2696, CA1822 // using 作用域守卫：Dispose 由编译器生成的 finally 调用，静态字段按线程语义刻意共享
    private readonly ref struct PoolScope
    {
        public PoolScope()
        {
            if (++_poolDepth > 1)
            {
                _poolDepth--;
                throw new InvalidOperationException(
                    "JsonMessageSerializer 的线程本地序列化池不可重入：自定义 JsonConverter.Write 内"
                    + "不得同线程回调 Serialize / SerializeToUtf8Bytes（会清空外层缓冲并产出截断 JSON）。");
            }
        }

        public void Dispose() => _poolDepth--;
    }

    /// <summary>
    /// TLS 缓冲驻留上限（R9/P2-1，2026-10-14 性能实施轮）——历史峰值超过本值（256KB）的
    /// 缓冲在下次入口被弃槽重建（256B 起步），把「按历史峰值无限驻留」收敛为有界驻留
    /// （长驻线程 × 峰值 的稳态 RSS 压到 阈值 × 线程数 内）；小载荷常态不触发（零额外成本）。
    /// </summary>
    private const int MaxResidentBufferBytes = 256 * 1024;

    /// <summary>
    /// 使用默认构造路径创建序列化器。<br/>
    /// 泛型方法通过 <c>(JsonTypeInfo&lt;TMessage&gt;)descriptor.JsonTypeInfo</c>
    /// 强制转换获取 metadata，对引用类型无额外开销。
    /// </summary>
    /// <param name="messageCatalog">消息元数据目录，用于无 descriptor 参数的重载</param>
    public JsonMessageSerializer(IMessageCatalog messageCatalog)
    {
        ArgumentNullException.ThrowIfNull(messageCatalog);
        _messageCatalog = messageCatalog;
        _options = null; // 走原始强制转换路径
    }

    /// <summary>
    /// 使用指定 <paramref name="options"/> 创建序列化器。<br/>
    /// .NET 11 上 <c>options.GetTypeInfo&lt;TMessage&gt;()</c> 返回强类型
    /// <see cref="System.Text.Json.Serialization.Metadata.JsonTypeInfo{TMessage}"/>，
    /// 对值类型消息实现零装箱。<br/>
    /// 同时使用 <c>Utf8JsonWriter.Reset()</c> 复用 Writer，减少热路径分配。
    /// </summary>
    /// <param name="messageCatalog">消息元数据目录</param>
    /// <param name="options">JSON 序列化选项，必须使用源生成上下文实例</param>
    public JsonMessageSerializer(IMessageCatalog messageCatalog, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(messageCatalog);
        ArgumentNullException.ThrowIfNull(options);

        _messageCatalog = messageCatalog;
        _options = options;
    }

    /// <inheritdoc />
    public string ContentType => ContentTypes.Json;

    /// <inheritdoc />
    /// <remarks>
    /// 📐 <b>options 路径忽略 descriptor（八轮评审声明）</b>：构造时传入了
    /// <see cref="JsonSerializerOptions"/> 的情况下，本方法走
    /// <c>options.GetTypeInfo&lt;TMessage&gt;()</c> 强类型路径，<paramref name="descriptor"/>
    /// 参数不参与序列化。调用方必须保证传入的 options 与 catalog 注册
    /// <see cref="MessageDescriptor.JsonTypeInfo"/> 时所用的是同一实例/同源配置——
    /// 否则泛型路径（options 源）与非泛型路径（descriptor 源）的类型绑定分叉，
    /// 可能产出不同 JSON 形状。此不同源无法在序列化器内廉价检测，属调用方契约。<br/>
    /// 📐 <b>options 路径仍要求类型在 catalog 注册（P3 修复·二十一轮 remark 勘正）</b>：
    /// 未显式传 <paramref name="descriptor"/> 时，catalog 查找（含未注册即抛）发生在
    /// options 路径分派<b>之前</b>——这是框架统一注册约定（所有消息类型进
    /// <see cref="IMessageCatalog"/>），descriptor 先于 options 查找用于两条路径的
    /// 行为一致性校验：未注册类型无论走哪条路径都在入口处以同一错误暴露，
    /// 而非 options 路径静默放行、descriptor 路径抛错的分叉行为。
    /// </remarks>
    public ReadOnlyMemory<byte> Serialize<TMessage>(TMessage message, MessageDescriptor? descriptor = null)
    {
        // v25 P3 勘正族 C7：补 null 守卫，对齐非泛型版（下方 Serialize(object, ...)）与
        // JsonLinesEventWriter.SerializeLine 姊妹。行为变更：null 引用消息原静默产出 "null"
        // 载荷，现抛 ArgumentNullException。TMessage 为值类型时 ThrowIfNull 为 no-op（JIT 消除）
        ArgumentNullException.ThrowIfNull(message);

        descriptor ??= _messageCatalog.Find(typeof(TMessage))
            ?? throw new InvalidOperationException(
                $"Message type '{typeof(TMessage).FullName}' is not registered in MessageCatalog.");

        // R11 F5：ContentType 断链入口校验（对齐 MemoryPack 姊妹）——descriptor 声明
        // MemoryPack 却走 JSON 序列化会让下游按错误格式解析；原实现只在 ClrType 腿设防。
        ValidateDescriptorContentType(descriptor);

        // v29 P3 修复：显式 descriptor 补 ClrType 守卫——descriptor 注册类型与 TMessage 不符时
        // 原直接强转 (JsonTypeInfo<TMessage>) 抛无指向性的 InvalidCastException（堆栈落在
        // 强转行）；改抛指向性 ArgumentException（消息注明期望/实际类型），对齐非泛型版
        // 显式契约。经 catalog 按 typeof(TMessage) 解析的路径不受影响（键即类型）
        if (descriptor.ClrType != typeof(TMessage))
            throw new ArgumentException(
                $"The descriptor is registered for CLR type '{descriptor.ClrType.FullName}' but the generic message type is '{typeof(TMessage).FullName}'. Pass a descriptor registered for the generic type.",
                nameof(descriptor));

        if (_options is not null)
        {
            // .NET 11 强类型路径：GetTypeInfo<T>() 返回 JsonTypeInfo<TMessage>，零装箱
            var typedInfo = _options.GetTypeInfo<TMessage>();
            return SerializePooled(message, typedInfo);
        }

        // 默认路径：通过 descriptor 的 JsonTypeInfo 强制转换（引用类型无额外开销）
        var legacyInfo = (System.Text.Json.Serialization.Metadata.JsonTypeInfo<TMessage>)descriptor.JsonTypeInfo;
        // 优化（二十五轮 C1）：接线已存在的 SerializePooled（ThreadStatic 池化 writer+buffer）——
        // 此前默认路径绕过池化走 SerializeToUtf8Bytes 每次分配；同 typeInfo 同输出字节
        return SerializePooled(message, legacyInfo);
    }

    /// <inheritdoc />
    public ReadOnlyMemory<byte> Serialize(object message, MessageDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(descriptor);

        // R11 F5：ContentType 断链入口校验（对齐 MemoryPack 姊妹）。
        ValidateDescriptorContentType(descriptor);

        // v39 P3：补 ClrType 一致性守卫（镜像 v29 泛型版 Serialize/Deserialize 同款守卫
        // 形态）——运行时类型与 descriptor 注册类型不符时，原直接以 descriptor.JsonTypeInfo
        // 序列化（探针实证抛裸 InvalidCastException，堆栈落在序列化内部，无指向性）；
        // 改抛指向性 ArgumentException（消息注明期望/实际类型）。null 已由上方 ThrowIfNull
        // 排除，is not null 仅为可空流分析显式化
        if (message is not null && message.GetType() != descriptor.ClrType)
            throw new ArgumentException(
                $"The descriptor is registered for CLR type '{descriptor.ClrType.FullName}' but the message runtime type is '{message.GetType().FullName}'. Pass a descriptor registered for the message type.",
                nameof(message));

        // ITM-221 修复（三十二轮）：非泛型路径接入 ThreadStatic 池化（二十五轮 C1 仅覆盖
        // 泛型路径）——KafkaBroker/RabbitMqBroker 的发布热路径恰走本重载，此前每次
        // SerializeToUtf8Bytes 内部新建 Writer/Buffer 分配；非泛型 JsonTypeInfo 重载
        // 与泛型同款池化路径，输出字节一致。
        // v27 P3：本路径与 SerializePooled 共用同一 ThreadStatic 池——同样非重入安全
        // （converter 内回调同线程 Serialize 会清空外层缓冲，详见类头重入限制声明）。
        using var poolScope = new PoolScope();
        var bufferWriter = _tlsBufferWriter;
        if (bufferWriter is null || bufferWriter.Capacity > MaxResidentBufferBytes) // R9/P2-1：超阈值弃槽重建
        {
            bufferWriter = new ArrayBufferWriter<byte>(256);
            _tlsBufferWriter = bufferWriter; // NOSONAR: S2696 ThreadStatic 池刻意跨实例/线程复用（类头重入声明）
        }
        else
        {
            bufferWriter.Clear();
        }

        var writer = _tlsWriter;
        if (writer is null)
        {
            writer = new Utf8JsonWriter(bufferWriter);
            _tlsWriter = writer; // NOSONAR: S2696 ThreadStatic 池刻意跨实例/线程复用（类头重入声明）
        }
        else
        {
            writer.Reset(bufferWriter);
        }

        System.Text.Json.JsonSerializer.Serialize(writer, message, descriptor.JsonTypeInfo);
        writer.Flush();

        return bufferWriter.WrittenSpan.ToArray();
    }

    /// <inheritdoc />
    /// <remarks>
    /// R8/P1-1（ADR-029）：直写零拷贝形态——池化 <c>Utf8JsonWriter</c> 经
    /// <c>Reset(destination)</c> 直接写入调用方缓冲，免除内存重载返回前的
    /// <c>WrittenSpan.ToArray()</c> 精确分配 + 整载荷拷贝。输出字节与内存重载逐位一致。
    /// 与 <see cref="Serialize(object, MessageDescriptor)"/> 共用同一 TLS Writer——
    /// 同款非重入限制（类头声明）；本方法不触碰 TLS BufferWriter（缓冲归调用方）。
    /// </remarks>
    public void Serialize(object message, MessageDescriptor descriptor, System.Buffers.IBufferWriter<byte> destination)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(destination);

        // R11 F5：ContentType 断链入口校验（对齐 MemoryPack 姊妹）。
        ValidateDescriptorContentType(descriptor);

        // ClrType 一致性守卫（对齐 Serialize(object, descriptor) v39 P3 同款）
        if (message.GetType() != descriptor.ClrType)
            throw new ArgumentException(
                $"The descriptor is registered for CLR type '{descriptor.ClrType.FullName}' but the message runtime type is '{message.GetType().FullName}'. Pass a descriptor registered for the message type.",
                nameof(message));

        using var poolScope = new PoolScope();
        var writer = _tlsWriter;
        if (writer is null)
        {
            writer = new Utf8JsonWriter(destination);
            _tlsWriter = writer; // NOSONAR: S2696 ThreadStatic 池刻意跨实例/线程复用（类头重入声明）
        }
        else
        {
            writer.Reset(destination);
        }

        try
        {
            System.Text.Json.JsonSerializer.Serialize(writer, message, descriptor.JsonTypeInfo);
            writer.Flush();
        }
        finally
        {
            // R23（2026-12-15 评审）：解除对外部 destination 的引用——线程静态 writer 不得
            // 延长调用方缓冲的存活（修前 Return 后到下次调用前一直持有 1MiB 外部缓冲）。
            // 重置回线程自有小缓冲（复用 _tlsBufferWriter 池）；异常路径同样解除引用。
            var tlsBuffer = _tlsBufferWriter;
            if (tlsBuffer is null || tlsBuffer.Capacity > MaxResidentBufferBytes)
            {
                tlsBuffer = new ArrayBufferWriter<byte>(256);
                _tlsBufferWriter = tlsBuffer;
            }
            writer.Reset(tlsBuffer);
        }
    }

    /// <inheritdoc />
    public object? Deserialize(ReadOnlySpan<byte> payload, MessageDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);

        // R11 F5：ContentType 断链入口校验（对齐 MemoryPack 姊妹）。
        ValidateDescriptorContentType(descriptor);

        return System.Text.Json.JsonSerializer.Deserialize(payload, descriptor.JsonTypeInfo);
    }

    /// <inheritdoc />
    public TMessage? Deserialize<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.NonPublicConstructors)] TMessage>(
        ReadOnlySpan<byte> payload, MessageDescriptor descriptor)  // P3（二十三轮）：对齐接口 DAM 标注（IL2095）
    {
        ArgumentNullException.ThrowIfNull(descriptor);

        // R11 F5：ContentType 断链入口校验（对齐 MemoryPack 姊妹）。
        ValidateDescriptorContentType(descriptor);

        // v29 P3 修复：显式 descriptor 补 ClrType 守卫（对齐泛型 Serialize 同款）——
        // 类型不符时原在下方强转抛裸 InvalidCastException，改抛指向性 ArgumentException
        if (descriptor.ClrType != typeof(TMessage))
            throw new ArgumentException(
                $"The descriptor is registered for CLR type '{descriptor.ClrType.FullName}' but the generic message type is '{typeof(TMessage).FullName}'. Pass a descriptor registered for the generic type.",
                nameof(descriptor));

        if (_options is not null)
        {
            // .NET 11 强类型路径：GetTypeInfo<T>() 零装箱
            var typedInfo = _options.GetTypeInfo<TMessage>();
            return System.Text.Json.JsonSerializer.Deserialize(payload, typedInfo);
        }

        // 默认路径：强制转换
        var legacyInfo = (System.Text.Json.Serialization.Metadata.JsonTypeInfo<TMessage>)descriptor.JsonTypeInfo;
        return System.Text.Json.JsonSerializer.Deserialize(payload, legacyInfo);
    }

    /// <inheritdoc />
    /// <remarks>
    /// <see cref="Serialize(object, MessageDescriptor)"/> 已由 <c>WrittenSpan.ToArray()</c>
    /// 产出独立精确数组；本方法命中时直接交还该数组，不再复制。
    /// </remarks>
    public byte[] SerializeToArray(object message, MessageDescriptor descriptor)
    {
        var payload = Serialize(message, descriptor);
        if (MemoryMarshal.TryGetArray(payload, out var segment)
            && segment.Array is { } array
            && segment.Offset == 0
            && segment.Count == array.Length)
            return array;
        return payload.ToArray();
    }

    // ── 池化序列化路径 ─────────────────────────────────────

    /// <summary>R11 F5：descriptor 的 ContentType 必须与本序列化器一致。</summary>
    private static void ValidateDescriptorContentType(MessageDescriptor descriptor)
    {
        if (descriptor.ContentType != ContentTypes.Json)
            throw new InvalidOperationException(
                $"MessageDescriptor '{descriptor.Name}' was registered with ContentType " +
                $"'{descriptor.ContentType}', but JsonMessageSerializer requires " +
                $"'{ContentTypes.Json}'. Pass contentType: ContentTypes.Json when creating " +
                "the MessageDescriptor.");
    }

    /// <summary>
    /// 使用 <c>Utf8JsonWriter.Reset(IBufferWriter&lt;byte&gt;)</c> 复用 Writer 的池化序列化路径。<br/>
    /// 消除每次 <c>SerializeToUtf8Bytes</c> 内部创建的 Writer 对象分配。
    /// </summary>
    /// <remarks>
    /// ⚠️ v27 P3（v29 P3 勘正）：ThreadStatic 池非重入安全——自定义 JsonConverter.Write 内
    /// 回调同线程 Serialize 会清空外层缓冲；池字段为 static [ThreadStatic]（挂线程不挂
    /// 实例），使用独立实例无法规避——同线程嵌套序列化共用同一 TLS 池，跨实例不隔离，
    /// 唯一规避路径是避开 converter 内回调（详见类头重入限制声明）。
    /// </remarks>
    private static ReadOnlyMemory<byte> SerializePooled<TMessage>(
        TMessage message,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TMessage> typeInfo)
    {
        using var poolScope = new PoolScope();
        var bufferWriter = _tlsBufferWriter;
        if (bufferWriter is null || bufferWriter.Capacity > MaxResidentBufferBytes) // R9/P2-1：超阈值弃槽重建（同非泛型路径）
        {
            bufferWriter = new ArrayBufferWriter<byte>(256);
            _tlsBufferWriter = bufferWriter; // NOSONAR: S2696 ThreadStatic 池刻意跨实例/线程复用（类头重入声明）
        }
        else
        {
            bufferWriter.Clear();
        }

        var writer = _tlsWriter;
        if (writer is null)
        {
            writer = new Utf8JsonWriter(bufferWriter);
            _tlsWriter = writer; // NOSONAR: S2696 ThreadStatic 池刻意跨实例/线程复用（类头重入声明）
        }
        else
        {
            writer.Reset(bufferWriter);
        }

        System.Text.Json.JsonSerializer.Serialize(writer, message, typeInfo);
        writer.Flush();

        return bufferWriter.WrittenSpan.ToArray();
    }
}

#pragma warning restore S1144, S2325, S3010, S2696, CA1822
