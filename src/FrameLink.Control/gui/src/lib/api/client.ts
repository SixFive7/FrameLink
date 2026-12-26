/**
 * The one place the GUI talks to `fl-control`.
 *
 * Session handling is entirely cookie-based. `POST /api/session` sets an HttpOnly,
 * SameSite=Strict cookie (`OperatorEndpoints.SignIn`), which the browser then attaches to
 * every same-origin request without the GUI touching it. The login response also carries a
 * bearer token; it is deliberately ignored here, because storing it in JS would give an XSS
 * a credential that the HttpOnly cookie denies it.
 *
 * Every non-2xx answer becomes an `ApiError` carrying the server's own `error` code and
 * `detail` sentence. Those sentences were written to be shown to an operator
 * (`ControlContracts.ApiError`: "Sentence fit to show an operator"), so the GUI shows them
 * rather than inventing its own.
 */

import type {
	ArrayFlashRequest,
	ArrayFlashStatusResponse,
	DeviceEventsResponse,
	DeviceListResponse,
	DevicePackagesResponse,
	DeviceReconcileResponse,
	DeviceSettingsResponse,
	DeviceView,
	FleetPackagesResponse,
	FleetSettingsResponse,
	LoginResponse,
	RetryResponse,
	SetupStatus
} from './types';

/** A refusal from the server, or a network failure dressed as one. */
export class ApiError extends Error {
	readonly status: number;
	/** The server's machine-readable code, or `network` / `unknown` when there was no body. */
	readonly code: string;

	constructor(status: number, code: string, detail: string) {
		super(detail);
		this.name = 'ApiError';
		this.status = status;
		this.code = code;
	}

	/** The session is gone or was never there. The layout guard routes to /login on this. */
	get isUnauthorized(): boolean {
		return this.status === 401;
	}

	/** The server has no operator password. Everything routes to /setup on this. */
	get isNotConfigured(): boolean {
		return this.code === 'not-configured';
	}

	/** A settings write against a device that is not adopted (409, §3.4). */
	get isNotAdopted(): boolean {
		return this.code === 'not-adopted';
	}
}

/**
 * Called whenever a request comes back 401. The session store installs itself here so an
 * expired session anywhere in the app lands the operator on the login screen once, rather
 * than every screen inventing its own recovery.
 */
let onUnauthorized: (() => void) | undefined;

export function handleUnauthorized(handler: () => void) {
	onUnauthorized = handler;
}

interface RequestOptions {
	method?: string;
	body?: unknown;
	signal?: AbortSignal;
	/** Suppresses the global 401 handler — used by the bootstrap probe, whose whole job is
	    to find out whether there is a session. */
	quiet?: boolean;
}

async function request<T>(path: string, options: RequestOptions = {}): Promise<T> {
	const { method = 'GET', body, signal, quiet } = options;

	let response: Response;
	try {
		response = await fetch(path, {
			method,
			signal,
			// The cookie is HttpOnly and SameSite=Strict; same-origin is all it needs and all
			// it should get.
			credentials: 'same-origin',
			headers: body === undefined ? undefined : { 'content-type': 'application/json' },
			body: body === undefined ? undefined : JSON.stringify(body)
		});
	} catch (cause) {
		if (signal?.aborted) throw cause;
		throw new ApiError(0, 'network', 'The Fleet Manager did not answer. It may be restarting.');
	}

	if (response.status === 401 && !quiet) {
		onUnauthorized?.();
	}

	if (!response.ok) {
		throw new ApiError(response.status, ...(await readError(response)));
	}

	if (response.status === 204) return undefined as T;

	const text = await response.text();
	return (text ? JSON.parse(text) : undefined) as T;
}

async function readError(response: Response): Promise<[code: string, detail: string]> {
	try {
		const body = (await response.json()) as { error?: string; detail?: string };
		if (body?.error) {
			return [body.error, body.detail ?? defaultDetail(response.status)];
		}
	} catch {
		/* not JSON — fall through to the status-based sentence */
	}
	return ['unknown', defaultDetail(response.status)];
}

function defaultDetail(status: number): string {
	if (status === 401) return 'Sign in with the operator password.';
	if (status === 404) return 'That is no longer here.';
	if (status >= 500) return 'The Fleet Manager failed to answer that.';
	return `The Fleet Manager refused that request (HTTP ${status}).`;
}

/**
 * The operator API, one function per route.
 *
 * `/agent/*` is deliberately absent: it is the device path, authenticated by keypair, and no
 * part of the GUI has any business there (`OperatorGate` exempts it structurally).
 */
