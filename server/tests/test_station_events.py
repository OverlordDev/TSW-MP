"""Synthetic time series for a single rail reference point."""
import pytest

from tswmp.station_events import StopEvent, StopTracker


A = "Wuppertal/1"
B = "Wuppertal/2"


def dwell(tracker, start=0., platform=A, speed=0.):
    events = []
    for i in range(5):
        events.extend(tracker.update(start + i * .5, speed, platform))
    return events


@pytest.mark.parametrize("speed", [0., .02, -.02])
def test_dwell_then_no_second_arrival_while_at_platform(speed):
    t = StopTracker()
    assert dwell(t, speed=speed) == [StopEvent("arrival", A, 2.)]
    assert t.update(2.25, -1., A) == ()
    assert dwell(t, 2.5) == []


@pytest.mark.parametrize("speed", [36., -36., -.03, .03])
def test_pass_through_or_creeping_does_not_count_as_a_stop(speed):
    t = StopTracker()
    assert dwell(t, speed=speed) == []
    assert dwell(t, 2.5, platform=None) == []


def test_dwell_must_be_continuous_on_one_platform():
    t = StopTracker()
    assert t.update(0, 0, A) == ()
    assert t.update(.5, 0, A) == ()
    assert t.update(1., 0, B) == ()
    assert t.update(1.5, 0, B) == ()
    assert t.update(2., -.1, B) == ()
    assert dwell(t, 2.5, B) == [StopEvent("arrival", B, 4.5)]


def test_departure_requires_continuous_exit_and_allows_return():
    t = StopTracker()
    dwell(t)
    assert t.update(2.5, -.5, A) == ()
    assert t.update(3., -1., None) == ()
    assert t.update(3.25, -1., A) == ()
    assert t.update(3.5, -1., None) == ()
    assert t.update(3.75, -1., None) == ()
    assert t.update(4., -1., None) == (StopEvent("departure", A, 4.),)
    assert t.update(4.5, -1., None) == ()
    assert dwell(t, 5.) == [StopEvent("arrival", A, 7.)]


def test_observed_at_another_platform_after_gap():
    t = StopTracker()
    dwell(t)
    assert dwell(t, 90., B) == [
        StopEvent("departure", A, 90.5), StopEvent("arrival", B, 92.)]


def test_gaps_cannot_confirm_arrival_or_departure():
    t = StopTracker()
    assert t.update(0., 0., A) == ()
    assert dwell(t, 3.) == [StopEvent("arrival", A, 5.)]
    assert t.update(5.5, 1., None) == ()
    assert t.update(8., 1., None) == ()
    assert dwell(t, 8.5) == []


@pytest.mark.parametrize("speed, platform, valid", [
    (0., None, False), (float("nan"), None, True), (float("inf"), A, True), (0., "", True)])
def test_unknown_breaks_pending_confirmation_but_preserves_visit(speed, platform, valid):
    t = StopTracker()
    t.update(0., 0., A)
    assert t.update(.25, speed, platform, valid=valid) == ()
    assert dwell(t, .5) == [StopEvent("arrival", A, 2.5)]
    assert t.update(3., 1., None) == ()
    assert t.update(3.25, speed, platform, valid=valid) == ()
    assert t.update(3.5, 1., None) == ()
    assert t.update(4., 1., None) == (StopEvent("departure", A, 4.),)


def test_duplicate_stale_and_bad_timestamps_do_not_change_state():
    t = StopTracker()
    assert t.update(0., 0., A) == ()
    for when in (0., -1., float("inf"), float("nan")):
        assert t.update(when, 1., None) == ()
    for when in (.5, 1., 1.5):
        assert t.update(when, 0., A) == ()
    assert t.update(2., 0., A) == (StopEvent("arrival", A, 2.),)
