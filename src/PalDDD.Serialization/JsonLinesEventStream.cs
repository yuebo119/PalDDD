namespace PalDDD.Serialization.Json;


// ─────────────────────────────────────────────────────────────
// JSON Lines 逐行事件读写器（.NET 11 Preview 5）
// ─────────────────────────────────────────────────────────────
// 可选替代路径：可用于批量序列化场景，但当前 OutboxBatchProcessor 未接入
//（生产调用点 0；2026-10-21 勘正原「运行时集成路径」措辞）。
// v40 P3 勘正：原示例 new JsonLinesEventWriter(buffer).Write(msg, payload) 与实际
// API 不符（无 buffer 构造参数、无 Write 方法）——真实调用形态为无参构造 +
// SerializeLine<TMessage>(message, typeInfo)：
// 示例：new JsonLinesEventWriter().SerializeLine(msg, typeInfo)
// ─────────────────────────────────────────────────────────────

/// <summary>
/// JSON Lines (.jsonl) 逐行序列化器，专为事件流/Inbox 批量消费设计。<br/>
/// 每行一条事件，天然适配逐行解析，消除整批反序列化的内存峰值。<br/>
/// 使用 Phase A1 的 <c>GetTypeInfo&lt;T&gt;()</c> 强类型路径和
/// Phase A2 的池化 <c>Utf8JsonWriter</c> 实现高效逐行写出。
/// </summary>
#pragma warning disable CA1822 // Mark members as static — 设计为实例 API 供未来 DI/状态管理
public sealed class JsonLinesEventWriter
{
    /// <summary>序列化一条事件为 JSON Lines 格式的一行（含尾部 \n）。</summary>
    /// <remarks>
    /// ⚠️ <b>重入限制（v28 P3 声明，镜像 JsonMessageSerializer v27 同款；v29 P3 勘正）</b>：ThreadStatic 池
    /// （<c>_tlsWriter</c>/<c>_tlsBuffer</c>）非重入安全——自定义 JsonConverter.Write 内
    /// 回调同线程 <c>SerializeLine</c> 会清空外层缓冲（入口 <c>GetOrCreateBufferWriter</c>
    /// 的 <c>Clear()</c> + <c>GetOrCreateWriter</c> 的 <c>Reset()</c> 使外层已写内容丢失）。
    /// v29 勘正：池字段为 static [ThreadStatic]（挂线程不挂实例），"使用独立实例"无法规避——
    /// 同线程嵌套序列化共用同一 TLS 池，跨实例不隔离；唯一规避路径是避开 converter 内回调
    /// （嵌套值先物化再进入外层序列化）。多态信封等嵌套场景受此约束。
    /// </remarks>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Major Code Smell",
        "S2325:Methods and properties that don't access instance data should be static",
        Justification = "实例 API 保持调用形态；TLS 池是静态实现细节。")]
    public ReadOnlyMemory<byte> SerializeLine<TMessage>(
        TMessage message,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TMessage> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(typeInfo);

        using var poolScope = new PoolScope();
        var bufferWriter = GetOrCreateBufferWriter();
        var writer = GetOrCreateWriter(bufferWriter);

        System.Text.Json.JsonSerializer.Serialize(writer, message, typeInfo);
        writer.Flush();

        // JSON Lines 格式规范要求 \n 作为行分隔符（jsonlines.org），
        // 与 JsonSerializerOptions.NewLine（影响缩进输出的换行符）是不同概念。
        // 此处不使用 NewLine 是因为 JSON Lines 标准固定为 \n。
        bufferWriter.GetSpan(1)[0] = (byte)'\n';
        bufferWriter.Advance(1);

        return bufferWriter.WrittenSpan.ToArray();
    }

    // ── ThreadLocal 池化（复用 Phase A2 机制）──
    // 权衡（八轮评审 P3）：过大数据（如 MB 级事件行）后 TLS 持峰值容量不缩——
    // ArrayBufferWriter 内部缓冲按历史峰值保留，线程退出才回收；线程池长驻线程
    // 数 × 峰值容量即最坏驻留。可接受（事件行负载量级有界），如需回收改 ArrayPool 租借。
    // P3 修复（十七轮）· 并存声明：本池与 JsonMessageSerializer 的 ThreadStatic 池
    // 是两套独立实现（两套池并存，每线程最坏 2×(writer+buffer) 峰值驻留）——
    // 合并需抽出公共 Writer 池抽象，现权衡保留两套。

    [ThreadStatic]
    private static System.Text.Json.Utf8JsonWriter? _tlsWriter;

    [ThreadStatic]
    private static int _poolDepth;

    /// <summary>T3-18：线程内池重入守卫（同 JsonMessageSerializer.PoolScope）。</summary>
