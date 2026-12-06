using neo_bpsys_wpf.Core.Abstractions.Services;

namespace neo_bpsys_wpf.Services.SmartBpModule;

/// <summary>将 SmartBP 模块实时识别到的对局阶段（phase）桥接到宿主进程。</summary>
public sealed class SmartBpLivePhaseService : ISmartBpLivePhaseProvider, ISmartBpLivePhaseSink
{
    private readonly Lock _sync = new();
    private string? _currentPhase;

    /// <inheritdoc />
    public string? CurrentPhase { get { lock (_sync) return _currentPhase; } }

    /// <inheritdoc />
    public event EventHandler<string?>? PhaseChanged;

    /// <inheritdoc />
    public void Update(string? phase)
    {
        string? old;
        lock (_sync)
        {
            old = _currentPhase;
            if (string.Equals(old, phase, StringComparison.Ordinal)) return;
            _currentPhase = phase;
        }
        PhaseChanged?.Invoke(this, phase);
    }
}
