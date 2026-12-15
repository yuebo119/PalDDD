using System.Linq.Expressions;

namespace PalDDD.Core.Tests;

// ─────────────────────────────────────────────────────────────
// 性能 B（2026-12-16 验收）：规约构树语义边界
//   · 混合树与 IsSatisfiedBy / 编译表达式一致；
//   · 空值、捕获值变化、相同参数名不同实例、短路右侧抛错；
//   · 常规 1–2 条件直接路径与组合结果一致。
// ─────────────────────────────────────────────────────────────

public sealed class SpecificationCombinationTests
{
    private sealed class Sample
    {
        public int Id { get; set; }
        public string? Name { get; set; }
        public decimal Amount { get; set; }
        public bool IsActive { get; set; }
        public int[]? Items { get; set; }
    }

    [Test]
    public async Task MixedTree_NullValuesAndNestedLambda_MatchIsSatisfiedBy()
    {
        var threshold = 50;
        var spec = Spec<Sample>.Where(e => e.Amount > 100)
            .And(Spec<Sample>.Where(e => e.IsActive))
            .Or(Spec<Sample>.Where(e => e.Name == null))
            .Or(Spec<Sample>.Where(e => e.Items != null && e.Items.Any(i => i > threshold)))
            .And(Spec<Sample>.Where(e => e.Name == null || e.Name.Length == 0 || e.Name[0] != 'X').Not());

        Sample[] samples =
        [
            new() { Id = 1, Name = "A", Amount = 200, IsActive = true, Items = [1, 2] },
            new() { Id = 2, Name = "X-1", Amount = 200, IsActive = true, Items = [100] },
            new() { Id = 3, Name = null, Amount = 10, IsActive = false, Items = null },
            new() { Id = 4, Name = "", Amount = 0, IsActive = false, Items = [60] },
            new() { Id = 5, Name = "B", Amount = 200, IsActive = false, Items = [1] },
        ];

        var compiled = spec.ToExpression().Compile();
        foreach (var sample in samples)
        {
            await Assert.That(compiled(sample)).IsEqualTo(spec.IsSatisfiedBy(sample))
                .Because($"id={sample.Id} 的构树结果必须与 IsSatisfiedBy 一致");
        }
        await Assert.That(spec.ToExpression().Parameters.Count).IsEqualTo(1);
    }

    [Test]
    public async Task CapturedValueChanges_EvaluatedFreshPerToExpression()
    {
        var minimum = 100m;
        var spec = Spec<Sample>.Where(e => e.Amount > minimum);
        var sample = new Sample { Amount = 150 };

        await Assert.That(spec.ToExpression().Compile()(sample)).IsTrue();
        minimum = 200m;
        await Assert.That(spec.ToExpression().Compile()(sample)).IsFalse()
            .Because("捕获值变化后重新构树必须读取新值（不得缓存旧表达式结果）");
    }

    [Test]
    public async Task SameParameterName_DifferentInstances_BothBoundCorrectly()
    {
        Expression<Func<Sample, bool>> first = x => x.Id > 0;
        Expression<Func<Sample, bool>> second = x => x.Amount < 100;
        var spec = Spec<Sample>.Where(first).And(Spec<Sample>.Where(second));
        var compiled = spec.ToExpression().Compile();

        var match = new Sample { Id = 1, Amount = 50 };
        var nonMatch = new Sample { Id = 1, Amount = 150 };

        await Assert.That(compiled(match)).IsTrue();
        await Assert.That(compiled(nonMatch)).IsFalse();
        await Assert.That(compiled(match)).IsEqualTo(spec.IsSatisfiedBy(match));
        await Assert.That(compiled(nonMatch)).IsEqualTo(spec.IsSatisfiedBy(nonMatch));
        await Assert.That(spec.ToExpression().Parameters.Count).IsEqualTo(1);
    }

    [Test]
    public async Task ShortCircuit_RightSideThrowing_NotEvaluatedWhenLeftDecides()
    {
        var andSpec = Spec<Sample>.Where(e => e.Id == 0)
            .And(Spec<Sample>.Where(e => e.Name!.Length > 0));
        var orSpec = Spec<Sample>.Where(e => e.Id == 1)
            .Or(Spec<Sample>.Where(e => e.Name!.Length > 0));

        var sample = new Sample { Id = 1, Name = null };
        var andCompiled = andSpec.ToExpression().Compile();
        var orCompiled = orSpec.ToExpression().Compile();

        await Assert.That(andCompiled(sample)).IsFalse();
        await Assert.That(andSpec.IsSatisfiedBy(sample)).IsFalse();
        await Assert.That(orCompiled(sample)).IsTrue();
        await Assert.That(orSpec.IsSatisfiedBy(sample)).IsTrue();

        var failingAnd = Spec<Sample>.Where(e => e.Id == 1)
            .And(Spec<Sample>.Where(e => e.Name!.Length > 0));
        await Assert.That(() => failingAnd.ToExpression().Compile()(sample))
            .Throws<NullReferenceException>()
            .Because("左条件为真时右侧抛错表达式应被求值并抛出");
    }

    [Test]
    public async Task DirectPath_SimpleTwoConditionAndOrNot_MatchesFullBuilder()
    {
        var andSpec = Spec<Sample>.Where(e => e.Id > 0)
            .And(Spec<Sample>.Where(e => e.IsActive));
        var orSpec = Spec<Sample>.Where(e => e.Id > 5)
            .Or(Spec<Sample>.Where(e => e.IsActive));
        var notSpec = Spec<Sample>.Where(e => e.IsActive).Not();

        Sample[] samples =
        [
            new() { Id = 1, IsActive = true },
            new() { Id = 3, IsActive = false },
            new() { Id = 9, IsActive = false },
        ];

        foreach (var sample in samples)
        {
            await Assert.That(andSpec.ToExpression().Compile()(sample)).IsEqualTo(andSpec.IsSatisfiedBy(sample));
            await Assert.That(orSpec.ToExpression().Compile()(sample)).IsEqualTo(orSpec.IsSatisfiedBy(sample));
            await Assert.That(notSpec.ToExpression().Compile()(sample)).IsEqualTo(notSpec.IsSatisfiedBy(sample));
        }
    }
}