#pragma warning disable S1144, S2325, S3010, S2696, CA1822 // using 作用域守卫：Dispose 由编译器生成的 finally 调用，静态字段按线程语义刻意共享
    private readonly ref struct PoolScope
    {
        public PoolScope()
        {
            if (++_poolDepth > 1)
            {
                _poolDepth--;
                throw new InvalidOperationException(
                    "JsonLinesEventStream 的线程本地序列化池不可重入：自定义 JsonConverter.Write 内"
                    + "不得同线程回调 SerializeLine（会清空外层缓冲并产出截断 JSON）。");
            }
        }

        public void Dispose() => _poolDepth--;
    }
    [ThreadStatic]
    private static System.Buffers.ArrayBufferWriter<byte>? _tlsBuffer;

    /// <summary>TLS 缓冲驻留上限（R9/P2-1）——超阈值弃槽重建（256B 起步），
    /// 驻留从「历史峰值」收敛为有界（详见 JsonMessageSerializer 同款常量声明）。</summary>
    private const int MaxResidentBufferBytes = 256 * 1024;

    private static System.Buffers.ArrayBufferWriter<byte> GetOrCreateBufferWriter()
    {
        var buf = _tlsBuffer;
        if (buf is null || buf.Capacity > MaxResidentBufferBytes) // R9/P2-1：超阈值弃槽重建
        {
            buf = new System.Buffers.ArrayBufferWriter<byte>(256);
            _tlsBuffer = buf;
        }
        else
        {
            buf.Clear();
        }
        return buf;
    }

    private static System.Text.Json.Utf8JsonWriter GetOrCreateWriter(
        System.Buffers.IBufferWriter<byte> bufferWriter)
    {
        var w = _tlsWriter;
        if (w is null)
        {
            w = new System.Text.Json.Utf8JsonWriter(bufferWriter);
            _tlsWriter = w;
        }
        else
        {
            w.Reset(bufferWriter);
        }
        return w;
    }
}
// v40 P3：Writer 区域 CA1822 豁免到此为止——Reader 区域独立声明（见下方）
#pragma warning restore CA1822

