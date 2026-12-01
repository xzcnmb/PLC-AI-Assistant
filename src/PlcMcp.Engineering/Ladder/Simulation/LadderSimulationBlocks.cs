namespace PlcMcp.Engineering.Ladder.Simulation;

/// <summary>
/// Pure next-state functions for the IEC timer and counter blocks, matching the semantics documented on the IR types
/// (<see cref="TimerOn"/>, <see cref="TimerOff"/>, <see cref="TimerPulse"/>, <see cref="CounterUp"/>, <see cref="CounterDown"/>,
/// <see cref="CounterUpDown"/>). Keeping them free of state makes the block behaviour directly testable and keeps the
/// scan engine readable.
/// </summary>
internal static class LadderSimulationBlocks
{
    /// <summary>TON: Q follows IN after PT. ET counts up while IN is TRUE and saturates at PT; IN FALSE resets both.</summary>
    public static (bool Q, TimeSpan ET) StepTon(bool input, TimeSpan et, TimeSpan pt, int scanCycleMs)
    {
        if (!input) return (false, TimeSpan.Zero);
        var next = Advance(et, pt, scanCycleMs);
        return (next >= pt, next);
    }

    /// <summary>
    /// TOF: Q follows IN; a falling IN starts the off-delay, which keeps Q TRUE until ET reaches PT. An IN that was never
    /// TRUE cannot start an off-delay, so Q stays FALSE and ET at zero.
    /// </summary>
    public static (bool Q, TimeSpan ET) StepTof(bool input, bool previousInput, TimeSpan et, TimeSpan pt, int scanCycleMs)
    {
        if (input) return (true, TimeSpan.Zero);
        // The off-delay is armed by a falling edge and then keeps its own progress (ET > 0), so it survives the scans that
        // follow the edge and holds at PT once it expired.
        if (!previousInput && et <= TimeSpan.Zero) return (false, TimeSpan.Zero);
        var next = Advance(et, pt, scanCycleMs);
        return (next < pt, next);
    }

    /// <summary>TP: a FALSE→TRUE edge of IN starts one PT-long pulse; the pulse is not cut short by IN falling again.</summary>
    public static (bool Q, TimeSpan ET) StepTp(bool input, bool previousInput, bool q, TimeSpan et, TimeSpan pt, int scanCycleMs)
    {
        if (!q)
        {
            if (input && !previousInput) return (true, TimeSpan.Zero);
            return (false, TimeSpan.Zero);
        }
        var next = Advance(et, pt, scanCycleMs);
        return (next < pt, next);
    }

    /// <summary>CTU: R has priority (CV := 0); otherwise each FALSE→TRUE edge of IN increments CV. Q is CV ≥ PV.</summary>
    public static (long CV, bool Q) StepCtu(bool input, bool previousInput, bool reset, long cv, long pv)
    {
        if (reset) return (0, 0 >= pv);
        var next = input && !previousInput ? cv + 1 : cv;
        return (next, next >= pv);
    }

    /// <summary>CTD: LD has priority (CV := PV); otherwise each FALSE→TRUE edge of IN decrements CV, floored at 0. Q is CV ≤ 0.</summary>
    public static (long CV, bool Q) StepCtd(bool input, bool previousInput, bool load, long cv, long pv)
    {
        if (load) return (pv, pv <= 0);
        var next = input && !previousInput ? Math.Max(0, cv - 1) : cv;
        return (next, next <= 0);
    }

    /// <summary>CTUD: R &gt; LD &gt; CU/CD. QU is CV ≥ PV, QD is CV ≤ 0; CV never drops below 0.</summary>
    public static (long CV, bool QU, bool QD) StepCtud(
        bool countUp, bool previousCountUp, bool countDown, bool previousCountDown,
        bool reset, bool load, long cv, long pv)
    {
        long next;
        if (reset) next = 0;
        else if (load) next = pv;
        else
        {
            next = cv;
            if (countUp && !previousCountUp) next++;
            if (countDown && !previousCountDown) next = Math.Max(0, next - 1);
        }
        return (next, next >= pv, next <= 0);
    }

    /// <summary>Adds one scan cycle, saturating at the preset so ET can never drift past PT.</summary>
    private static TimeSpan Advance(TimeSpan et, TimeSpan pt, int scanCycleMs)
    {
        if (et >= pt) return pt;
        var next = et + TimeSpan.FromMilliseconds(scanCycleMs);
        return next >= pt ? pt : next;
    }
}
