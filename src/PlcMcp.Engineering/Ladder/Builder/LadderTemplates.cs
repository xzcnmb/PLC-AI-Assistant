namespace PlcMcp.Engineering.Ladder.Builder;

/// <summary>
/// Library of complete, vendor-neutral ladder programs built with <see cref="LadderProgramBuilder"/>. Each template is a
/// self-contained <see cref="LadderProgram"/> (stable ids, stable variable names, requirement-free) that satisfies the IR
/// invariants, so it can be used as-is for demos, tests, code generation and as the starting point for a project-specific
/// rung. Variable names are parameters; the caller owns the variable table and data types.
/// <list type="bullet">
/// <item><see cref="StartStopLatch"/> — 启保停: <c>Run := (Start AND NOT Stop) OR Run</c>.</item>
/// <item><see cref="TimerDelayOn"/> — 定时延时输出: a TON feeds a delayed output rung.</item>
/// <item><see cref="CounterBatch"/> — 计数到批处理脉冲: a CTU with a reset, a batch-done output and a one-scan counter reset.</item>
/// </list>
/// </summary>
public static class LadderTemplates
{
    public const string StartStopLatchProgramId = "TPL_START_STOP_LATCH";
    public const string TimerDelayOnProgramId = "TPL_TIMER_DELAY_ON";
    public const string CounterBatchProgramId = "TPL_COUNTER_BATCH";

    /// <summary>Every template program, in a stable order (start/stop, timer, counter).</summary>
    public static IReadOnlyList<LadderProgram> All() => [StartStopLatch(), TimerDelayOn(), CounterBatch()];

    /// <summary>
    /// 启保停 (start/stop latch with seal-in):
    /// <code>
    /// network N1:
    ///   |--[ Start ]--+--[/ Stop ]--( Run )--|
    ///   |--[ Run ]----+
    /// </code>
    /// <c>Run</c> is energised by Start (with Stop not pressed) and keeps itself alive through its own contact.
    /// </summary>
    public static LadderProgram StartStopLatch(
        string programId = StartStopLatchProgramId,
        string startVariable = "Start",
        string stopVariable = "Stop",
        string runVariable = "Run",
        string? title = "Start/stop latch (seal-in)")
        => LadderProgramBuilder
            .Create(programId, title)
            .AddNetwork("N1", "Start/stop latch", "Seal-in: Run stays energised until the Stop contact opens.")
            .WithLeftRail()
            .BeginBranch()
            .AddContact("S1", startVariable, ContactForm.NormallyOpen, "Start push button")
            .EndBranch()
            .BeginBranch()
            .AddContact("S3", runVariable, ContactForm.NormallyOpen, "Run seal-in contact")
            .EndBranch()
            .AddContact("S2", stopVariable, ContactForm.NormallyClosed, "Stop push button (opens both branches)")
            .AddCoil("K1", runVariable, CoilForm.Output, "Run output")
            .Build();

    /// <summary>
    /// 定时延时输出 (delay-on timer):
    /// <code>
    /// network N1:  |--[ Enable ]--[ TON Ton1 T#3s ]--|
    /// network N2:  |--[ Ton1.Q ]--( DelayedOut )-----|
    /// </code>
    /// The timer is a rung terminal; its result is read in the next rung as the composite variable <c>{instance}.Q</c>.
    /// </summary>
    public static LadderProgram TimerDelayOn(
        string programId = TimerDelayOnProgramId,
        string enableVariable = "Enable",
        string timerInstance = "Ton1",
        string preset = "T#3s",
        string outputVariable = "DelayedOut",
        string? title = "Delay-on timer output")
        => LadderProgramBuilder
            .Create(programId, title)
            .AddNetwork("N1", "Delay-on timer", "The timer runs while Enable is TRUE.")
            .WithLeftRail()
            .AddContact("S1", enableVariable, ContactForm.NormallyOpen, "Enable condition")
            .AddTimer("T1", timerInstance, preset, TimerForm.On, "Delay-on timer")
            .AddNetwork("N2", "Delayed output", $"Output follows {timerInstance}.Q.")
            .WithLeftRail()
            .AddContact("S2", $"{timerInstance}.Q", ContactForm.NormallyOpen, "Timer done bit")
            .AddCoil("K1", outputVariable, CoilForm.Output, "Delayed output")
            .Build();

    /// <summary>
    /// 计数到批处理脉冲 (count-to-batch pulse):
    /// <code>
    /// network N1:  |--[P PartSensor]--[ CTU Cnt1 PV=10 R=ResetBatch ]--|
    /// network N2:  |--[ Cnt1.Q ]--( BatchDone )--|
    ///              |--[ Cnt1.Q ]--( ResetBatch )|   (fan-out; clears the counter on the next scan)
    /// </code>
    /// The batch output is TRUE only while the counter sits at its preset: the same scan sets <c>BatchDone</c> and
    /// <c>ResetBatch</c>, so the counter is cleared on the following scan (a one-scan pulse).
    /// </summary>
    public static LadderProgram CounterBatch(
        string programId = CounterBatchProgramId,
        string countVariable = "PartSensor",
        string counterInstance = "Cnt1",
        string preset = "10",
        string resetVariable = "ResetBatch",
        string doneVariable = "BatchDone",
        string? title = "Count-to-batch pulse")
        => LadderProgramBuilder
            .Create(programId, title)
            .AddNetwork("N1", "Batch counter", "Counts FALSE->TRUE edges of the part sensor.")
            .WithLeftRail()
            .AddRisingEdgeContact("S1", countVariable, "Part sensor pulse")
            .AddCounter("C1", counterInstance, preset, CounterForm.Up, reset: resetVariable, comment: "Batch counter")
            .AddNetwork("N2", "Batch complete", "BatchDone pulses for one scan and the counter is reset.")
            .WithLeftRail()
            .AddContact("S2", $"{counterInstance}.Q", ContactForm.NormallyOpen, "Counter done bit")
            .AddCoil("K1", doneVariable, CoilForm.Output, "Batch complete output")
            .At("S2")
            .AddCoil("K2", resetVariable, CoilForm.Output, "Reset the batch counter")
            .Build();
}
