"""Stop events from one train's reference point, independent of the UDP transport."""
from dataclasses import dataclass
from math import isfinite
from typing import Literal


@dataclass(frozen=True)
class StopEvent:
    kind: Literal["arrival", "departure"]
    platform_id: str
    confirmed_at_s: float


class StopTracker:
    """Create one per train instance. Feed fresh observations in monotonic seconds.

    None means the reference point is known to be outside all platforms. Use
    valid=False for a missing or ambiguous fix. A departure confirms that the
    point left its platform, not that the last car has cleared the track.
    """

    STOP_MPS = 0.02
    DWELL_S = 2.0
    EXIT_S = 0.5
    MAX_GAP_S = 0.65

    def __init__(self):
        self._last: float | None = None
        self._arrived: str | None = None
        self._candidate: str | None = None
        self._stopped_since: float | None = None
        self._outside_since: float | None = None

    def _break_continuity(self):
        # Missing data cannot prove either that a train stopped or that it left.
        self._candidate = self._stopped_since = self._outside_since = None

    def update(self, now_s: float, speed_mps: float, platform_id: str | None,
               *, valid: bool = True) -> tuple[StopEvent, ...]:
        if not isfinite(now_s) or (self._last is not None and now_s <= self._last):
            return ()
        if self._last is not None and now_s - self._last > self.MAX_GAP_S:
            self._break_continuity()
        self._last = now_s
        if not valid or not isfinite(speed_mps) or platform_id == "":
            self._break_continuity()
            return ()

        if platform_id == self._arrived:
            self._break_continuity()
            return ()

        # The first observation at a new platform can also start its dwell.
        if platform_id is None or abs(speed_mps) > self.STOP_MPS:
            self._candidate = self._stopped_since = None
        elif self._candidate != platform_id:
            self._candidate, self._stopped_since = platform_id, now_s

        if self._arrived is not None:
            if self._outside_since is None:
                self._outside_since = now_s
            if now_s - self._outside_since < self.EXIT_S:
                return ()
            old = self._arrived
            self._arrived = self._outside_since = None
            return (StopEvent("departure", old, now_s),)

        if self._stopped_since is not None and now_s - self._stopped_since >= self.DWELL_S:
            self._arrived = self._candidate
            self._break_continuity()
            return (StopEvent("arrival", self._arrived, now_s),)
        return ()
