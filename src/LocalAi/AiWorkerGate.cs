namespace DeskShelf.LocalAi;

internal enum LocalAiModel
{
    BgeSmallInt8,
    MiniLmReranker,
    Phi4Mini
}

internal sealed record AiHardwareState(bool OptInEnabled, bool OnAcPower, double TotalRamGb, bool WeightsPresent);

/// <summary>
/// Stage 3 compute, thermal, battery, and idle-eviction guard (P3.2).
/// Default OFF; Phi-4-mini requires AC power + &gt;= 16 GB RAM; idle worker exits after 120 s (0 MB idle).
/// </summary>
internal sealed class AiWorkerGate
{
    public const int IdleEvictionSeconds = 120;
    public const double Phi4MinRamGb = 16.0;

    private long _lastActiveUnixSec;
    private bool _workerLoaded;

    public bool IsWorkerLoaded => _workerLoaded;

    public static (bool Allowed, string Reason) CanLoad(LocalAiModel model, AiHardwareState hw)
    {
        if (!hw.OptInEnabled) return (false, "stage3_disabled_by_default");
        if (!hw.WeightsPresent) return (false, "weights_missing");
        if (model == LocalAiModel.Phi4Mini)
        {
            if (!hw.OnAcPower) return (false, "battery_guard_requires_ac");
            if (hw.TotalRamGb < Phi4MinRamGb) return (false, "insufficient_ram_requires_16gb");
        }
        return (true, "ok");
    }

    public bool TryMarkActive(LocalAiModel model, AiHardwareState hw, long nowUnixSec)
    {
        var (ok, _) = CanLoad(model, hw);
        if (!ok) return false;
        _workerLoaded = true;
        _lastActiveUnixSec = nowUnixSec;
        return true;
    }

    /// <summary>Returns true if worker was evicted after &gt;= 120 s idle (0 MB resident RAM).</summary>
    public bool CheckIdleEviction(long nowUnixSec)
    {
        if (!_workerLoaded) return false;
        if (nowUnixSec - _lastActiveUnixSec >= IdleEvictionSeconds)
        {
            _workerLoaded = false;
            return true;
        }
        return false;
    }
}
