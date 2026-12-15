using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;

namespace PalDDD.Integration.Tests;

/// <summary>
/// D3 测试辅助：包装 DbConnection 统计物理命令执行次数（Dapper 无内置命令拦截器）。
/// </summary>
internal sealed class CountingDbConnection(DbConnection inner) : DbConnection
{
    private int _commandCount;
    private int _beginCount;
    private int _commitCount;
    private int _rollbackCount;
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _commands = new();

    public int CommandCount => Volatile.Read(ref _commandCount);

    public int BeginCount => Volatile.Read(ref _beginCount);

    public int CommitCount => Volatile.Read(ref _commitCount);

    public int RollbackCount => Volatile.Read(ref _rollbackCount);

    public IReadOnlyList<string> Commands => _commands.ToArray();

    public void Reset()
    {
        Interlocked.Exchange(ref _commandCount, 0);
        Interlocked.Exchange(ref _beginCount, 0);
        Interlocked.Exchange(ref _commitCount, 0);
        Interlocked.Exchange(ref _rollbackCount, 0);
        while (_commands.TryDequeue(out _))
        {
        }
    }

    internal void OnCommit() => Interlocked.Increment(ref _commitCount);

    internal void OnRollback() => Interlocked.Increment(ref _rollbackCount);

    private void Record(string sql)
    {
        Interlocked.Increment(ref _commandCount);
        _commands.Enqueue(sql);
    }

    [AllowNull]
    public override string ConnectionString
    {
        get => inner.ConnectionString;
        set => inner.ConnectionString = value ?? string.Empty;
    }

    public override string Database => inner.Database;

    public override string DataSource => inner.DataSource;

    public override string ServerVersion => inner.ServerVersion;

    public override ConnectionState State => inner.State;

    public override void ChangeDatabase(string databaseName) => inner.ChangeDatabase(databaseName);

    public override void Close() => inner.Close();

    public override void Open() => inner.Open();

    public override Task OpenAsync(CancellationToken cancellationToken) => inner.OpenAsync(cancellationToken);

    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel)
    {
        Interlocked.Increment(ref _beginCount);
        return new CountingDbTransaction(inner.BeginTransaction(isolationLevel), this);
    }

    protected override async ValueTask<DbTransaction> BeginDbTransactionAsync(
        IsolationLevel isolationLevel,
        CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _beginCount);
        return new CountingDbTransaction(
            await inner.BeginTransactionAsync(isolationLevel, cancellationToken).ConfigureAwait(false),
            this);
    }

    protected override DbCommand CreateDbCommand()
        => new CountingDbCommand(inner.CreateCommand(), this, Record);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            inner.Dispose();
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        await inner.DisposeAsync().ConfigureAwait(false);
        await base.DisposeAsync().ConfigureAwait(false);
    }
}

internal sealed class CountingDbTransaction(DbTransaction inner, CountingDbConnection owner) : DbTransaction
{
    public DbTransaction Inner => inner;

    public override IsolationLevel IsolationLevel => inner.IsolationLevel;

    protected override DbConnection DbConnection => owner;

    public override void Commit()
    {
        inner.Commit();
        owner.OnCommit();
    }

    public override void Rollback()
    {
        inner.Rollback();
        owner.OnRollback();
    }

    public override async Task CommitAsync(CancellationToken cancellationToken = default)
    {
        await inner.CommitAsync(cancellationToken).ConfigureAwait(false);
        owner.OnCommit();
    }

    public override async Task RollbackAsync(CancellationToken cancellationToken = default)
    {
        await inner.RollbackAsync(cancellationToken).ConfigureAwait(false);
        owner.OnRollback();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            inner.Dispose();
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        await inner.DisposeAsync().ConfigureAwait(false);
        await base.DisposeAsync().ConfigureAwait(false);
    }
}

internal sealed class CountingDbCommand(
    DbCommand inner,
    DbConnection ownerConnection,
    Action<string> record) : DbCommand
{
    [AllowNull]
    public override string CommandText
    {
        get => inner.CommandText;
        set => inner.CommandText = value ?? string.Empty;
    }

    public override int CommandTimeout
    {
        get => inner.CommandTimeout;
        set => inner.CommandTimeout = value;
    }

    public override CommandType CommandType
    {
        get => inner.CommandType;
        set => inner.CommandType = value;
    }

    public override bool DesignTimeVisible
    {
        get => inner.DesignTimeVisible;
        set => inner.DesignTimeVisible = value;
    }

    public override UpdateRowSource UpdatedRowSource
    {
        get => inner.UpdatedRowSource;
        set => inner.UpdatedRowSource = value;
    }

    protected override DbConnection? DbConnection
    {
        get => ownerConnection;
        set
        {
            if (ReferenceEquals(value, ownerConnection))
                return;
            inner.Connection = value;
        }
    }

    protected override DbParameterCollection DbParameterCollection => inner.Parameters;

    private DbTransaction? _transaction;

    protected override DbTransaction? DbTransaction
    {
        get => _transaction;
        set
        {
            _transaction = value;
            inner.Transaction = value is CountingDbTransaction wrapped ? wrapped.Inner : value;
        }
    }

    public override void Cancel() => inner.Cancel();

    public override int ExecuteNonQuery()
    {
        record(inner.CommandText);
        return inner.ExecuteNonQuery();
    }

    public override object? ExecuteScalar()
    {
        record(inner.CommandText);
        return inner.ExecuteScalar();
    }

    public override void Prepare() => inner.Prepare();

    protected override DbParameter CreateDbParameter() => inner.CreateParameter();

    protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
    {
        record(inner.CommandText);
        return inner.ExecuteReader(behavior);
    }

    public override Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken)
    {
        record(inner.CommandText);
        return inner.ExecuteNonQueryAsync(cancellationToken);
    }

    public override Task<object?> ExecuteScalarAsync(CancellationToken cancellationToken)
    {
        record(inner.CommandText);
        return inner.ExecuteScalarAsync(cancellationToken);
    }

    protected override Task<DbDataReader> ExecuteDbDataReaderAsync(
        CommandBehavior behavior,
        CancellationToken cancellationToken)
    {
        record(inner.CommandText);
        return inner.ExecuteReaderAsync(behavior, cancellationToken);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            inner.Dispose();
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        await inner.DisposeAsync().ConfigureAwait(false);
        await base.DisposeAsync().ConfigureAwait(false);
    }
}
