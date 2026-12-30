import { MAXIMUM_CHUNK_SIZE, SHA256_PATTERN, UUID_PATTERN } from "./constants.mjs";
import { sha256 } from "./hash.mjs";
import { fail, TeamForgePeerError } from "./errors.mjs";
import {
  assertProjectTransferSource,
  createTransferSourceError,
  MAXIMUM_SOURCE_RETRY_AFTER_MILLISECONDS,
} from "./transfer-source.mjs";
import { REQUEST_RATE_HEADER } from "./direct-transfer-server.mjs";
import { LEGACY_TRANSFER_DEFAULTS, MINIMUM_PACED_TRANSFER_BYTES_PER_SECOND } from "./policy-profile.mjs";

// The longest a single chunk may take however slowly it comes: 512 seconds at the minimum rate. That
// covers a chunk of the usual size beside all the others a Seed sends at once.
const MAXIMUM_PACED_BYTES = 33_554_432;

const TRANSIENT_HTTP_STATUS = new Set([408, 425, 429, 500, 502, 503, 504]);
const TRANSIENT_NETWORK_CODES = new Set([
  "ECONNRESET", "ECONNREFUSED", "ETIMEDOUT", "EPIPE", "ENETDOWN", "ENETRESET",
  "ENETUNREACH", "EHOSTDOWN", "EHOSTUNREACH", "EAI_AGAIN", "UND_ERR_CONNECT_TIMEOUT",
  "UND_ERR_HEADERS_TIMEOUT", "UND_ERR_BODY_TIMEOUT", "UND_ERR_SOCKET",
]);

function normalizeEndpoint(value) {
  let url;
  try {
    url = new URL(value);
  } catch {
    fail("invalid_peer_endpoint", "Direct peer endpoint is not a valid URL.");
  }
  if (!/^https?:$/u.test(url.protocol) || url.username || url.password || url.search || url.hash) {
    fail("invalid_peer_endpoint", "Direct peer endpoint must be an HTTP(S) URL without credentials/query/fragment.");
  }
  url.pathname = url.pathname.replace(/\/+$/u, "");
  return url;
}

async function readBounded(response, maximumBytes, { signal, onProgress } = {}) {
  const declared = Number(response.headers.get("content-length"));
  if (Number.isFinite(declared) && declared > maximumBytes) {
    // A remote stream's cancel promise can stall forever. Do not make
    // rejecting an oversized response depend on cancellation completing.
    void response.body?.cancel().catch(() => {});
    fail("peer_response_too_large", `Peer response exceeds ${maximumBytes} bytes.`);
  }
  if (!response.body) {
    return Buffer.alloc(0);
  }
  const chunks = [];
  let total = 0;
  const reader = response.body.getReader();
  const cancel = () => { void reader.cancel().catch(() => {}); };
  if (signal?.aborted) cancel();
  else signal?.addEventListener("abort", cancel, { once: true });
  let complete = false;
  try {
    while (true) {
      const { done, value } = await reader.read();
      if (signal?.aborted) throw interruptedRequestError();
      if (done) {
        complete = true;
        break;
      }
      if (value.byteLength === 0) continue;
      total += value.byteLength;
      if (total > maximumBytes) {
        fail("peer_response_too_large", `Peer response exceeds ${maximumBytes} bytes.`);
      }
      chunks.push(Buffer.from(value));
      onProgress?.();
    }
  } finally {
    // Unlike the async iterator, an explicit reader can be released without
    // awaiting the peer-controlled cancellation acknowledgement.
    signal?.removeEventListener("abort", cancel);
    if (!complete && !signal?.aborted) cancel();
    reader.releaseLock();
  }
  return Buffer.concat(chunks, total);
}

