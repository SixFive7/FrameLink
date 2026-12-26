// The browser half of version2.md §2.7's browser stage.
//
// Three jobs, in order of how badly they are needed:
//
//   1. Say the page rendered. The agent starts the GUI and then requires a check-in over this
//      channel within a short deadline; without one it tears the graphical session down and goes
//      back to narrating on the console, because a blank or broken desktop is never acceptable.
//      The check-in is sent after the first animation frame following `load`, so it means "this
//      document painted", not merely "a script ran".
//
//   2. Keep saying it. §2.10's kiosk liveness watches this channel for 90 s of silence, because an
//      OOM-killed renderer leaves an "Aw, Snap!" tab while systemd still reports the unit active —
//      `Restart=` never fires, and the dropped channel is the only honest signal. The heartbeat
//      rides `requestAnimationFrame`, so it stops when the document stops, which is the property
//      that makes the signal worth anything.
//
//   3. Render the agent's screen. When the agent says the product must not run, this puts the
//      repair narration on top of everything — what was detected, why it matters, what is being
//      done, the attempt number, and the countdown with its "Reboot now" button.
//
//   4. Say how old this document is, and reload it when the agent says it is out of date. version2.md
//      §2.1 puts the app inside the agent binary and §2.8 replaces that binary hourly, so a browser
//      that has been up since before the last update is showing a page nobody serves any more —
//      measured on 2026-08-16, where a new stage was served correctly and never reached the screen.
//      The socket cannot tell the agent that: a reconnect and a load look identical from its end,
//      which is exactly why the frame's journal recorded "The page checked in after 0 s" about a
//      document an hour and a half old. `performance.now()` counts from *this document's*
//      navigation, so reporting it is the one thing that separates the two.
//
// No imports on purpose. This file must keep working when the rest of the app does not, and a
// broken vendor bundle must not be able to take the liveness signal with it. The reload lands here
// for the same reason and it is the sharper case: the whole point of a stale page is that the app
// on it may be the part that is out of date, so the reload must not be routed through anything the
// app owns.

const HEARTBEAT_MS = 15000;
const RECONNECT_MIN_MS = 500;
const RECONNECT_MAX_MS = 5000;

// The agent's console palette, in the medium this surface has. The accent is *composed by the
// agent* and arrives named (`stage.accent`), because the two stages must not each work out what
// colour a frame is: the console painted a repairing frame green under a headline saying it was
// fixing something for exactly as long as it derived its accent from the ladder alone. This page
// derives nothing — it looks the name up, and an unfamiliar one falls through to the ordinary
// headline colour rather than to a guess.
const ACCENTS = {
  green: '#4fd6a0',
  amber: '#f0a52a',
  blue: '#4aa3e8',
  red: '#e58f8f',
  grey: '#9a9a9a',
};

let socket = null;
let backoff = RECONNECT_MIN_MS;
let configuration = null;
let lastBeat = 0;
let painted = false;
let inCall = false;
let reloadWanted = false;
let covered = false;

// Both new fields are stamped here rather than at each call site, because the agent reads them as
// *levels* and a message that omitted them would read as "not in a call, document age unknown" —
// which a button press on the repair screen must not be able to say.
//
//   documentAgeMs — how long ago *this document* started loading. Monotonic, and unaffected by the
//     clock step a Pi with no RTC takes seconds after every boot: a wall-clock instant sent from
//     here would be compared against an agent whose clock had moved underneath it.
//   inCall — a level and not an edge, so a lost message costs one heartbeat of accuracy instead of
//     leaving the agent permanently wrong about whether somebody is talking through this frame.
function send(message) {
  try {
    if (socket && socket.readyState === WebSocket.OPEN) {
      socket.send(JSON.stringify({
        ...message,
        documentAgeMs: Math.round(performance.now()),
        inCall,
      }));
    }
  } catch (_) { /* the channel is gone; the agent's silence timer is what notices */ }
}

function report(kind) {
  send({
    kind,
    identity: configuration ? configuration.identity : null,
    room: configuration ? configuration.room : null,
    livekitUrl: configuration ? configuration.livekitUrl : null,
    immichKioskUrl: configuration ? configuration.immichKioskUrl : null,
    hasToken: !!(configuration && configuration.token),
  });
}