/// <summary>
/// JSON Lines (.jsonl) 逐行反序列化器。<br/>
/// 一次读取整块 payload，按 \n 拆分，每行独立反序列化为一条事件。<br/>
/// 换行检测走单字节 <c>IndexOf</c> 向量化快速路径（R1/C-F10——原单元素 SearchValues 无 SIMD 优势）。
/// </summary>
// v40 P3：Reader 区域独立声明 CA1822 豁免（设计为实例 API，同 Writer 类注释）——
// 原实现经文件尾 restore 前的宽作用域连带豁免，见文件尾收窄说明
#pragma warning disable CA1822 // Mark members as static — 设计为实例 API 供未来 DI/状态管理
public sealed class JsonLinesEventReader
{
    /// <summary>从 JSON Lines payload 中逐行反序列化出所有事件。</summary>
    /// <param name="payload">UTF-8 JSON Lines 数据，事件间以 \n 分隔</param>
    /// <param name="typeInfo">源生成的强类型 metadata</param>
    /// <returns>反序列化后的事件列表</returns>
    /// <remarks>
    /// P3 修复（十七轮）· 契约声明：行内容为 JSON <c>null</c> 字面量时<b>静默跳过</b>
    /// （<c>Deserialize</c> 返回 null 不入结果，不抛错、不产生占位项）；空行
    /// （连续 \n）同样跳过。调用方不应依赖 null 行产生任何可观察效应。
    /// <para>R1（C-F10，2026-10-14 性能实施轮）：单字节换行检测改 <c>IndexOf((byte)'\n')</c>
    /// 直调——.NET 8+ 对单字节 IndexOf 已有向量化快速路径，原单元素 SearchValues 经
    /// 委托间接层量级持平或略慢（微 CPU 项，SIMD 优势需多字节集合）。</para>
    /// </remarks>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Major Code Smell",
        "S2325:Methods and properties that don't access instance data should be static",
        Justification = "实例 API 保持调用形态；TLS 池是静态实现细节。")]
    public IReadOnlyList<TMessage> DeserializeAll<TMessage>(
        ReadOnlyMemory<byte> payload,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TMessage> typeInfo)
        where TMessage : class
    {
        ArgumentNullException.ThrowIfNull(typeInfo);

        if (payload.IsEmpty)
            return [];

        var span = payload.Span;
        // v53 P2：剥离 UTF-8 BOM（EF BB BF）——v52 CRLF 修复认定输入源含"Windows 编辑器
        // 或上游系统输出的 .jsonl"，同源文件首行常带 BOM（PowerShell 导出/Notepad 保存），
        // 残留时首行 Deserialize 抛 JsonException（'0xEF' 非法值起始），且无 BOM 指向性
        if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
            span = span[3..];
        List<TMessage> result = [];

        var start = 0;
        var lineNumber = 0;
        while (start < span.Length)
        {
            lineNumber++;
            var remaining = span.Slice(start);
            var idx = remaining.IndexOf((byte)'\n'); // R1（C-F10）：单字节直检（原 s_newline SearchValues 已删）
            var lineLen = idx < 0 ? remaining.Length : idx;

            if (lineLen > 0)
            {
                var line = remaining.Slice(0, lineLen);
                // v52 P2：剥离 CRLF 行尾残留的 '\r'——Writer 自产 LF，但 Windows 编辑器
                // 或上游系统输出的 .jsonl 常含 \r\n 行尾；'\r' 残留导致空行变 "\r"（lineLen=1
                // 非空不跳过）和行尾 JsonException（非法 JSON token）
                if (line[lineLen - 1] == '\r')
                    line = line.Slice(0, lineLen - 1);
                if (line.Length > 0)
                {
                    TMessage? msg;
                    try
                    {
                        msg = System.Text.Json.JsonSerializer.Deserialize(line, typeInfo);
                    }
                    catch (System.Text.Json.JsonException ex)
                    {
                        // R13 F23：JsonException 的行号/位置相对每次单行 Deserialize（恒为
                        // 第 1 行），多行 .jsonl 无法定位坏行。包装时带文档级行号，原 Path/
                        // LineNumber/BytePositionInLine 保留；MA0054：原始异常挂 InnerException。
                        throw new System.Text.Json.JsonException(
                            $"JSON Lines parse failed at line {lineNumber}: {ex.Message}",
                            ex.Path,
                            ex.LineNumber,
                            ex.BytePositionInLine,
                            ex);
                    }

                    if (msg is not null)
                        result.Add(msg);
                }
            }

            start += lineLen + (idx < 0 ? 0 : 1); // skip \n
        }

        return result;
    }
}
// v40 P3：CA1822 抑制由单条宽作用域（disable 于 Writer 类前、restore 于文件尾）
// 拆为 Writer/Reader 两段独立声明——原作用域连带豁免 JsonLinesEventReader（隐性
// 豁免无声明理由）。Reader 与 Writer 同属"实例 API 供未来 DI/状态管理"设计
//（DeserializeAll 同样不访问实例状态），豁免意图不变，但各自显式声明，
// 避免未来在该区域新增成员时被沉默放过
#pragma warning restore CA1822

#pragma warning restore S1144, S2325, S3010, S2696, CA1822
