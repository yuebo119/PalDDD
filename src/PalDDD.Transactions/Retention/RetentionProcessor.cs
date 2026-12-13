// ─────────────────────────────────────────────────────────────
// 🧹 RetentionProcessor — 分批清理执行器
// ─────────────────────────────────────────────────────────────

using Microsoft.Extensions.Options;

namespace PalDDD.Transactions;

/// <summary>按 <see cref="RetentionOptions"/> 执行一轮分批清理（Scoped）。</summary>
public sealed class RetentionProcessor
{
    private readonly IRetentionStore _store;
    private readonly IOptionsMonitor<RetentionOptions> _options;
    private readonly TimeProvider _timeProvider;

    /// <summary>构造清理执行器。</summary>
    public RetentionProcessor(
        IRetentionStore store,
        IOptionsMonitor<RetentionOptions> options,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(options);
        _store = store;
        _options = options;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>执行一轮清理；每个表最多 <see cref="RetentionOptions.MaxBatchesPerTick"/> 批。</summary>
    public async ValueTask<RetentionResult> RunOnceAsync(CancellationToken ct = default)
    {
        var options = _options.CurrentValue;
        options.Validate();
        var now = _timeProvider.GetUtcNow();

        var outboxCutoff = now - options.OutboxRetention;
        var inboxCutoff = now - options.InboxRetention;

        // T2-12：三路清理互不依赖。store 显式声明支持并发（独立连接/会话）时并行执行，
        // 单轮墙钟耗时由三路之和降为三者最大；未声明时串行——内置三栈各自持有单个
        // 连接或 DbContext，并发访问同一实例会冲突。
        if (_store is IRetentionStoreSupportsConcurrency)
        {
            var outboxTask = RunBatchesAsync(
                (cutoff, n, token) => _store.DeleteExpiredOutboxAsync(cutoff, n, options.DeleteDeadOutboxMessages, token),
                outboxCutoff, options, ct).AsTask();
            var inboxTask = RunBatchesAsync(
                (cutoff, n, token) => _store.DeleteExpiredInboxAsync(cutoff, n, options.DeleteFailedInboxMessages, token),
                inboxCutoff, options, ct).AsTask();
            var idempotencyTask = RunBatchesAsync(
                (cutoff, n, token) => _store.DeleteExpiredIdempotencyAsync(cutoff, n, token),
                now, options, ct).AsTask();

            await Task.WhenAll(outboxTask, inboxTask, idempotencyTask).ConfigureAwait(false);
            // 三个任务均已成功完成，再 await 取结果（无阻塞；不用 .Result，守卫禁止）。
            return new RetentionResult(
                await outboxTask.ConfigureAwait(false),
                await inboxTask.ConfigureAwait(false),
                await idempotencyTask.ConfigureAwait(false));
        }

        var outbox = await RunBatchesAsync(
            (cutoff, n, token) => _store.DeleteExpiredOutboxAsync(cutoff, n, options.DeleteDeadOutboxMessages, token),
            outboxCutoff, options, ct).ConfigureAwait(false);
        var inbox = await RunBatchesAsync(
            // ADR-039 / 审计 A2/G4：Failed 行默认保留（待人工处置）；需要清理由调用方
            // 通过 options 显式开启（对齐 Outbox 的 DeleteDeadOutboxMessages）。
            (cutoff, n, token) => _store.DeleteExpiredInboxAsync(cutoff, n, options.DeleteFailedInboxMessages, token),
            inboxCutoff, options, ct).ConfigureAwait(false);
        var idempotency = await RunBatchesAsync(
            (cutoff, n, token) => _store.DeleteExpiredIdempotencyAsync(cutoff, n, token),
            now, options, ct).ConfigureAwait(false);

        return new RetentionResult(outbox, inbox, idempotency);
    }

    private static async ValueTask<int> RunBatchesAsync(
        Func<DateTimeOffset, int, CancellationToken, ValueTask<int>> delete,
        DateTimeOffset cutoff,
        RetentionOptions options,
        CancellationToken ct)
    {
        var total = 0;
        for (var batch = 0; batch < options.MaxBatchesPerTick; batch++)
        {
            var deleted = await delete(cutoff, options.BatchSize, ct).ConfigureAwait(false);
            total += deleted;
            if (deleted < options.BatchSize)
                break;
        }
        return total;
    }
}