// The heartbeat rides the frame loop rather than a timer. `setInterval` keeps firing in a
// document whose renderer is wedged but not dead; `requestAnimationFrame` does not, which is
// exactly the distinction the 90 s rule is trying to draw.
function beat(now) {
  if (!painted) {
    painted = true;
    report('hello');
    lastBeat = now;
  } else if (now - lastBeat >= HEARTBEAT_MS) {
    report('alive');
    lastBeat = now;
  }

  requestAnimationFrame(beat);
}

function connect() {
  const url = `${location.protocol === 'https:' ? 'wss' : 'ws'}://${location.host}/local`;
  socket = new WebSocket(url);

  socket.onopen = () => {
    backoff = RECONNECT_MIN_MS;
    if (painted) report('hello');
  };

  socket.onmessage = (event) => {
    let stage;
    try { stage = JSON.parse(event.data); } catch (_) { return; }

    // The one command this file acts on itself. A stale document is a document, so the narrowest
    // repair is to fetch it again — no unit restart, no compositor teardown, no black frame. It is
    // handled here rather than dispatched because a page whose app half failed to load is still a
    // page that has to be replaceable, and that page never listens for `framelink-command`.
    if (stage.command === 'reload') {
      reload();
      return;
    }

    // A frame carrying a command is the call button, not narration: version2.md's catalog retires
    // the GPIO daemon's WebSocket server on 127.0.0.1:8889 ("with both inside one binary there is
    // no port"), so a press arrives here and is re-broadcast for the app to act on. The frame is
    // still a complete, current stage frame, so rendering it as well would be correct — it is
    // skipped only because a command never changes what is on screen by itself.
    if (stage.command) {
      window.dispatchEvent(new CustomEvent('framelink-command', { detail: stage.command }));
      return;
    }

    render(stage);
  };

  socket.onclose = () => {
    socket = null;
    setTimeout(connect, backoff);
    backoff = Math.min(backoff * 2, RECONNECT_MAX_MS);
  };

  socket.onerror = () => { try { if (socket) socket.close(); } catch (_) {} };
}

function overlay() {
  let element = document.getElementById('framelink-stage');
  if (element) return element;

  element = document.createElement('div');
  element.id = 'framelink-stage';
  element.style.cssText = [
    'position:fixed', 'inset:0', 'z-index:5000', 'display:none',
    'flex-direction:column', 'align-items:center', 'justify-content:center', 'gap:14px',
    'background:#0a0a0a', 'color:#e8e8e8', 'font-family:system-ui,sans-serif',
    'padding:6vh 8vw', 'box-sizing:border-box', 'text-align:center',
  ].join(';');
  document.body.appendChild(element);
  return element;
}

// One shape for every button on the repair screen, because they all obey the same two rules: the
// press is sent once and the label then says what is happening, and v1's touch shield must not
// block them (§2.7 item 4's exemption, which the stopped screen's two buttons need just as much).
function action(label, kind, pressed) {
  const button = document.createElement('button');
  button.textContent = label;
  button.style.cssText = [
    'padding:16px 34px', 'font-size:20px', 'border-radius:10px',
    'border:1px solid #3a3a3a', 'background:#1b1b1b', 'color:#e8e8e8', 'cursor:pointer',
    'touch-action:manipulation', 'pointer-events:auto',
  ].join(';');
  button.addEventListener('click', () => {
    button.disabled = true;
    button.textContent = pressed;
    send({ kind });
  });
  return button;
}

function line(text, style) {
  const node = document.createElement('div');
  node.textContent = text;
  node.style.cssText = style;
  return node;
}

// The headline with the agent's accent beside it, the way the console stage puts its glyph beside
// the same sentence. A dot and not a spinner: nothing on this screen may suggest motion that is
// not happening, and the console's own glyph goes still for the same reason.
function headline(text, accent) {
  // Typed rather than truthiness-checked, so a name that happens to exist on Object.prototype
  // resolves to no accent instead of to a function.
  const colour = typeof ACCENTS[accent] === 'string' ? ACCENTS[accent] : null;
  const row = document.createElement('div');
  row.style.cssText = 'display:flex;align-items:center;justify-content:center;gap:14px;max-width:40em';

  if (colour) {
    const dot = document.createElement('span');
    dot.style.cssText = `flex:none;width:16px;height:16px;border-radius:50%;background:${colour}`;
    row.appendChild(dot);
  }

  row.appendChild(line(text, 'font-size:30px;font-weight:650;letter-spacing:.01em'));
  return row;
}

