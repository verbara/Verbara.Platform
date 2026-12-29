namespace Verbara.Platform.Billing;

/// <summary>A dunning record as <see cref="IDunningStore.SetPausedAsync"/> left it, and whether it was paused before.</summary>
public sealed record DunningPauseChange(DunningRecord Record, bool WasPaused);