export const api = {
	/** `GET /api/status` — reachable without a session, by design (§3.2). */
	status: (signal?: AbortSignal) => request<SetupStatus>('/api/status', { signal, quiet: true }),

	/** `POST /api/session` — 401 on a wrong password, 503 `not-configured` when there is none. */
	signIn: (password: string) =>
		request<LoginResponse>('/api/session', { method: 'POST', body: { password }, quiet: true }),

	/** `DELETE /api/session`. */
	signOut: () => request<void>('/api/session', { method: 'DELETE', quiet: true }),

	/**
	 * `GET /api/devices` — blocked rows are filtered out unless asked for, so an accidental
	 * block stays reversible (§3.3).
	 */
	devices: (includeBlocked: boolean, options: { signal?: AbortSignal; quiet?: boolean } = {}) =>
		request<DeviceListResponse>(`/api/devices?includeBlocked=${includeBlocked}`, options),

	/**
	 * `GET /api/devices/{id}` — one device, whatever state it is in.
	 *
	 * The detail screen used to take its row out of the polled fleet list, so a hard page load
	 * showed a placeholder until the next poll landed, and a blocked device's page only worked
	 * because the list was always fetched with `includeBlocked=true`.
	 */
	device: (deviceId: string, options: { signal?: AbortSignal } = {}) =>
		request<DeviceView>(`/api/devices/${encodeURIComponent(deviceId)}`, options),

	/**
	 * `POST /api/devices/{id}/adopt` — no body, and the optional name rides in the query.
	 *
	 * Also the rename route: adopting an already-adopted device writes the new name. It refuses
	 * a *blocked* device with 409 `blocked`, because unblocking is what returns a frame to the
	 * adoption queue and re-trusting it is a second, deliberate press (§3.3).
	 */
	adopt: (deviceId: string, name?: string) => {
		const trimmed = name?.trim();
		const query = trimmed ? `?name=${encodeURIComponent(trimmed)}` : '';
		return request<DeviceView>(
			`/api/devices/${encodeURIComponent(deviceId)}/adopt${query}`,
			{ method: 'POST' }
		);
	},

	block: (deviceId: string) =>
		request<DeviceView>(`/api/devices/${encodeURIComponent(deviceId)}/block`, { method: 'POST' }),

	/** Returns the device to *pending*, not to adopted — trusting it again is a second press. */
	unblock: (deviceId: string) =>
		request<DeviceView>(`/api/devices/${encodeURIComponent(deviceId)}/unblock`, { method: 'POST' }),

	/** `DELETE /api/devices/{id}` — forgets the row entirely. The device reappears as pending. */
	forget: (deviceId: string) =>
		request<void>(`/api/devices/${encodeURIComponent(deviceId)}`, { method: 'DELETE' }),

	/**
	 * `POST /api/devices/{id}/retry[/{resource}]` — §2.5 rung 3's retry.
	 *
	 * With a resource, one escalation's attempt budget; without, every resource that gave up,
	 * which is what a frame stopped under rung 4 needs because several can have given up at once.
	 *
	 * 409 `offline` is a real outcome and not an error to swallow: nothing replays a retry on
	 * reconnect — the budget lives on the frame, not here — so an operator whose click went
	 * nowhere has to be told to press it again.
	 */
	retry: (deviceId: string, resource?: string) => {
		const path = resource
			? `/api/devices/${encodeURIComponent(deviceId)}/retry/${encodeURIComponent(resource)}`
			: `/api/devices/${encodeURIComponent(deviceId)}/retry`;
		return request<RetryResponse>(path, { method: 'POST' });
	},

	/**
	 * `POST /api/devices/{id}/restart` — the frame's own second button, pressed from here.
	 *
	 * The operator's rule: "the reboot can also be triggered from the fleet manager given the
	 * agent is connected". It resets every exhausted budget and then restarts the frame, which is
	 * exactly what the button on the frame's screen does, so a person at the frame and a person in
	 * a browser are doing the same thing.
	 *
	 * 409 `offline` again, and here it matters more than for a retry: nothing queues a restart, and
	 * a frame that came back an hour later to reboot itself for a decision nobody remembers making
	 * would be worse than one that was never asked.
	 */
	restart: (deviceId: string) =>
		request<RetryResponse>(`/api/devices/${encodeURIComponent(deviceId)}/restart`, {
			method: 'POST'
		}),

	/**
	 * `POST /api/devices/{id}/shutdown` — the frame's off switch, pressed from here.
	 *
	 * The one action in this client that no other action can undo. It resets nothing and is offered
	 * whether or not anything is wrong, because an off switch that only worked on broken frames
	 * would be no off switch at all.
	 *
	 * 409 `offline` is the outcome that matters most anywhere in this file. A frame with no socket
	 * is either already off or has lost its network and the server cannot tell which, so the answer
	 * has to reach the operator as the server wrote it — a 200 they read as "it is off now", for a
	 * frame that is still running in somebody's living room, is the worst thing this endpoint could
	 * do.
	 *
	 * A 200 means the bytes left down a live socket, and not that the frame complied: a firmware
	 * write in flight refuses both power verbs, because losing mains in the middle of one destroys
	 * the microphone unit, and so does an installation (decision 107).
	 */
	shutdown: (deviceId: string) =>
		request<RetryResponse>(`/api/devices/${encodeURIComponent(deviceId)}/shutdown`, {
			method: 'POST'
		}),

	/**
	 * `GET /api/packages` — the fleet-wide package comparison.
	 *
	 * Answers with *differences*, never with the sets. Ten frames carrying ~930 packages each
	 * would be nine thousand facts across the wire to render a screen about the handful they
	 * disagree on, so the comparison happens on the server where the sets already are.
	 */
	fleetPackages: (signal?: AbortSignal) => request<FleetPackagesResponse>('/api/packages', { signal }),

	/**
	 * `GET /api/devices/{id}/packages` — one frame's standing and what moved on it recently.
	 *
	 * 200 with an absent `summary` for a frame that has never reported, because "adopted and
	 * has not reported yet" is a state the screen renders rather than an error.
	 */
	devicePackages: (deviceId: string, signal?: AbortSignal) =>
		request<DevicePackagesResponse>(`/api/devices/${encodeURIComponent(deviceId)}/packages`, {
			signal
		}),

	/**
	 * `GET /api/devices/{id}/reconcile` — the frame's latest reconciliation report, whole.
	 *
	 * The server hands back the agent's own `ReconcileReport` unchanged rather than a paraphrase
	 * of it, adding only `online`, which the server knows and the frame does not. 200 with an
	 * absent `report` for a frame that has never sent one — that is a state, not an error.
	 */
	reconcile: (deviceId: string, options: { signal?: AbortSignal } = {}) =>
		request<DeviceReconcileResponse>(
			`/api/devices/${encodeURIComponent(deviceId)}/reconcile`,
			options
		),

	/**
	 * `GET /api/devices/{id}/events` — what happened on this frame, newest first.
	 *
	 * The companion to `reconcile`: a report is the current picture and only the latest one
	 * matters, an event is history and §3.5 keeps a month of it.
	 */
	deviceEvents: (deviceId: string, limit: number, options: { signal?: AbortSignal } = {}) =>
		request<DeviceEventsResponse>(
			`/api/devices/${encodeURIComponent(deviceId)}/events?limit=${limit}`,
			options
		),

	fleetSettings: (signal?: AbortSignal) => request<FleetSettingsResponse>('/api/settings', { signal }),

	setFleetSetting: (key: string, value: string) =>
		request<void>(`/api/settings/${encodeURIComponent(key)}`, { method: 'PUT', body: { value } }),

	removeFleetSetting: (key: string) =>
		request<void>(`/api/settings/${encodeURIComponent(key)}`, { method: 'DELETE' }),

	deviceSettings: (deviceId: string, signal?: AbortSignal) =>
		request<DeviceSettingsResponse>(`/api/devices/${encodeURIComponent(deviceId)}/settings`, {
			signal
		}),

	/** 409 `not-adopted` when the device is pending or blocked — surfaced, not swallowed. */
	setDeviceSetting: (deviceId: string, key: string, value: string) =>
		request<void>(
			`/api/devices/${encodeURIComponent(deviceId)}/settings/${encodeURIComponent(key)}`,
			{ method: 'PUT', body: { value } }
		),

	removeDeviceSetting: (deviceId: string, key: string) =>
		request<void>(
			`/api/devices/${encodeURIComponent(deviceId)}/settings/${encodeURIComponent(key)}`,
			{ method: 'DELETE' }
		),

	/**
	 * `GET /api/devices/{id}/array-flash` — the frame's microphone-firmware standing.
	 *
	 * Everything the screen needs in one answer: the pinned image, the warnings in the frame's
	 * own words, whatever authorisation is armed, and the `array-flash` / `array-firmware` events
	 * behind the phase.
	 */
	arrayFlash: (deviceId: string, options: { signal?: AbortSignal } = {}) =>
		request<ArrayFlashStatusResponse>(
			`/api/devices/${encodeURIComponent(deviceId)}/array-flash`,
			options
		),

	/**
	 * `POST /api/devices/{id}/array-flash` — authorise one write on this frame.
	 *
	 * The body carries no device id and no digest: the frame is the one in the path and the image
	 * is the one this build pins, so a typo cannot produce an authorisation naming a frame the
	 * operator is not looking at. 400 `not-acknowledged` when `unattended` arrives without
	 * `acknowledged`, 409 `not-adopted` for a frame that cannot hold settings.
	 */
	authoriseArrayFlash: (deviceId: string, body: ArrayFlashRequest) =>
		request<ArrayFlashStatusResponse>(`/api/devices/${encodeURIComponent(deviceId)}/array-flash`, {
			method: 'POST',
			body
		}),

	/**
	 * `DELETE /api/devices/{id}/array-flash` — take an authorisation back.
	 *
	 * Only reaches a write that has not started. Once the frame has spent the authorisation the
	 * write is under way or over, and deleting a settings row touches none of it.
	 */
	withdrawArrayFlash: (deviceId: string) =>
		request<ArrayFlashStatusResponse>(`/api/devices/${encodeURIComponent(deviceId)}/array-flash`, {
			method: 'DELETE'
		})
};