// A progress bar for a firmware write, determinate when the agent sent a fraction and travelling
// when it did not. The travelling form is CSS rather than a script loop on purpose: this page runs
// on a frame for months at a time, and a requestAnimationFrame loop that outlived the screen it was
// drawn for is exactly the kind of leak the v1 post-mortem was about.
function progressBar(fraction, accent) {
  const colour = typeof ACCENTS[accent] === 'string' ? ACCENTS[accent] : ACCENTS.blue;

  const track = document.createElement('div');
  track.style.cssText = [
    'width:min(44em,70vw)', 'height:14px', 'border-radius:7px', 'background:#242424',
    'overflow:hidden', 'margin:6px 0 4px',
  ].join(';');

  const fill = document.createElement('div');
  const known = typeof fraction === 'number' && isFinite(fraction);
  const percent = known ? Math.max(0, Math.min(1, fraction)) * 100 : 30;

  fill.style.cssText = [
    `width:${percent}%`, 'height:100%', `background:${colour}`, 'border-radius:7px',
    known ? 'transition:width .4s linear' : 'animation:framelink-flash-travel 1.6s ease-in-out infinite',
  ].join(';');

  if (!known && !document.getElementById('framelink-flash-keyframes')) {
    const style = document.createElement('style');
    style.id = 'framelink-flash-keyframes';
    style.textContent =
      '@keyframes framelink-flash-travel{0%{margin-left:0}50%{margin-left:70%}100%{margin-left:0}}';
    document.head.appendChild(style);
  }

  track.appendChild(fill);
  return track;
}

// The microphone-update screens — version2.md decision 91. Rendered *before* productRuns is
// consulted, and that is the whole reason this block is separate.
//
// Every other narration on this surface answers "what is wrong with this frame", so a converged
// frame hides all of it and shows photographs. These screens are the opposite case: the frame is
// perfectly well, and somebody in the room has to be asked not to take the power away for the next
// two minutes, because mains loss during a firmware write is the one hazard no software interlock
// on the frame can reach. A screen that only appeared on a broken frame would never appear at all.
//
// Not one word here is composed. The headline, the facts, every line and the buttons' labels arrive
// already written from the agent's ArrayFlashVoice — the same record the console stage paints on
// /dev/tty8 — so the two surfaces cannot come to say different things about the same write. What a
// press means is whatever the agent currently has on the panel, and the press names the screen it
// was made on, so the agent can drop one that was meant for a screen that has gone.
//
// Three things here keep a press honest, because one of these buttons starts something nothing can
// undo:
//
//   - a screen that has not changed is not drawn again. The agent sends a stage frame for every
//     change on the frame, and replacing a button while a finger is on it loses the press;
//   - the buttons of a new screen do nothing for the first second. A finger that was already on its
//     way to a button of the previous screen lands on nothing instead of on "Yes";
//   - one press disables both buttons, so "Yes" and "Shut down" cannot both be sent. They come back
//     after a while if the screen is still there, because then the press did not arrive.
const FLASH_SETTLE_MS = 1000;
const FLASH_AGAIN_MS = 10000;

let flashShown = null;
let flashScreen = null;

