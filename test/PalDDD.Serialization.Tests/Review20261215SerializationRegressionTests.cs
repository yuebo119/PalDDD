using System.Buffers;
using System.Runtime.CompilerServices;
using PalDDD.Serialization.Json;

namespace PalDDD.Serialization.Tests;

// ─────────────────────────────────────────────────────────────
// 2026-12-15 评审回归锁：R23（直写外部缓冲后释放目标引用）
// ─────────────────────────────────────────────────────────────

/// <summary>2026-12-15 评审序列化器回归锁定。</summary>
public sealed class Review20261215SerializationRegressionTests
{
    /// <summary>R23：直写外部 IBufferWriter 返回后，线程静态 writer 不得继续持有目标引用。</summary>
    [Test]
    public async Task R23_SerializeToExternalDestination_ReleasesDestinationReference()
    {
        var serializer = new JsonMessageSerializer(MessageCatalog.Empty);
        var descriptor = MessageDescriptor.Create(TestJsonContext.Default.TestMessage, "r23-message");

        var weak = SerializeAndRelease(serializer, descriptor);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        await Assert.That(weak.IsAlive).IsFalse()
            .Because("线程静态 writer 返回后必须解除外部 destination 引用（修前 1MiB 缓冲在下次同线程调用前一直存活）");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference SerializeAndRelease(JsonMessageSerializer serializer, MessageDescriptor descriptor)
    {
        var buffer = new ArrayBufferWriter<byte>(1024 * 1024);
        serializer.Serialize(new TestMessage("x", 1), descriptor, buffer);
        return new WeakReference(buffer);
    }
}