function parseRetryAfter(response) {
  const preciseHeader = response.headers.get("x-teamforge-retry-after-ms");
  const preciseText = preciseHeader?.trim() ?? "";
  const precise = Number(preciseText);
  if (/^\d+(?:\.\d+)?$/u.test(preciseText) && Number.isFinite(precise)) {
    return Math.min(MAXIMUM_SOURCE_RETRY_AFTER_MILLISECONDS, Math.ceil(precise));
  }
  const value = response.headers.get("retry-after");
  if (!value) {
    return 0;
  }
  const deltaText = value.trim();
  const deltaSeconds = Number(deltaText);
  if (/^\d+$/u.test(deltaText) && Number.isFinite(deltaSeconds)) {
    return Math.min(MAXIMUM_SOURCE_RETRY_AFTER_MILLISECONDS, Math.ceil(deltaSeconds * 1_000));
  }
  const date = Date.parse(deltaText);
  if (!Number.isFinite(date)) {
    return 0;
  }
  return Math.min(MAXIMUM_SOURCE_RETRY_AFTER_MILLISECONDS, Math.max(0, date - Date.now()));
}

function hasMediaType(response, expected) {
  return (response.headers.get("content-type") ?? "")
    .split(";", 1)[0].trim().toLowerCase() === expected;
}

function responseErrorCode(bytes) {
  try {
    const value = JSON.parse(bytes.toString("utf8"));
    return typeof value?.error === "string" && /^[a-z0-9_]{1,64}$/u.test(value.error)
      ? value.error
      : "";
  } catch {
    return "";
  }
}

function interruptedRequestError() {
  // Keep cancellation/deadlines independent of fetch implementations that
  // ignore AbortSignal. Never echo an endpoint, path or transfer token.
  const error = new Error("Direct peer request interrupted.");
  error.name = "AbortError";
  return error;
}

function networkCode(error) {
  for (const value of [error?.code, error?.cause?.code]) {
    if (typeof value === "string" && /^[A-Z0-9_]{1,64}$/u.test(value)) {
      return value;
    }
  }
  return "";
}

export class DirectTransferClient {
  #expectedSeedConcurrency;

  constructor({
    endpoint,
    transferToken,
    sessionId,
    projectUuid,
    manifestHash,
    timeoutMilliseconds = LEGACY_TRANSFER_DEFAULTS.timeoutMilliseconds,
    maxJsonBytes = LEGACY_TRANSFER_DEFAULTS.maxJsonBytes,
    maxChunkBytes = LEGACY_TRANSFER_DEFAULTS.maxChunkBytes,
    expectedSeedConcurrency = LEGACY_TRANSFER_DEFAULTS.maxConcurrentRequests,
    fetchImplementation = globalThis.fetch,
  }) {
    if (typeof fetchImplementation !== "function") {
      fail("fetch_unavailable", "Node.js fetch implementation is unavailable.");
    }
    if (typeof transferToken !== "string" || transferToken.length < 16 || transferToken.length > 512 ||
        typeof sessionId !== "string" || sessionId.trim().length === 0 || sessionId.length > 128 ||
        /[\u0000-\u001f\u007f]/u.test(sessionId) ||
        !UUID_PATTERN.test(projectUuid ?? "") || !SHA256_PATTERN.test(manifestHash ?? "") ||
        !Number.isInteger(timeoutMilliseconds) || timeoutMilliseconds < 100 || timeoutMilliseconds > 300_000 ||
        !Number.isSafeInteger(maxJsonBytes) || maxJsonBytes < 1 || maxJsonBytes > 16_777_216 ||
        !Number.isSafeInteger(maxChunkBytes) || maxChunkBytes < 1 || maxChunkBytes > MAXIMUM_CHUNK_SIZE ||
        !Number.isInteger(expectedSeedConcurrency) || expectedSeedConcurrency < 1 || expectedSeedConcurrency > 256) {
      fail("invalid_peer_configuration", "Direct transfer peer configuration is invalid.");
    }
    this.endpoint = normalizeEndpoint(endpoint);
    this.transferToken = transferToken;
    this.sessionId = sessionId.trim();
    this.projectUuid = projectUuid.toLowerCase();
    this.manifestHash = manifestHash;
    this.timeoutMilliseconds = timeoutMilliseconds;
    this.maxJsonBytes = maxJsonBytes;
    /** What this Seed allows, once it said so. */
    this.requestsPerSecond = null;
    this.maxChunkBytes = maxChunkBytes;
    this.#expectedSeedConcurrency = expectedSeedConcurrency;
    this.fetchImplementation = fetchImplementation;
    assertProjectTransferSource(this);
  }