function renderFlash(element, stage) {
  const showing = JSON.stringify([
    stage.flashPhase, stage.flashHeadline, stage.flashRefused, stage.flashFacts, stage.flashLines,
    stage.flashAffordance, stage.flashShutdown, stage.flashProgress, stage.flashStage, stage.accent,
  ]);

  if (showing === flashShown) return;

  const arrived = stage.flashPhase !== flashScreen;
  flashShown = showing;
  flashScreen = stage.flashPhase;

  element.replaceChildren();
  element.style.display = 'flex';

  element.appendChild(headline(stage.flashHeadline, stage.accent));

  // Why the press that was just made did nothing, before everything that was already there.
  if (stage.flashRefused) {
    element.appendChild(line(stage.flashRefused, 'font-size:19px;font-weight:600;color:#e8e8e8;max-width:44em;line-height:1.5'));
  }

  // The bar, when the agent sent one. Its fraction is a number the agent computed against the
  // pinned image's own byte count and this file does not derive one of its own — a page that
  // guessed at progress would be the second opinion decision 83 exists to prevent, and the number
  // it would have to guess from is one only the frame can see.
  //
  // A null fraction is not "no progress": it is one of the five stages of a write with nothing
  // measurable in it — the unit committing the image to its own flash, resetting, coming back on
  // the USB bus. Those get a travelling highlight rather than an empty bar, because an empty bar
  // says the write went backwards and a full one says it finished.
  if (stage.flashStage) {
    element.appendChild(progressBar(stage.flashProgress, stage.accent));
  }

  if (stage.flashFacts && stage.flashFacts.length > 0) {
    element.appendChild(facts(stage.flashFacts));
  }

  for (const text of stage.flashLines || []) {
    element.appendChild(line(text, 'font-size:19px;color:#e8e8e8;max-width:44em;line-height:1.5'));
  }

  // No button from the yes until the write is over. Those are the moments in this product when there
  // is nothing a person may usefully do, and an affordance there would be inviting exactly the
  // interruption the screen is asking them to avoid.
  if (!stage.flashAffordance) return;

  const row = document.createElement('div');
  row.style.cssText = 'display:flex;gap:28px;align-items:center;justify-content:center;margin-top:22px;flex-wrap:wrap';

  row.appendChild(flashButton(stage.flashAffordance, { kind: 'array-flash', screen: stage.flashPhase }));

  // The question's other answer. The same message as "Shut down" on the stopped screen, because it
  // is the same thing: the frame goes off and stays off until somebody comes to it.
  if (stage.flashShutdown) {
    row.appendChild(flashButton(stage.flashShutdown, { kind: 'shutdown' }));
  }

  const enable = (on) => row.querySelectorAll('button').forEach((button) => {
    button.disabled = !on;
    button.style.opacity = on ? '1' : '.45';
  });

  row.addEventListener('click', (event) => {
    if (!event.target.closest('button')) return;
    enable(false);
    setTimeout(() => enable(true), FLASH_AGAIN_MS);
  });

  if (arrived) {
    enable(false);
    setTimeout(() => enable(true), FLASH_SETTLE_MS);
  }

  element.appendChild(row);
}

// One of the two answers. Both are the same size and the same colour: the screen has said what each
// of them does, and it is not for this page to push somebody towards one.
function flashButton(label, message) {
  const button = document.createElement('button');
  button.textContent = label;
  button.style.cssText = [
    'min-width:9em', 'padding:20px 44px', 'font-size:23px', 'border-radius:12px',
    'border:1px solid #3a3a3a', 'background:#1b1b1b', 'color:#e8e8e8', 'cursor:pointer',
    // The same exemption §2.7 item 4 gives "Reboot now": v1's touch shield must not block this.
    'touch-action:manipulation', 'pointer-events:auto',
  ].join(';');
  button.addEventListener('click', () => send(message));
  return button;
}

// What was found and what would be written, as the agent labelled it.
function facts(list) {
  const table = document.createElement('div');
  table.style.cssText = [
    'display:grid', 'grid-template-columns:auto 1fr', 'gap:6px 22px', 'text-align:left',
    'max-width:44em', 'margin:6px 0 8px', 'padding:14px 22px', 'border:1px solid #2a2a2a',
    'border-radius:10px', 'background:#141414', 'font-size:18px', 'line-height:1.4',
  ].join(';');

  for (const fact of list) {
    table.appendChild(line(fact.label, 'color:#9a9a9a;white-space:nowrap'));
    table.appendChild(line(fact.value, 'color:#e8e8e8;overflow-wrap:anywhere'));
  }

  return table;
}

