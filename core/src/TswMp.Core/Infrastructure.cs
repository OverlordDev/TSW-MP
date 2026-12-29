using TswMp.Api;

namespace TswMp.Core;

public sealed partial class ServerRoom
{
    public bool ObserveSwitch(SwitchState state)
    {
        Require();
        if (state.Id == Guid.Empty || state.Position > 3 ||
            (_switches.TryGetValue(state.Id, out var previous) &&
                !Validation.Newer(state.Revision, previous.Revision))) return false;
        _switches[state.Id] = state;
        if (Gate == SwitchGate.Ready) SetGate(SwitchGate.Hold);
        Publish(new SwitchUpdated(state));
        return true;
    }

    /// <summary>Only the host evaluates world readiness. Observing movement does not authorize departure.</summary>
    public void SetGate(SwitchGate gate)
    {
        Require();
        if (!Enum.IsDefined(gate)) throw new ArgumentOutOfRangeException(nameof(gate));
        if (Gate == gate) return;
        Gate = gate;
        Publish(new GateChanged(gate));
    }

    public bool ObserveSignal(SignalKey key, string aspect, uint sequence, int ageTicks = 0)
    {
        Require();
        int ttl = 3 * Room.TickRate;
        if (!_players.ContainsKey(key.Observer) || key.Id == Guid.Empty ||
            ageTicks < 0 || ageTicks >= ttl || !Validation.Text(aspect, 32, 32) ||
            (_signals.TryGetValue(key, out var old) && !Validation.Newer(sequence, old.Sequence))) return false;
        var state = new SignalState(key, aspect, sequence, Tick + ttl - ageTicks);
        _signals[key] = state;
        Publish(new SignalObserved(state));
        return true;
    }

    private void ExpireSignals(PlayerId? leaving = null)
    {
        if (_signals.Count == 0) return;
        foreach (var (key, signal) in _signals)
        {
            if (key.Observer != leaving && signal.ExpiresAtTick > Tick) continue;
            _signals.Remove(key);
            Publish(new SignalExpired(key));
        }
    }
}
