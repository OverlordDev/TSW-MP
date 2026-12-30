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
        if (Gate == SwitchGate.Ready)
            SetGateStatus(GateStatus with { Gate = SwitchGate.Hold, Reason = SwitchGateReason.Wait, LeaseMs = 0 });
        Publish(new SwitchUpdated(state));
        return true;
    }

    /// <summary>Only the host evaluates world readiness. Observing movement does not authorize departure.</summary>
    public void SetGate(SwitchGate gate)
    {
        Require();
        if (!Enum.IsDefined(gate)) throw new ArgumentOutOfRangeException(nameof(gate));
        var reason = gate switch
        {
            SwitchGate.Ready => SwitchGateReason.Applied,
            SwitchGate.Hold => SwitchGateReason.Wait,
            _ => SwitchGateReason.Missing,
        };
        SetGateStatus(GateStatus with { Gate = gate, Reason = reason });
    }

    public void SetGateStatus(SwitchGateStatus status)
    {
        Require();
        ArgumentNullException.ThrowIfNull(status);
        if (!Enum.IsDefined(status.Gate) || !Enum.IsDefined(status.Reason))
            throw new ArgumentOutOfRangeException(nameof(status));
        if (status.ConfirmedPeers > status.RequiredPeers)
            throw new ArgumentException("Confirmed peers cannot exceed required peers.", nameof(status));
        bool gateChanged = Gate != status.Gate;
        bool statusChanged = GateStatus != status;
        if (!gateChanged && !statusChanged) return;
        Gate = status.Gate;
        GateStatus = status;
        if (gateChanged) Publish(new GateChanged(Gate));
        if (statusChanged) Publish(new GateStatusChanged(GateStatus));
    }

    public bool ObserveSignal(SignalKey key, string aspect, uint sequence, int ageTicks = 0,
        short routeIndex = -1, SignalOccupation occupation = SignalOccupation.Unknown, short axleCount = -1)
    {
        Require();
        int ttl = 3 * Room.TickRate;
        if (!_players.ContainsKey(key.Observer) || key.Id == Guid.Empty ||
            ageTicks < 0 || ageTicks >= ttl || !Validation.Text(aspect, 32, 32) ||
            !Validation.SignalMeta(routeIndex, occupation, axleCount) ||
            (_signals.TryGetValue(key, out var old) && !Validation.Newer(sequence, old.Sequence))) return false;
        var state = new SignalState(key, aspect, sequence, Tick + ttl - ageTicks, routeIndex, occupation, axleCount);
        _signals[key] = state;
        Publish(new SignalObserved(state));
        return true;
    }

    public bool NotifySignalViolation(TrainId trainId, SignalId signal, string signalName,
        double speedMps, double overshootM, string reason)
    {
        Require();
        if (!_trains.TryGetValue(trainId, out var train) || signal.Id == Guid.Empty ||
            !double.IsFinite(speedMps) || !double.IsFinite(overshootM))
            return false;
        Publish(new SignalViolationDetected(train, signal, signalName, speedMps, overshootM, reason));
        return true;
    }

    public bool SetEnvironment(WorldEnvironment environment)
    {
        Require();
        ArgumentNullException.ThrowIfNull(environment);
        if (!Validation.Environment(environment)) return false;
        if (Environment == environment) return true;
        Environment = environment;
        Publish(new EnvironmentChanged(environment));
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