function render(stage) {
  const element = overlay();

  // A supervised restart leaves the device InSync and must never blank the frame, so the
  // annotation is a small persistent strip and not a takeover — §2.10's "an annotation, not a
  // rung", rendered only once the fault rate says somebody has to look at this frame.
  banner(stage.supervisionOverlay);

  // The question about the microphone is the one screen that makes way for a call, so that one does
  // not keep the app from answering.
  cover(!stage.productRuns && stage.flashPhase !== 'asking');

  if (stage.flashHeadline) {
    renderFlash(element, stage);
    return;
  }

  flashShown = null;
  flashScreen = null;

  if (stage.productRuns) {
    element.style.display = 'none';
    return;
  }

  element.replaceChildren();
  element.style.display = 'flex';

  if (stage.headline) element.appendChild(headline(stage.headline, stage.accent));
  if (stage.detail) element.appendChild(line(stage.detail, 'font-size:18px;color:#9a9a9a;max-width:40em'));
  // What it waits for before it can restart. On its own line and near the top, because it is what
  // somebody standing here has to know, also under the screen of a frame that has stopped.
  if (stage.restartWaits) element.appendChild(line(stage.restartWaits, 'font-size:20px;color:#7fb2e5;max-width:40em;line-height:1.4'));
  if (stage.detected) element.appendChild(line(stage.detected, 'font-size:20px;color:#e8e8e8;max-width:40em;margin-top:10px'));
  if (stage.whyItMatters) element.appendChild(line(stage.whyItMatters, 'font-size:17px;color:#9a9a9a;max-width:40em'));
  if (stage.actionGloss) element.appendChild(line(stage.actionGloss, 'font-size:17px;color:#7fb2e5;max-width:40em'));
  if (stage.action) {
    element.appendChild(line(stage.action, 'font-size:13px;color:#6a6a6a;font-family:ui-monospace,monospace;max-width:60em;word-break:break-all'));
  }

  // version2.md §2.7 item 5. One item at a time with its attempt count, worded by the agent
  // (ReconcileVoice) rather than assembled here, so the console and this page cannot disagree.
  // The agent sends it only while something is actually being attempted — a frame that has given
  // up sends none, which is what stops this screen animating work that is not happening.
  if (stage.progressLine) {
    element.appendChild(line(stage.progressLine, 'font-size:15px;color:#9a9a9a'));
  } else if (!stage.canRetry && stage.attemptBudget > 0 && stage.attempt > 0) {
    element.appendChild(line(`Attempt ${stage.attempt} of ${stage.attemptBudget}`, 'font-size:15px;color:#9a9a9a'));
  }

  // §2.7 items 7, 8 and 9 — the stopped frame. Everything here is static: no counter, no bar, no
  // countdown, because nothing is happening and a screen that suggests otherwise is what made a
  // frame look like it was rebooting for ever. It sits here until somebody acts, locally or from
  // the Fleet Manager; nothing on it expires.
  //
  // The plain half first, worded by the agent for somebody with no computer experience. The
  // technical block is at the bottom, after the buttons, because nobody in the room reads it — it
  // is there to be photographed.
  for (const said of stage.supportPlain || []) {
    element.appendChild(line(said, 'font-size:18px;color:#e8e8e8;max-width:44em;margin-top:8px'));
  }

  if (stage.stoppedLine) element.appendChild(line(stage.stoppedLine, 'font-size:18px;color:#e58f8f;max-width:50em;margin-top:10px'));
  if (stage.escalationLine) element.appendChild(line(stage.escalationLine, 'font-size:16px;color:#9a9a9a;max-width:40em'));
  if (stage.contactLine) element.appendChild(line(stage.contactLine, 'font-size:19px;color:#e8e8e8;max-width:40em;margin-top:6px'));

  // §2.5 rung 5, in the operator's own shape: two buttons and no timer. "Shutdown -> stops
  // everything. Or reboot -> forces a new retry." Both are pressable by whoever is standing at the
  // frame rather than only from the Fleet Manager, both go over the channel that is already open,
  // and both appear only once something has actually given up — a button that changes nothing
  // teaches the person that buttons change nothing.
  if (stage.canRetry || stage.canShutdown) {
    const row = document.createElement('div');
    row.style.cssText = 'display:flex;gap:14px;align-items:center;justify-content:center;margin-top:18px;flex-wrap:wrap';

    if (stage.canRetry) {
      row.appendChild(action(stage.restartLabel || 'Restart and try again', 'restart', 'Restarting…'));
    }

    if (stage.canShutdown) {
      row.appendChild(action(stage.shutdownLabel || 'Shut down', 'shutdown', 'Shutting down…'));
    }

    element.appendChild(row);
  }

  if (stage.supportTechnical && stage.supportTechnical.length > 0) {
    if (stage.technicalHeading) {
      element.appendChild(line(stage.technicalHeading, 'font-size:14px;color:#7a7a7a;margin-top:22px'));
    }

    const block = document.createElement('div');
    block.style.cssText = [
      'margin-top:6px', 'padding:12px 16px', 'border:1px solid #2a2a2a', 'border-radius:8px',
      'background:#141414', 'color:#9a9a9a', 'font-family:ui-monospace,monospace', 'font-size:13px',
      'line-height:1.5', 'text-align:left', 'max-width:60em', 'white-space:pre-wrap',
      'word-break:break-word',
    ].join(';');
    block.textContent = stage.supportTechnical.join('\n');
    element.appendChild(block);
  }

  if (typeof stage.countdownSeconds === 'number') {
    element.appendChild(line(
      `Restarting in ${stage.countdownSeconds} s`,
      'font-size:17px;color:#9a9a9a;margin-top:8px',
    ));

    const button = document.createElement('button');
    button.textContent = 'Reboot now';
    button.style.cssText = [
      'margin-top:6px', 'padding:14px 30px', 'font-size:19px', 'border-radius:10px',
      'border:1px solid #3a3a3a', 'background:#1b1b1b', 'color:#e8e8e8', 'cursor:pointer',
      // §2.7 item 4: this is the one screen where v1's touch shield must not block input.
      'touch-action:manipulation', 'pointer-events:auto',
    ].join(';');
    button.addEventListener('click', () => send({ kind: 'reboot-now' }));
    element.appendChild(button);
  }

  if (stage.deviceId) {
    element.appendChild(line(stage.deviceId, 'font-size:14px;color:#5a5a5a;font-family:ui-monospace,monospace;margin-top:12px'));
  }
}

