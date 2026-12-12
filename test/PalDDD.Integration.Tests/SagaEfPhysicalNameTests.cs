using Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PalDDD.Transactions;

namespace PalDDD.Integration.Tests;

// ─────────────────────────────────────────────────────────────
// T1-17（2026-12-12 全量审计 P1）：EF 物理结构对齐（兼容开关）
// ─────────────────────────────────────────────────────────────
// docs/sql/000_schema.sql 的 saga_states 是 snake_case 物理契约（Dapper/PalORM 栈直接使用），
// 而 EF 默认约定表名是 DbSet 名（SagaStates + PascalCase 列）——两栈不在同一物理契约上。
// 修后：SagaStateDbContext 提供 UseSqlSchemaNames 开关（默认 false 保持既有表名，存量部署
// 零迁移），true 时 ToTable("saga_states") + 全列 snake_case 映射；EF 独有列
// step_started_at/executed_step_keys 已补入 docs/sql 的 DDL。

/// <summary>EF 物理名对齐开关（T1-17 锁定）。</summary>
public sealed class SagaEfPhysicalNameTests
{
    /// <summary>开关开启：SQLite 建出的表名与列名对齐 docs/sql 契约。</summary>
    [Test]
    public async Task UseSqlSchemaNames_MapsSnakeCaseTableAndColumns()
    {
        await using var conn = new SqliteConnection("DataSource=:memory:");
        await conn.OpenAsync();
        var options = new DbContextOptionsBuilder<SqlNamesProbeContext>()
            .UseSqlite(conn)
            .Options;
        await using var context = new SqlNamesProbeContext(options);
        await context.Database.EnsureCreatedAsync();

        var table = await conn.ExecuteScalarAsync<string?>(
            "SELECT name FROM sqlite_master WHERE type='table' AND name='saga_states'");
        await Assert.That(table).IsEqualTo("saga_states")
            .Because("开关开启时表名必须对齐 docs/sql（默认约定名为 SagaStates）");

        var columns = (await conn.QueryAsync<string>(
            "SELECT name FROM pragma_table_info('saga_states')")).ToHashSet(StringComparer.Ordinal);
        await Assert.That(columns.Contains("saga_id")).IsTrue();
        await Assert.That(columns.Contains("current_state")).IsTrue();
        await Assert.That(columns.Contains("leased_until")).IsTrue();
        await Assert.That(columns.Contains("next_check_at")).IsTrue();
        await Assert.That(columns.Contains("step_started_at")).IsTrue()
            .Because("EF 独有列必须与 docs/sql 的补列对齐");
        await Assert.That(columns.Contains("executed_step_keys")).IsTrue();
    }

    /// <summary>开关默认关闭：物理名保持既有约定（存量部署零迁移）。</summary>
    [Test]
    public async Task DefaultContext_KeepsConventionTableName()
    {
        await using var conn = new SqliteConnection("DataSource=:memory:");
        await conn.OpenAsync();
        var options = new DbContextOptionsBuilder<DefaultProbeContext>()
            .UseSqlite(conn)
            .Options;
        await using var context = new DefaultProbeContext(options);
        await context.Database.EnsureCreatedAsync();

        var convention = await conn.ExecuteScalarAsync<string?>(
            "SELECT name FROM sqlite_master WHERE type='table' AND name='SagaStates'");
        await Assert.That(convention).IsEqualTo("SagaStates")
            .Because("默认开关必须保持既有表名（Major 才切换）");
    }

    /// <summary>默认开关的探针上下文（约定表名）。</summary>
    private sealed class DefaultProbeContext(DbContextOptions options)
        : SagaStateDbContext<SagaCrossStackMatrixTests.MatrixSagaState>(options);

    /// <summary>开关开启的探针上下文。</summary>
    private sealed class SqlNamesProbeContext(DbContextOptions options)
        : SagaStateDbContext<SagaCrossStackMatrixTests.MatrixSagaState>(options)
    {
        protected override bool UseSqlSchemaNames => true;
    }
}
