using PalDDD.Transactions;
using PalUlid = ByteAether.Ulid.Ulid;

var state = new ProbeState();
var orchestrator1 = new ProbeSaga();
var interrupted = await orchestrator1.ProcessEventAsync(state, new Kickoff(), CancellationToken.None);
if (interrupted.Status != SagaStatus.AwaitingHumanDecision)
    throw new InvalidOperationException($"Expected AwaitingHumanDecision, got {interrupted.Status}");
Console.WriteLine($"OK: interrupted status={interrupted.Status}, reason={interrupted.InterruptReason}, state={interrupted.CurrentState}");

// 模拟新进程：用全新编排器实例 + 已持久化的状态（同一状态对象，无旧编排器闭包）
var freshOrchestrator = new ProbeSaga();
var resumed = await freshOrchestrator.ProcessEventAsync(state, new Approve(true), CancellationToken.None);
if (resumed.Status != SagaStatus.Completed || resumed.CurrentState != "Approved")
    throw new InvalidOperationException($"Expected Completed/Approved, got {resumed.Status}/{resumed.CurrentState}");
Console.WriteLine($"OK: fresh orchestrator resumed status={resumed.Status}, state={resumed.CurrentState}");

// 另一路径：从存储重新物化的状态（类型化状态字段保留；无内存中断条目）
var state2 = new ProbeState();
var orchestrator3 = new ProbeSaga();
await orchestrator3.ProcessEventAsync(state2, new Kickoff(), CancellationToken.None);
var cloned = new ProbeState
{
    SagaId = state2.SagaId,
    CurrentState = state2.CurrentState,
    Status = state2.Status,
    InterruptReason = state2.InterruptReason,
};
var freshOrchestrator2 = new ProbeSaga();
var resumed2 = await freshOrchestrator2.ProcessEventAsync(cloned, new Approve(true), CancellationToken.None);
if (resumed2.Status != SagaStatus.Completed || resumed2.CurrentState != "Approved")
    throw new InvalidOperationException($"Expected Completed/Approved from reconstructed state, got {resumed2.Status}/{resumed2.CurrentState}");
Console.WriteLine($"OK: reconstructed state resumed status={resumed2.Status}, state={resumed2.CurrentState}");

public sealed class ProbeState : SagaState;
public sealed record Kickoff;
public sealed record Approve(bool Approved);

public sealed class ProbeSaga : Saga<ProbeState>
{
    public ProbeSaga()
    {
        When<Kickoff>("Initial", new InterruptStep("await-approval", "probe-threshold", typeof(Approve)));
        When<Approve>("Initial", new SagaStep("apply-decision", static (s, e, ct) =>
        {
            var d = (Approve)e;
            s.CurrentState = d.Approved ? "Approved" : "Rejected";
            s.Status = SagaStatus.Completed;
            return new ValueTask<SagaState>(s);
        }));
    }
}