// Whether the agent's own screen is in front of the app. The app does not answer a call by itself
// then: nobody in the room could see that they are seen and heard.
function cover(on) {
  if (covered === on) return;
  covered = on;
  window.dispatchEvent(new CustomEvent('framelink-covered', { detail: on }));
}

function banner(text) {
  let strip = document.getElementById('framelink-supervision');

  if (!text) {
    if (strip) strip.remove();
    return;
  }

  if (!strip) {
    strip = document.createElement('div');
    strip.id = 'framelink-supervision';
    strip.style.cssText = [
      'position:fixed', 'left:0', 'right:0', 'bottom:0', 'z-index:4500',
      'padding:8px 14px', 'background:rgba(20,20,20,.86)', 'color:#d8d8d8',
      'font-family:system-ui,sans-serif', 'font-size:14px', 'text-align:center',
      'pointer-events:none',
    ].join(';');
    document.body.appendChild(strip);
  }

  strip.textContent = text;
}

// The five configured values, from the agent rather than from a file on disk (§2.1). A 503 means
// this frame has not been issued them yet, which is a legitimate state for a pending device (§3.3)
// and not a reason to stop checking in.
async function loadConfiguration() {
  try {
    const response = await fetch('/config.json', { cache: 'no-store' });
    if (response.ok) configuration = await response.json();
  } catch (_) { /* reported as a null configuration, which the agent reads as "not issued" */ }
}

// The agent asks for a reload only after checking that no call is in progress, but its copy of that
// is up to one heartbeat old — so a call that started a second ago is not in it yet. This is the
// other half of that guard, and it is the half that cannot be out of date: the page knows whether
// somebody is talking through it right now. The request is kept rather than refused, and taken the
// moment the call ends, which is exactly how §2.10's daily restart waits out a call.
function reload() {
  if (inCall) {
    reloadWanted = true;
    return;
  }
  location.reload();
}

/** Tells the agent a call has started, so nothing that would interrupt it fires. */
export function callStarted() {
  inCall = true;
  report('alive');   // on the change rather than at the next heartbeat: the guard is time-sensitive
}

/** Tells the agent a call has ended — the event trigger of §2.10's camera recycle. */
export function callEnded() {
  inCall = false;
  send({ kind: 'call-ended' });
  if (reloadWanted) location.reload();
}

/** Whether the agent's own screen covers the app right now. */
export function isCovered() {
  return covered;
}

window.frameLinkStage = { callStarted, callEnded, isCovered };

loadConfiguration();
connect();
requestAnimationFrame(beat);