  async #request(suffix, maximumBytes, signal = undefined, chunkBytes = undefined) {
    const controller = new AbortController();
    let timedOut = false;
    // A transport adapter or streaming body can ignore AbortSignal. Settle
    // the caller independently, without awaiting an uncooperative peer.
    let rejectInterruption;
    const interrupted = new Promise((_, reject) => {
      rejectInterruption = () => reject(interruptedRequestError());
    });
    const timeout = () => {
      timedOut = true;
      controller.abort();
      rejectInterruption();
    };
    const cancelled = () => {
      controller.abort();
      rejectInterruption();
    };
    const timer = setTimeout(timeout, this.timeoutMilliseconds);
    // A Seed shares its pacing budget among admitted requests. Allow a
    // signed chunk enough total time at the minimum rate for the locally
    // configured Seed concurrency. Valid headers and nonempty reads renew the
    // idle timeout, and the peer cannot extend the total.
    // The file list of a large Project takes a slow line longer than one
    // timeout as well, so the same rule holds for it, without the sharing.
    const pacingAllowance = Math.ceil((chunkBytes === undefined
      ? maximumBytes : Math.min(MAXIMUM_PACED_BYTES, chunkBytes * this.#expectedSeedConcurrency)) * 1_000 / MINIMUM_PACED_TRANSFER_BYTES_PER_SECOND);
    const totalTimer = setTimeout(timeout, this.timeoutMilliseconds + pacingAllowance);
    const renewProgress = () => {
      if (!controller.signal.aborted) timer.refresh();
    };
    // Do not start a request when cancellation was already requested.
    if (signal?.aborted) controller.abort();
    else signal?.addEventListener?.("abort", cancelled, { once: true });
    try {
      if (controller.signal.aborted) throw interruptedRequestError();
      // URL serializes an origin-only endpoint with a trailing slash. Strip it
      // before appending a route so a root-mounted peer receives /descriptor,
      // not //descriptor (which its exact-path router rejects).
      const endpointBase = this.endpoint.toString().replace(/\/+$/u, "");
      const response = await Promise.race([this.fetchImplementation(`${endpointBase}${suffix}`, {
        method: "GET",
        headers: {
          authorization: `Bearer ${this.transferToken}`,
          "x-teamforge-project-uuid": this.projectUuid,
          "x-teamforge-manifest-hash": this.manifestHash,
          "x-teamforge-session-id": this.sessionId,
        },
        redirect: "error",
        signal: controller.signal,
      }), interrupted]);
      if (!response.ok) {
        const body = await Promise.race([readBounded(response, Math.min(65_536, maximumBytes), {
          signal: controller.signal,
        }).catch((error) => {
          // Cancellation and deadlines must reach the request's abort classifier.
          if (error?.name === "AbortError") throw error;
          // HTTP status still owns the user-visible failure, but a rejected
          // body must not retain an unbounded transfer socket.
          controller.abort();
          return Buffer.alloc(0);
        }), interrupted]);
        const retryable = TRANSIENT_HTTP_STATUS.has(response.status);
        const retryAfterMilliseconds = parseRetryAfter(response);
        const serverErrorCode = responseErrorCode(body);
        throw createTransferSourceError(
          "peer_http_error",
          `Direct peer returned HTTP ${response.status}.`,
          {
            retryable,
            retryAfterMilliseconds,
            diagnostics: {
              httpStatus: response.status,
              serverErrorCode,
            },
            legacyDetails: {
              status: response.status,
              serverErrorCode,
              retryable,
              retryAfterMilliseconds,
            },
          },
        );
      }
      const rate = response.headers.get(REQUEST_RATE_HEADER);
      if (/^[1-9][0-9]{0,4}$/u.test(rate ?? "")) this.requestsPerSecond = Number(rate);
      const isChunk = chunkBytes !== undefined;
      const mediaType = isChunk ? "application/octet-stream" : "application/json";
      if (!hasMediaType(response, mediaType)) {
        // A stale route may return a successful HTML fallback. Its body
        // cannot satisfy this request; do not read it or wait for it to end.
        void response.body?.cancel().catch(() => {});
        controller.abort();
        fail("peer_content_type", isChunk
          ? "Peer chunk response is not application/octet-stream."
          : "Peer metadata response is not JSON.");
      }
      renewProgress();
      // Successful chunk responses have a manifest-bound size, not merely
      // the configured global ceiling. Keep the separate HTTP error-body
      // budget above so even a tiny chunk can retain retry diagnostics.
      return await Promise.race([readBounded(response, chunkBytes ?? maximumBytes, {
        signal: controller.signal,
        onProgress: renewProgress,
      }), interrupted]);
    } catch (error) {
      if (error?.code === "peer_response_too_large") controller.abort();
      if (error?.name === "AbortError") {
        if (signal?.aborted && !timedOut) {
          throw new TeamForgePeerError("download_cancelled", "Project download was cancelled.");
        }
        throw createTransferSourceError(
          "peer_timeout",
          "Direct peer request timed out.",
          {
            retryable: true,
            legacyDetails: { retryable: true, retryAfterMilliseconds: 0 },
          },
        );
      }
      if (error instanceof TeamForgePeerError) {
        throw error;
      }
      const code = networkCode(error);
      if (error instanceof TypeError || TRANSIENT_NETWORK_CODES.has(code)) {
        throw createTransferSourceError(
          "peer_network_error",
          "Direct peer request failed because of a transient network error.",
          {
            retryable: true,
            diagnostics: { networkCode: code },
            legacyDetails: { retryable: true, retryAfterMilliseconds: 0, networkCode: code },
          },
        );
      }
      throw error;
    } finally {
      clearTimeout(timer);
      clearTimeout(totalTimer);
      signal?.removeEventListener?.("abort", cancelled);
    }
  }

  async #json(suffix, signal = undefined) {
    const bytes = await this.#request(suffix, this.maxJsonBytes, signal);
    try {
      return JSON.parse(bytes.toString("utf8"));
    } catch {
      // V8 SyntaxError messages can echo attacker-controlled response fragments.
      fail("peer_invalid_json", "Peer returned invalid JSON.");
    }
  }

  descriptor(signal = undefined) {
    return this.#json("/descriptor", signal);
  }

  manifest(signal = undefined) {
    return this.#json(`/manifests/${this.manifestHash}`, signal);
  }

  inventory(signal = undefined) {
    return this.#json(`/inventory/${this.manifestHash}`, signal);
  }

  async chunk(hash, expectedSize, signal = undefined) {
    if (!SHA256_PATTERN.test(hash ?? "") || !Number.isInteger(expectedSize) ||
        expectedSize < 1 || expectedSize > this.maxChunkBytes) {
      fail("invalid_chunk_request", "Chunk request hash or size is invalid.");
    }
    const bytes = await this.#request(`/chunks/${hash}`, this.maxChunkBytes, signal, expectedSize);
    if (bytes.length !== expectedSize || sha256(bytes) !== hash) {
      fail("peer_chunk_invalid", `Peer returned an invalid chunk for ${hash}.`);
    }
    return bytes;
  }
}

export const DIRECT_TRANSFER_RETRY_POLICY = Object.freeze({
  transientHttpStatus: Array.from(TRANSIENT_HTTP_STATUS).sort((left, right) => left - right),
  maximumRetryAfterMilliseconds: MAXIMUM_SOURCE_RETRY_AFTER_MILLISECONDS,
});
