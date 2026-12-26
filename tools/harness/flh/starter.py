"""Keep the starter from undoing what the harness does to an agent.

A frame made from a generated card image runs ``fl-starter.service`` beside the agent
(version2.md section 3.9). Once a minute it looks whether systemd has given up on
``fl-agent.service`` or whether ``/usr/local/bin/fl-agent`` is gone. In both cases it fetches the
build the Fleet Manager serves and puts that in place. That is what brings a frame in a kitchen
back, and it is in the way in two places here:

* a locally built agent that crashes would be replaced by the served one before anybody has read
  why it crashed;
* an agent the harness stopped, whose stop systemd records as ``failed``, would be started again
  while somebody has an array in their hands.

So the harness stops the starter first in those two cases and starts it when they are over. It
never installs, enables or disables it: a stopped starter is back at the next boot by itself. A
frame that was set up by hand has no such unit, and there every function here does nothing.
"""

from __future__ import annotations

from . import ssh, ui
from .config import STARTER_UNIT

ABSENT = "absent"
_STOPPED = ("inactive", "failed")


def state(mule: ssh.Mule) -> str:
    """:data:`ABSENT` on a frame without a starter, otherwise systemd's ``ActiveState``."""
    # `systemctl show` exits 0 for a unit it has never heard of and says so in LoadState.
    shown = mule.run(f"systemctl show {STARTER_UNIT} -p LoadState -p ActiveState", timeout=30)
    fields = dict(ln.split("=", 1) for ln in shown.stdout.splitlines() if "=" in ln)
    if fields.get("LoadState") != "loaded":
        return ABSENT
    return fields.get("ActiveState", "unknown")


def hold(mule: ssh.Mule) -> str:
    """Stop the starter if this frame has one. Returns the state it is in afterwards."""
    before = state(mule)
    if before == ABSENT:
        ui.info(f"no {STARTER_UNIT} on this frame - nothing to hold")
        return before
    if before in _STOPPED:
        ui.ok(f"{STARTER_UNIT} already stopped")
        return before
    mule.run_privileged(f"systemctl stop {STARTER_UNIT}", timeout=60).check(
        f"systemctl stop {STARTER_UNIT}"
    )
    after = state(mule)
    ui.ok(f"{STARTER_UNIT} stopped, so it will not replace or start the agent")
    return after


def release(mule: ssh.Mule) -> str:
    """Start the starter if this frame has one and it is not running. Returns its state."""
    before = state(mule)
    if before == ABSENT or before not in _STOPPED:
        return before
    mule.run_privileged(f"systemctl start {STARTER_UNIT}", timeout=60).check(
        f"systemctl start {STARTER_UNIT}"
    )
    ui.ok(f"{STARTER_UNIT} started again")
    return state(mule)
